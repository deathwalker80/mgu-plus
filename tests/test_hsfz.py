"""The ENET answers against a simulated gateway: late answers, alive checks, slow and missing coding blocks."""
import os
import struct
import sys
import tempfile
import time
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import fake_mgu  # noqa: E402
from mgu7 import diag, hsfz, preflight  # noqa: E402

WRITE_0 = bytes.fromhex('2E 30 00 01')
WRITE_1 = bytes.fromhex('2E 30 01 02')


class LateMgu(fake_mgu.FakeMgu):
    """Every answer comes 0.3 s after its echo."""

    def _answer(self, ftype, src, dst, p):
        if ftype != 1:
            return []
        return [(0, fake_mgu.frame(2, src, dst, p)),
                (0.3, fake_mgu.frame(1, dst, src, bytes((p[0] + 0x40,)) + p[1:3]))]


class SplitMgu(fake_mgu.FakeMgu):
    """The answer arrives in two pieces, the second one after the tester's wait."""

    def _answer(self, ftype, src, dst, p):
        raw = fake_mgu.frame(1, dst, src, bytes((p[0] + 0x40,)) + p[1:3])
        return [(0, raw[:7]), (0.3, raw[7:])]


class HsfzTests(unittest.TestCase):
    def open(self, unit):
        self.addCleanup(unit.close)
        client = hsfz.EnetClient('127.0.0.1', unit.port)
        client.connect()
        self.addCleanup(client.close)
        return client

    def test_a_late_answer_is_not_taken_for_the_next_request(self):
        client = self.open(LateMgu())
        self.assertTrue(client.await_answer(hsfz.MGU, WRITE_0, 200).timeout)
        answer = client.await_answer(hsfz.MGU, WRITE_1, 1000)
        self.assertEqual(answer.payload.data.hex(), '6e3001')

    def test_a_late_answer_already_in_is_dropped(self):
        client = self.open(LateMgu())
        self.assertTrue(client.await_answer(hsfz.MGU, WRITE_0, 100).timeout)
        time.sleep(0.4)
        seen = []
        client.log = lambda way, frame: seen.append((way, frame.payload.hex()))
        self.assertEqual(client.await_answer(hsfz.MGU, WRITE_0, 1000).payload.data.hex(), '6e3000')
        self.assertEqual(seen[:2], [('rx', '6e3000'), ('tx', '2e300001')])

    def test_a_frame_cut_by_the_timeout_stays_whole(self):
        client = self.open(SplitMgu())
        self.assertTrue(client.await_one(hsfz.MGU, WRITE_0, 150).timeout)
        self.assertEqual(client.await_answer(hsfz.MGU, WRITE_1, 1500).payload.data.hex(), '6e3001')

    def test_alive_checks_are_answered_and_left_out(self):
        unit = fake_mgu.FakeMgu('alive')
        client = self.open(unit)
        for _ in range(2):  # one alive check without addresses, one with
            self.assertEqual(client.await_one(hsfz.MGU, bytes.fromhex('22 F1 90'), 1000).payload.data[3:], fake_mgu.VIN)
        frames = client.request(hsfz.MGU, bytes.fromhex('22 F1 90'), hsfz.P_READ_IP)
        self.assertEqual([f.type for f in frames], [hsfz.TYPE_ECHO, hsfz.TYPE_DIAG])
        self.assertEqual([r for r in unit.received if r[0] != 1], [(0x13, 0, 0xF4, '')] * 3)

    def backup(self, scenario):
        client = self.open(fake_mgu.FakeMgu(scenario))
        lines = []
        with tempfile.TemporaryDirectory() as tmp:
            result = preflight.backup(client, diag.read_svk(client), tmp, log=lines.append)
        return result, lines

    def test_a_slow_block_is_in_the_backup(self):
        result, _ = self.backup('slow-block')
        self.assertIn('3002', result['coding'])
        self.assertTrue(result['verified'])

    def test_a_block_without_answer_makes_the_backup_unverified(self):
        result, lines = self.backup('no-answer')
        self.assertNotIn('3002', result['coding'])
        self.assertFalse(result['verified'])
        self.assertIn('    no answer for 3002', lines)

    def test_bootloaders_that_refused(self):
        for version in ('014.009.005', '030.016.006', '036.010.043'):
            self.assertTrue(diag.refused_bootloader(version))
        for version in ('030.010.012', None):
            self.assertFalse(diag.refused_bootloader(version))


if __name__ == '__main__':
    unittest.main()
