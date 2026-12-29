"""Trace comparison against the simulated MGU (tests/fake_mgu.py): the same run with the Python MGU Plus 1.4.1 and
with the C# core (tests/MguPlus.Tests). Compared: every frame the unit received (type, addresses, payload bytes),
every progress/log line and the result. Run from the repository root:
    python -I tests/diff_sim.py <path of MguPlus.Tests.dll>
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)
sys.path.insert(0, os.path.join(ROOT, 'tests'))

from fake_mgu import FakeMgu, VIN  # noqa: E402
from mgu7 import assets as assets_mod, coding, diag, enroll, flash, hsfz, identity, preflight  # noqa: E402
import ssh_enable  # noqa: E402

ASSETS = os.path.join(ROOT, 'data', 'assets')
TIMEOUT_MS = 300
VIN_TEXT = VIN.decode()


def raw(n):
    return assets_mod.Assets().raw(n)


def py_flash(port, arch, add_key):
    log = []
    out = {}
    client = hsfz.EnetClient('127.0.0.1', port)
    client.connect()
    try:
        data = flash.FlashData.build(arch, VIN_TEXT, raw(int(flash.CONTRACTS[arch][3])))
        if add_key:
            keybytes = (identity.Identity.from_pem(raw(5)).authorized_key() + '\n').encode('ascii')
            flash.patch_region_file(data, ssh_enable.Tool.SSH_KEY_PATH, keybytes)
        engine = flash.FlashEngine(client, flash.SecurityOperands(raw(7)), gate=lambda: True, response_timeout_ms=TIMEOUT_MS,
                                   tester_present_ms=5, hard_reset_ms=5, reachable_wait_ms=3000, reachable_poll_ms=50)

        def progress(human, count, percent, part, kind, text):
            log.append('Frame %d/%d; %d%%; transfer part %d; %s; %s' % (human, count, percent, part, kind, text))
        out['result'] = engine.run(data, progress).summary()
    except (hsfz.HsfzError, flash.FlashError) as e:
        out['error'] = '%s: %s' % (type(e).__name__, e)
    finally:
        client.close()
    out['log'] = log
    return out


def py_enroll(port, cycles):
    log = []
    out = {}
    client = hsfz.EnetClient('127.0.0.1', port)
    client.connect()
    try:
        ek = enroll.RsaKeyPair.from_pem_bytes(raw(1), expect_pkcs8=True)
        pk = enroll.RsaKeyPair.from_pem_bytes(raw(4), expect_pkcs8=False)
        for cycle in range(1, cycles + 1):
            challenge, _payload, _raw = enroll.read_challenge(client)
            cert = enroll.build_certificate(challenge, ek, raw(3), pk)
            status = enroll.install_certificate(client, cert, raw(3))
            readback = enroll.readback_certificate_address(client)
            log.append('%d:%s:%d:%s' % (cycle, challenge, status, readback))
    except (hsfz.HsfzError, enroll.EnrollError) as e:
        out['error'] = '%s: %s' % (type(e).__name__, e)
    finally:
        client.close()
    out['log'] = log
    return out


def py_coding(port, folder, vin):
    log = []
    out = {}
    client = hsfz.EnetClient('127.0.0.1', port)
    client.connect()
    now = [0.0]

    def sleep(s):
        now[0] += s
    try:
        svk = diag.read_svk(client)
        backup = coding.load_backup(folder)
        serial = preflight._read_did(client, hsfz.MGU, 0xF18C)
        r = coding.restore(client, svk, vin, backup, raw(7), log.append, diag.read_svk, False, serial,
                           sleep=sleep, clock=lambda: now[0])
        out['result'] = '%d|%d|%s|%s|%s|%s|%s' % (r['written'], r['blocks'], r['cafd_after'], r['dry_run'], r['cafd_set'],
                                                  r['verified'], r['dtc_cleared'])
    except (hsfz.HsfzError, coding.CodingError) as e:
        out['error'] = '%s: %s' % (type(e).__name__, e)
    finally:
        client.close()
    out['log'] = log
    return out


def py_backup(port, out_root, vin):
    log = []
    out = {}
    client = hsfz.EnetClient('127.0.0.1', port)
    client.connect()
    try:
        svk = diag.read_svk(client)
        r = preflight.backup(client, svk, out_root, vin=vin or None, log=log.append)
        out['result'] = '%s|%s' % (r['folder'], r['verified'])
    except hsfz.HsfzError as e:
        out['error'] = '%s: %s' % (type(e).__name__, e)
    finally:
        client.close()
    out['log'] = log
    return out


def cs_run(dll, args):
    p = subprocess.run(['dotnet', dll] + args, capture_output=True, text=True, timeout=900)
    if p.returncode != 0:
        raise RuntimeError('C# run failed: %s\n%s' % (p.stdout, p.stderr))
    return json.loads(p.stdout)


def run_pair(name, scenario, py, cs):
    s1 = FakeMgu(scenario)
    t0 = time.time()
    a = py(s1.port)
    t1 = time.time()
    s1.close()
    s2 = FakeMgu(scenario)
    b = cs(s2.port)
    t2 = time.time()
    s2.close()
    diffs = []
    if s1.received != s2.received:
        n = min(len(s1.received), len(s2.received))
        first = next((i for i in range(n) if s1.received[i] != s2.received[i]), n)
        diffs.append('frames received by the unit: Python %d, C# %d, first difference at #%d\n      Python: %s\n      C#:     %s' % (
            len(s1.received), len(s2.received), first,
            str(s1.received[first])[:200] if first < len(s1.received) else '-',
            str(s2.received[first])[:200] if first < len(s2.received) else '-'))
    if scenario in TIMED:
        # the unit keeps refusing until a wall-clock deadline: how many resends fit in it is timing, not logic
        diffs = []
    return a, b, diffs, (len(s1.received), t1 - t0, t2 - t1)


# scenarios ended by a wall-clock deadline: frames and the resend lines are not compared, the outcome is
TIMED = ('prog-refused',)


def compare_out(a, b, diffs, normalize=None):
    a = dict(a)
    b = dict(b)
    if normalize:
        a, b = normalize(a), normalize(b)
    for key in ('result', 'error'):
        if a.get(key) != b.get(key):
            diffs.append('%s:\n      Python: %r\n      C#:     %r' % (key, a.get(key), b.get(key)))
    la, lb = a.get('log', []), b.get('log', [])
    if la != lb:
        n = min(len(la), len(lb))
        first = next((i for i in range(n) if la[i] != lb[i]), n)
        diffs.append('log: Python %d lines, C# %d lines, first difference at line %d\n      Python: %r\n      C#:     %r' % (
            len(la), len(lb), first, la[first] if first < len(la) else '-', lb[first] if first < len(lb) else '-'))


def make_backup(folder, vin, coding_blocks, svk_records):
    os.makedirs(folder, exist_ok=True)
    data = {'taken': '2026-11-30 10:00:00', 'vin': vin, 'svk': svk_records, 'cafd': 'CAFD 000004D2_001.002.003',
            'coding': coding_blocks, 'identification': {'F18C': '31323334353637383930'}, 'verified': True}
    with open(os.path.join(folder, 'backup.json'), 'w') as f:
        json.dump(data, f, indent=1)
    return folder


def main():
    dll = sys.argv[1]
    only = sys.argv[2:] or None
    tmp = tempfile.mkdtemp(prefix='mgu-sim-')
    results = []

    def record(name, scenario, a, b, diffs, stats):
        status = 'OK' if not diffs else 'DIFFERENT'
        outcome = a.get('result') or a.get('error')
        results.append((name, scenario, status))
        print('%-34s %-18s %-9s frames=%-4d py=%.1fs cs=%.1fs  -> %s' % (name, scenario, status, stats[0], stats[1], stats[2],
                                                                       (outcome or '')[:110]))
        for d in diffs:
            print('    ' + d)
        sys.stdout.flush()

    flash_cases = [(arch, sc, key) for arch in (flash.ID7, flash.ID8_BDC3, flash.ID8_BCP)
                   for sc, key in (('clean', False), ('pending', False), ('mixed', False), ('clean', True))]
    flash_cases += [(flash.ID7, 'stop3624', False), (flash.ID7, 'seed-timeout', False), (flash.ID7, 'bad-key', False),
                    (flash.ID7, 'prog-refused', False), (flash.ID7, 'alive', False),
                    (flash.ID8_BCP, 'mixed', True)]
    for arch, sc, key in flash_cases:
        name = 'flash %s%s' % (arch, ' fix-key' if key else '')
        if only and 'flash' not in only:
            break
        a, b, diffs, st = run_pair(name, sc, lambda p: py_flash(p, arch, key),
                                   lambda p: cs_run(dll, ['flash', ASSETS, arch, VIN_TEXT, str(p), '1' if key else '0', str(TIMEOUT_MS)]))
        compare_out(a, b, diffs, (lambda o: dict(o, log=[l for l in o.get('log', []) if 'resending (attempt' not in l]))
                    if sc in TIMED else None)
        record(name, sc, a, b, diffs, st)

    for sc in ('clean', 'busy-readback', 'refuse-activation', 'pending', 'alive', 'slow', 'slow-pending'):
        if only and 'enroll' not in only:
            break
        a, b, diffs, st = run_pair('enroll', sc, lambda p: py_enroll(p, 2), lambda p: cs_run(dll, ['enroll', ASSETS, str(p), '2']))
        compare_out(a, b, diffs)
        record('enroll x2', sc, a, b, diffs, st)

    svk_now = [str(r) for r in diag.parse_svk(__import__('fake_mgu').svk_payload(__import__('fake_mgu').SVK_ID7)).records]
    blocks = {'3000': '0102', '3001': 'aabbcc', '3002': '05', '37FE': 'ffee'}
    for sc in ('clean', 'pending', 'coding-session-refused', 'write-refused', 'write-silent', 'finalize-refused',
               'finalize-status', 'stale', 'alive'):
        if only and 'coding' not in only:
            break
        folder = make_backup(os.path.join(tmp, 'b-' + sc), VIN_TEXT, blocks, svk_now)
        a, b, diffs, st = run_pair('coding restore', sc, lambda p: py_coding(p, folder, VIN_TEXT),
                                   lambda p: cs_run(dll, ['coding', ASSETS, str(p), folder, VIN_TEXT]))
        compare_out(a, b, diffs, lambda o: dict(o, log=[l.replace(folder, '<F>') for l in o.get('log', [])]))
        record('coding restore', sc, a, b, diffs, st)
    for sc in ('clean',):
        if only and 'coding' not in only:
            break
        folder = make_backup(os.path.join(tmp, 'b-btld'), VIN_TEXT, blocks, svk_now[:1] + ['BTLD 00003F36_030.017.000'] + svk_now[2:])
        a, b, diffs, st = run_pair('coding restore (other BTLD)', sc, lambda p: py_coding(p, folder, VIN_TEXT),
                                   lambda p: cs_run(dll, ['coding', ASSETS, str(p), folder, VIN_TEXT]))
        compare_out(a, b, diffs, lambda o: dict(o, log=[l.replace(folder, '<F>') for l in o.get('log', [])]))
        record('coding restore (other BTLD)', sc, a, b, diffs, st)

    for sc, vin in (('clean', VIN_TEXT), ('clean', ''), ('slow-block', VIN_TEXT), ('no-answer', VIN_TEXT), ('stale', VIN_TEXT),
                    ('alive', VIN_TEXT), ('no-coding', VIN_TEXT)):
        if only and 'backup' not in only:
            break
        root_py = os.path.join(tmp, 'bk-py-%s-%s' % (sc, vin or 'novin'))
        root_cs = os.path.join(tmp, 'bk-cs-%s-%s' % (sc, vin or 'novin'))
        a, b, diffs, st = run_pair('coding backup', sc, lambda p: py_backup(p, root_py, vin),
                                   lambda p: cs_run(dll, ['backup', ASSETS, str(p), root_cs, vin]))

        def norm(o):
            r = o.get('result', '')
            if '|' in r:
                folder, verified = r.rsplit('|', 1)
                o = dict(o, result=os.path.basename(folder)[16:] + '|' + verified)
            return o
        compare_out(a, b, diffs, norm)
        # the files: same content apart from the time stamps
        fa = os.path.join(root_py, os.listdir(root_py)[0])
        fb = os.path.join(root_cs, os.listdir(root_cs)[0])
        ja = json.load(open(os.path.join(fa, 'backup.json')))
        jb = json.load(open(os.path.join(fb, 'backup.json')))
        ja.pop('taken')
        jb.pop('taken')
        if ja != jb:
            diffs.append('backup.json:\n      Python: %r\n      C#:     %r' % (ja, jb))
        for name in ('coding_MGU.txt', 'RESTORE.txt'):
            ta = open(os.path.join(fa, name)).read().splitlines()
            tb = open(os.path.join(fb, name), encoding='utf-8').read().splitlines()
            strip = lambda lines: [l.split('  20')[0] if l.startswith('# MGU') else l for l in lines if 'UTC' not in l or l.startswith('# MGU')]
            if strip(ta) != strip(tb):
                diffs.append('%s differs:\n      Python: %r\n      C#:     %r' % (name, ta, tb))
        # the NCD file: same name and same bytes
        na = sorted(n for n in os.listdir(fa) if n.endswith('.ncd'))
        nb = sorted(n for n in os.listdir(fb) if n.endswith('.ncd'))
        if na != nb:
            diffs.append('NCD files: Python %r, C# %r' % (na, nb))
        elif na and open(os.path.join(fa, na[0]), 'rb').read() != open(os.path.join(fb, nb[0]), 'rb').read():
            diffs.append('%s differs between Python and C#' % na[0])
        # SHA256SUMS of the C# backup must verify, and C# and Python must both load each other's backup
        try:
            coding.load_backup(fb)
        except Exception as e:  # noqa: BLE001
            diffs.append('Python cannot load the C# backup: %s' % e)
        record('coding backup' + (' (VIN read)' if not vin else ''), sc, a, b, diffs, st)

    shutil.rmtree(tmp, ignore_errors=True)
    bad = [r for r in results if r[2] != 'OK']
    print('TOTAL: %d runs, %d different' % (len(results), len(bad)))
    return 1 if bad else 0


if __name__ == '__main__':
    sys.exit(main())
