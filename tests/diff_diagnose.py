"""Full diagnostics (read only) against the simulated MGU: report and JSON of the Python diagnose.py and of the C#
Diagnose, compared apart from the time stamp. python -I tests/diff_diagnose.py <MguPlus.Tests.dll>"""
import json
import os
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)
sys.path.insert(0, os.path.join(ROOT, 'tests'))
from fake_mgu import FakeMgu  # noqa: E402
import diagnose  # noqa: E402


def strip(text):
    # the time stamp, and the operating system's own words for a refused connection ("[Errno 111] Connection
    # refused" in Python, "Connection refused 127.0.0.2:6801" in .NET): only that the line is there is compared
    out = []
    for l in text.replace('\r\n', '\n').split('\n'):
        if l.startswith('Quando:'):
            continue
        out.append('ERRORE: <system message>' if l.startswith('ERRORE: ') else l)
    return out


def main():
    dll = sys.argv[1]
    bad = 0
    for gw in ('127.0.0.1', '127.0.0.2'):
        tmp = tempfile.mkdtemp()
        diagnose.HERE = os.path.join(tmp, 'py')
        s = FakeMgu('clean', 6801)
        code_py, path_py = diagnose.run(gateway=gw, open_folder=False)
        frames_py = list(s.received)
        s.close()
        time.sleep(0.3)
        s = FakeMgu('clean', 6801)
        env = dict(os.environ, XDG_DATA_HOME=os.path.join(tmp, 'cs'))
        p = subprocess.run(['dotnet', dll, 'diagnose', os.path.join(ROOT, 'data', 'assets'), gw], capture_output=True, text=True, env=env)
        frames_cs = list(s.received)
        s.close()
        time.sleep(0.3)
        out = json.loads(p.stdout)
        diffs = []
        if code_py != out['code']:
            diffs.append('code %s != %s' % (code_py, out['code']))
        if frames_py != frames_cs:
            diffs.append('frames differ: %d vs %d' % (len(frames_py), len(frames_cs)))
        ta = strip(open(path_py, encoding='utf-8').read())
        tb = strip(open(out['path'], encoding='utf-8').read())
        if ta != tb:
            diffs.append('report differs:\n%s\n---\n%s' % ('\n'.join(ta), '\n'.join(tb)))
        if code_py == 0:
            ja = json.load(open(path_py[:-4] + '.json', encoding='utf-8'))
            jb = json.load(open(out['path'][:-4] + '.json', encoding='utf-8'))
            ja.pop('quando')
            jb.pop('quando')
            if ja != jb:
                diffs.append('json differs:\n%r\n%r' % (ja, jb))
            if list(ja) != list(jb):
                diffs.append('json key order differs')
        print('diagnose gateway %-10s %s  code=%s frames=%d report=%d lines  %s' % (gw, 'OK' if not diffs else 'DIFFERENT', code_py,
                                                                               len(frames_py), len(ta), os.path.basename(path_py)))
        for d in diffs:
            print('   ', d)
        bad += 1 if diffs else 0
    print('TOTAL: %d different' % bad)
    return 1 if bad else 0


if __name__ == '__main__':
    sys.exit(main())
