"""Whole actions of MGU Plus (ssh_enable.py Tool) against the simulated MGU on 127.0.0.1:6801: the Python 1.4.1 run
and the C# run must send the same frames and write the same log (time stamps, durations and temporary folders
apart). Root SSH is not reachable in the simulation (port 22 of this PC is closed), so these runs follow the paths
"SSH not active / login not verified". Run from the repository root:
    python -I tests/diff_tool.py <path of MguPlus.Tests.dll> [action ...]
"""
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)
sys.path.insert(0, os.path.join(ROOT, 'tests'))

from fake_mgu import FakeMgu, VIN  # noqa: E402
from mgu7 import identity as identity_mod, store as store_mod  # noqa: E402
import ssh_enable  # noqa: E402

ASSETS = os.path.join(ROOT, 'data', 'assets')
VIN_TEXT = VIN.decode()
COMMON = ['--yes', '--gateway', '127.0.0.1', '--mgu-ip', '127.0.0.1']


def py_tool(argv, data_root):
    ssh_enable.HERE = data_root
    os.makedirs(data_root, exist_ok=True)
    shutil.copyfile(os.path.join(ROOT, 'sshd-always-on.sh'), os.path.join(data_root, 'sshd-always-on.sh'))
    identity_mod.ENROLL_DIR = os.path.join(data_root, 'data', 'enrollments')
    store_mod.STORE_DIR = os.path.join(data_root, 'data', 'mgu-store')
    store_mod.STATE_FILE = os.path.join(store_mod.STORE_DIR, 'state.json')
    store_mod.write_state.__defaults__ = (store_mod.STATE_FILE,)
    store_mod.fetch_catalog.__defaults__ = (store_mod.CATALOG_URL, store_mod.STORE_DIR)
    buf = io.StringIO()
    saved = sys.stdout
    sys.stdout = buf
    try:
        try:
            rc = ssh_enable.main(argv)
        except SystemExit as e:
            print('[00:00:00] %s' % e)
            rc = e.code if isinstance(e.code, int) else 1
    finally:
        sys.stdout = saved
    lines = [re.sub(r'^\[\d\d:\d\d:\d\d\] ', '', l) for l in buf.getvalue().splitlines()]
    state = None
    if os.path.isfile(store_mod.STATE_FILE):
        with open(store_mod.STATE_FILE) as f:
            s = json.load(f)
        car = s.get('car')
        state = {'car': None if car is None else {
            'error': car.get('error'), 'via': car.get('via'), 'vin': car.get('vin'), 'gateway': car.get('gateway'),
            'mgu_ip': car.get('mgu_ip'), 'svk': car.get('svk'), 'hardware': car.get('hardware'), 'serial': car.get('serial'),
            'battery': car.get('battery'), 'variant': (car.get('variant') or {}).get('code')},
            'root': s.get('root'), 'catalog_rows': len((s.get('catalog') or {}).get('rows') or []) if s.get('catalog') else None}
    return {'rc': rc, 'log': lines, 'state': state}


def cs_tool(dll, argv, data_root):
    env = dict(os.environ, XDG_DATA_HOME=data_root)
    p = subprocess.run(['dotnet', dll, 'tool', ASSETS] + argv, capture_output=True, text=True, timeout=1800, env=env)
    if p.returncode != 0:
        raise RuntimeError('C# run failed: %s\n%s' % (p.stdout, p.stderr))
    return json.loads(p.stdout)


def normalize(lines, roots):
    out = []
    for l in lines:
        for r, tag in roots:
            l = l.replace(r, tag)
        l = re.sub(r'\(\d+ ms\)', '(N ms)', l)
        l = re.sub(r'session \d{4}-\d\d-\d\d \d\d:\d\d:\d\d UTC', 'session <time> UTC', l)
        l = re.sub(r'Full session log: .*', 'Full session log: <file>', l)
        l = re.sub(r'previous-key-\d{8}-\d{6}', 'previous-key-<time>', l)
        l = re.sub(r'\d{8}-\d{6}-', '<time>-', l)
        l = re.sub(r'\d{4}-\d\d-\d\d \d\d:\d\d:\d\d UTC', '<time> UTC', l)
        l = re.sub(r'unit-\d{8}T\d{6}Z', 'unit-<time>', l)
        l = re.sub(r'SHA256:[A-Za-z0-9+/=]+', 'SHA256:<fp>', l)
        l = re.sub(r'MD5:[0-9a-f:]+', 'MD5:<fp>', l)
        l = re.sub(r'ssh-rsa [A-Za-z0-9+/=]+', 'ssh-rsa <key>', l)
        l = l.replace('\\', '/')
        out.append(l)
    return out


def main():
    dll = sys.argv[1]
    only = sys.argv[2:]
    tmp = tempfile.mkdtemp(prefix='mgu-tool-')
    py_root = os.path.join(tmp, 'py')
    cs_root = os.path.join(tmp, 'cs')
    cs_data = os.path.join(cs_root, 'MGU-Plus')
    runs = [
        ('status', ['status'] + COMMON),
        ('close', ['close'] + COMMON),
        ('preflight', ['preflight'] + COMMON),
        ('check', ['check'] + COMMON),
        ('coding-restore', ['coding-restore'] + COMMON),
        ('coding-restore dry', ['coding-restore', '--dry-run'] + COMMON),
        ('enter-prog', ['enter-prog', '--arch', 'id7'] + COMMON),
        ('exit-prog', ['exit-prog'] + COMMON),
        ('enable', ['enable', '--persist', '--no-unique-key'] + COMMON),
        ('disable', ['disable'] + COMMON),
        ('persist', ['persist'] + COMMON),
        ('store', ['store'] + COMMON),
        ('flash no VIN', ['flash'] + COMMON),
        ('flash', ['flash', '--persist', '--no-unique-key', '--vin', VIN_TEXT, '--restart-wait', '1', '--arch', 'id7'] + COMMON),
        ('fix-key', ['fix-key', '--vin', VIN_TEXT, '--restart-wait', '1', '--arch', 'id7'] + COMMON),
        ('hotspot enable', ['enable', '--yes', '--gateway', 'hotspot']),
    ]
    # With a local sshd on 127.0.0.1:22 whose AuthorizedKeysFile holds the public line of the baked root key
    # (tests/README: the same file the unit reads), the paths where root SSH answers run too.
    akf = os.environ.get('MGU_TEST_AKF')
    if akf:
        runs += [
            ('check ssh', ['check'] + COMMON),
            ('enable ssh', ['enable', '--no-unique-key', '--vin', VIN_TEXT] + COMMON),
            ('enable unique', ['enable', '--unique-key', '--vin', VIN_TEXT] + COMMON),
            ('enable after unique', ['enable', '--no-unique-key', '--vin', VIN_TEXT] + COMMON),
            ('enable persist', ['enable', '--persist', '--keep-debug', '--no-unique-key', '--vin', VIN_TEXT] + COMMON),
            ('persist ssh', ['persist', '--vin', VIN_TEXT] + COMMON),
            ('disable ssh', ['disable', '--vin', VIN_TEXT] + COMMON),
            ('store-restart', ['store-restart', '--vin', VIN_TEXT] + COMMON),
        ]
    # the same actions against a unit that behaves differently (tests/fake_mgu.py)
    scenarios = {'status audio-faults': 'audio-faults', 'check audio-faults': 'audio-faults', 'status slow': 'slow',
                 'check slow': 'slow', 'close slow': 'slow-pending',
                 'preflight no-coding': 'no-coding', 'coding-restore no-coding': 'no-coding'}
    runs += [(name, [name.split()[0], '--vin', VIN_TEXT] + COMMON) for name in scenarios]
    scenarios.update({'fix-key refused': 'refuse-activation', 'enable refused': 'refuse-activation'})
    runs += [('fix-key refused', ['fix-key', '--vin', VIN_TEXT, '--restart-wait', '1', '--arch', 'id7'] + COMMON),
             ('enable refused', ['enable', '--no-unique-key', '--vin', VIN_TEXT] + COMMON)]
    bad = 0
    for name, argv in runs:
        if only and name not in only:
            continue
        if akf:
            shutil.copyfile(akf + '.base', akf)
        s1 = FakeMgu(scenarios.get(name, 'clean'), 6801)
        t0 = time.time()
        a = py_tool(argv, py_root)
        t1 = time.time()
        s1.close()
        time.sleep(0.3)
        if akf:
            shutil.copyfile(akf + '.base', akf)
        s2 = FakeMgu(scenarios.get(name, 'clean'), 6801)
        b = cs_tool(dll, argv, cs_root)
        t2 = time.time()
        s2.close()
        time.sleep(0.3)
        diffs = []
        if s1.received != s2.received:
            n = min(len(s1.received), len(s2.received))
            first = next((i for i in range(n) if s1.received[i] != s2.received[i]), n)
            diffs.append('frames: Python %d, C# %d, first difference #%d\n      Python: %s\n      C#:     %s' % (
                len(s1.received), len(s2.received), first, str(s1.received[first])[:160] if first < len(s1.received) else '-',
                str(s2.received[first])[:160] if first < len(s2.received) else '-'))
        if a['rc'] != b['rc']:
            diffs.append('exit code: Python %s, C# %s' % (a['rc'], b['rc']))
        la = normalize(a['log'], [(os.path.join(py_root, 'data'), '<DATA>'), (py_root, '<ROOT>')])
        lb = normalize(b['log'], [(os.path.join(cs_data, 'data'), '<DATA>'), (cs_root, '<ROOT>')])
        if os.environ.get("DEBUG_TOOL"):
            print(b["log"][-6:])
        if la != lb:
            n = min(len(la), len(lb))
            first = next((i for i in range(n) if la[i] != lb[i]), n)
            diffs.append('log: Python %d lines, C# %d lines, first difference at line %d\n      Python: %r\n      C#:     %r' % (
                len(la), len(lb), first, la[first] if first < len(la) else '-', lb[first] if first < len(lb) else '-'))
        if name == 'check' and a['state'] != b.get('state'):
            diffs.append('state:\n      Python: %r\n      C#:     %r' % (a['state'], b.get('state')))
        status = 'OK' if not diffs else 'DIFFERENT'
        bad += 1 if diffs else 0
        last = [l for l in la if l.strip()][-1] if la else ''
        print('%-20s %-9s rc=%s frames=%-4d lines=%-4d py=%.0fs cs=%.0fs  last: %s' % (name, status, a['rc'], len(s1.received), len(la),
                                                                                 t1 - t0, t2 - t1, last[:120]))
        for d in diffs:
            print('    ' + d)
        sys.stdout.flush()
    shutil.rmtree(tmp, ignore_errors=True)
    print('TOTAL: %d different' % bad)
    return 1 if bad else 0


if __name__ == '__main__':
    sys.exit(main())
