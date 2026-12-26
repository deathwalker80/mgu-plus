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
from mgu7 import diag, enroll, hsfz, preflight  # noqa: E402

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


class MuteMgu(fake_mgu.FakeMgu):
    """The gateway echoes the request and the unit never answers."""

    def _answer(self, ftype, src, dst, p):
        return [(0, fake_mgu.frame(2, src, dst, p))]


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

    def test_slow_units_are_read_and_enrolled(self):
        for scenario in ('slow', 'slow-pending'):
            with self.subTest(scenario):
                client = self.open(fake_mgu.FakeMgu(scenario))
                self.assertTrue(diag.read_svk(client).is_supported_mgu())
                self.assertEqual(diag.read_mgu_ip(client)[0], '169.254.199.99')
                self.assertEqual(diag.read_battery(client), 12.602)
                self.assertTrue(diag.debug_state(client)['dtc_debug'])
                self.assertEqual(diag.close_ssh(client), 'confirmed')
                self.assertEqual(len(enroll.read_challenge(client)[0]), 64)
                self.assertTrue(enroll.readback_certificate_address(client))

    def test_a_unit_without_answer_reads_as_before(self):
        client = self.open(MuteMgu())
        self.assertEqual(diag.close_ssh(client), 'missing')
        self.assertIsNone(diag.debug_state(client)['dtcs'])

    def test_audio_faults_are_explained(self):
        client = self.open(fake_mgu.FakeMgu('audio-faults'))
        notes = diag.audio_notes(diag.debug_state(client)['dtcs'])
        self.assertEqual([n.split()[2] for n in notes], ['B7F87B', 'B7F500'])
        self.assertEqual(diag.audio_notes(None), [])

    def test_hardware_786e_is_id7(self):
        svk = diag.parse_svk(fake_mgu.svk_payload([(1, 0x786E, 1, 3, 2), (6, 0x3F36, 30, 16, 6)]))
        self.assertEqual(diag.detect_variant(svk)['code'], 'id7')

    def test_bootloaders_that_refused(self):
        for version in ('014.009.005', '030.016.006', '036.010.043'):
            self.assertTrue(diag.refused_bootloader(version))
        for version in ('030.010.012', None):
            self.assertFalse(diag.refused_bootloader(version))
        self.assertTrue(diag.refused_bootloader('030.016.006', 'HWEL 0000786E_001.003.002'))
        self.assertFalse(diag.refused_bootloader('030.016.006', 'HWEL 0000786B_001.003.001'))
        self.assertTrue(diag.refused_bootloader('036.010.043', 'HWEL 0000786B_001.003.001'))


if __name__ == '__main__':
    unittest.main()
