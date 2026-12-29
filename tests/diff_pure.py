"""Differential test of the pure functions: the C# core (tests/MguPlus.Tests) against the Python MGU Plus 1.4.1.

Builds the inputs, runs `MguPlus.Tests pure`, computes the same things with the Python modules and compares every
field. Run from the repository root:  python -I tests/diff_pure.py <path of MguPlus.Tests.dll>
"""
import hashlib
import json
import os
import random
import subprocess
import sys
import tempfile
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)

from mgu7 import assets as assets_mod, coding, diag, discovery, enroll, flash, har, identity, store  # noqa: E402
import diagnose  # noqa: E402
import i18n  # noqa: E402
import ssh_enable  # noqa: E402

ASSETS = os.path.join(ROOT, 'data', 'assets')
CATALOG = os.path.join(ROOT, 'tests', 'MguPlus.Tests', 'data', 'catalog.json')
VIN = 'WMWXR510X0TZ12345'


MB = 1048576
STATUSES = ['absent\n', '', 'not json', '[]', 'null', '{}', 'plain\n{"version":"0.8.9"}\n'] + [json.dumps(d) for d in (
    {'version': '0.8.51', 'unit': {'hmi': 'ID7', 'firmware': 'f'}, 'components': [{'id': 'robertn_store', 'version': '0.9.64'}, {'id': 'x'}],
     'pending_reboot': [{'id': 'b'}, {'id': 'a'}, {'id': 'a'}], 'storage': {'available': 2000 * MB + 5, 'inodes': 9},
     'storage_system': {'available': 10 * MB, 'inodes': 9}, 'fallback': {'lost': False}, 'wipe_guard': None, 'safe_mode': None,
     'lost_apps': [], 'lost_held': []},
    {'storage': {'available': 512 * MB - 1}, 'storage_system': {'available': 10 * MB - 1}, 'fallback': {'lost': True},
     'safe_mode': {'at': 'x', 'reason': 'three failed starts'}, 'lost_apps': [{'id': 'a', 'version': '1', 'short': 'no room'}, {'id': 'b'}, {}, 3],
     'lost_held': [{'id': 'c', 'version': '2', 'why': 'safe mode is on'}], 'wipe_guard': {'state': 'pending', 'reason': 'next start'}},
    {'storage': None, 'storage_system': {'available': 'x'}, 'fallback': 1, 'safe_mode': {'reason': None}, 'lost_apps': None,
     'wipe_guard': {'state': 'active', 'reason': None}})]


def raw(n):
    return assets_mod.Assets().raw(n)


def rec(t, version, a, b, c):
    return bytes((t,)) + version.to_bytes(4, 'big') + bytes((a, b, c))


def svk_payload(records, prefix=b''):
    return prefix + bytes.fromhex('62 F1 01') + b''.join(rec(*r) for r in records)


def cases():
    rnd = random.Random(20261130)
    svk_cases = [
        # ID7 MGU18, software 030
        svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1234, 30, 16, 2), (5, 0x4D2, 1, 2, 3)]),
        # ID7 software 026
        svk_payload([(1, 0x5F32, 1, 0, 0), (6, 0x3F36, 26, 1, 0), (8, 0x4321, 26, 1, 0)]),
        # ID8 (major 36), unknown hardware
        svk_payload([(1, 0x6A10, 2, 0, 0), (6, 0x3F36, 36, 3, 1), (8, 0x1111, 36, 3, 1), (13, 0x2222, 36, 3, 1)]),
        # MGU BTLD, unknown hardware, software 030
        svk_payload([(1, 0x7000, 1, 0, 0), (6, 0x3F36, 30, 1, 1)]),
        # ID7 hardware 786A / 786C with software 030 (recognised), and 786C with software 036 (not ID7)
        svk_payload([(1, 0x786A, 1, 1, 4), (6, 0x3F36, 30, 16, 6), (8, 0x1234, 30, 16, 2)]),
        svk_payload([(1, 0x786C, 1, 1, 4), (6, 0x3F36, 30, 16, 6), (8, 0x1234, 30, 16, 2)]),
        svk_payload([(1, 0x786B, 1, 3, 1), (6, 0x3F36, 30, 16, 6)]),
        svk_payload([(1, 0x9537, 1, 3, 2), (6, 0x3F36, 30, 16, 6)]),
        svk_payload([(1, 0x786E, 1, 3, 2), (6, 0x3F36, 30, 16, 6), (8, 0x5CC5, 30, 16, 2)]),
        svk_payload([(1, 0x786C, 1, 1, 4), (6, 0x3F36, 36, 3, 1)]),
        # NBT EVO
        svk_payload([(1, 0x1A2B, 1, 0, 0), (6, 0x1275, 9, 0, 0), (8, 0x9999, 9, 0, 0)]),
        # no BTLD, SWFL major 36
        svk_payload([(8, 0x1111, 36, 3, 1), (8, 0x2222, 30, 3, 1)]),
        # non-strict (prefix bytes, odd length)
        svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2)], prefix=b'\x01\x02') + b'\xAA',
        # junk
        bytes.fromhex('62 F1 01 FF FF FF'),
        bytes.fromhex('7F 22 31'),
        b'',
    ]
    ip_cases = [
        bytes.fromhex('62 17 2A 00') + bytes((169, 254, 199, 99)) + bytes((255, 255, 0, 0)) + bytes((0, 0, 0, 0)),
        bytes.fromhex('00 62 17 2A 00') + bytes((10, 0, 0, 1, 255, 0, 0, 0, 1, 2, 3, 4, 9)),
        bytes.fromhex('62 17 2A 00 01 02'),
        bytes.fromhex('62 17 2B 00'),
    ]
    replies = [
        b'\x00\x00\x00\x00\x00\x11DIAGADR10BMWMAC001122334455BMWVINWMWXR510X0TZ12345',
        b'BMW\x00VINWBA1234567890123',
        b'nothing',
        b'',
        b'xxBMWVINSHORT',
    ]
    seeds = []
    for level in (2, 4, 0x12, 0x42, 0x0C):
        for _ in range(6):
            seeds.append({'seed': bytes(rnd.randrange(256) for _ in range(8)).hex(), 'level': level})
    seeds.append({'seed': '00' * 8, 'level': 2})
    seeds.append({'seed': 'ff' * 8, 'level': 2})
    challenges = ['%064X' % rnd.getrandbits(256) for _ in range(5)] + ['abc', '0' * 64, 'G' * 64]
    chal_payloads = [
        bytes.fromhex('71 01 A6 71 00') + challenges[0].encode('ascii'),
        bytes.fromhex('71 01 A6 71') + b'\x00\x00' + challenges[1].encode('ascii') + b'\x00',
        bytes.fromhex('71 01 A6 71 00') + b'short',
    ]
    installed = [
        None,
        {'hmi': None, 'firmware': 'x', 'deploy': '1', 'components': {}},
        {'hmi': 'ID7', 'firmware': 'x', 'deploy': '1', 'components': {'robertn_store': '0.0.1', 'zzz_other': '9.9'}},
        {'hmi': 'ID8', 'firmware': 'x', 'deploy': '1', 'components': {'robertn_store': '999.0.0'}},
    ]
    with open(CATALOG, encoding='utf-8') as f:
        cat = json.load(f)
    rows = store.catalog_rows(cat)
    # every catalog component installed at its latest version, then one older
    full = {r['id']: r['latest'] for r in rows}
    installed.append({'hmi': 'ID7', 'firmware': 'x', 'deploy': '1', 'components': dict(full)})
    older = dict(full)
    older['robertn_store'] = '0.0.0'
    installed.append({'hmi': None, 'firmware': 'x', 'deploy': '1', 'components': older})
    svk_now = svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1234, 30, 16, 2), (5, 0x4D2, 1, 2, 3)])
    svk_strs = [str(r) for r in diag.parse_svk(svk_now).records]
    good = {'vin': VIN, 'taken': '2026-11-30 10:00:00', 'cafd': 'CAFD 000004D2_001.002.003', 'svk': svk_strs,
            'coding': {'37FE': 'aabb', '3000': '0102', '3001': '03', '3F00': '0405'},
            'identification': {'F18C': '31323334'}, 'verified': True}
    coding_cases = [
        {'backup': good, 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': '31323334'},
        {'backup': good, 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': '99'},
        {'backup': good, 'vin': 'WMWXR510X0TZ99999', 'svk_now': svk_now.hex(), 'serial': None},
        {'backup': dict(good, verified=False), 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': None},
        {'backup': dict(good, cafd='CAFD FFFFFFFF_255.255.255'), 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': None},
        {'backup': dict(good, cafd='none'), 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': None},
        {'backup': dict(good, coding={'2FFF': '01'}), 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': None},
        {'backup': dict(good, coding={'3000': ''}), 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': None},
        {'backup': dict(good, coding={}), 'vin': VIN, 'svk_now': svk_now.hex(), 'serial': None},
        {'backup': good, 'vin': VIN, 'svk_now': svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 17, 0)]).hex(), 'serial': None},
        {'backup': good, 'vin': VIN, 'svk_now': svk_payload([(1, 0x5F32, 1, 0, 0), (6, 0x3F36, 30, 16, 2)]).hex(), 'serial': None},
        {'backup': good, 'vin': VIN, 'svk_now': svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1234, 30, 17, 0), (5, 1, 1, 1, 1)]).hex(), 'serial': None},
        {'backup': good, 'vin': VIN, 'svk_now': svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1, 30, 17, 0), (8, 0x2, 1, 1, 1)]).hex(), 'serial': None},
        {'backup': good, 'vin': None, 'svk_now': svk_now.hex(), 'serial': None},
        # CAFD already on the MGU: same id other version (refused), wiped FFFFFFFF (allowed), other id (refused)
        {'backup': good, 'vin': VIN, 'svk_now': svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1234, 30, 16, 2), (5, 0x4D2, 1, 2, 4)]).hex(), 'serial': None},
        {'backup': good, 'vin': VIN, 'svk_now': svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1234, 30, 16, 2), (5, 0xFFFFFFFF, 255, 255, 255)]).hex(), 'serial': None},
        {'backup': good, 'vin': VIN, 'svk_now': svk_payload([(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1234, 30, 16, 2), (5, 0x3E52, 1, 2, 3)]).hex(), 'serial': None},
    ]
    har_cases = [
        {'path': '/usr/share/sshd/authorized_keys.root', 'data': (identity.Identity.from_pem(raw(5)).authorized_key() + '\n').encode().hex()},
        {'path': '/etc/ssl/certs/debugCA.pem', 'data': raw(3).hex()},
        {'path': '/a', 'data': ''},
        {'path': '/x/y/z.bin', 'data': bytes(rnd.randrange(256) for _ in range(3000)).hex()},
    ]
    translator = i18n.Translator(os.path.join(ROOT, 'locales'))
    patterns = translator.catalogs['it'].get('logs', [])
    log_texts = []
    for item in patterns:
        src = item['source']
        n = src.count('{')
        sample_values = ['PRESENT', 'absent', 'ON', 'OFF', '1', 'x y', '169.254.1.2', 'open', 'not open']
        vals = [sample_values[(i + len(log_texts)) % len(sample_values)] for i in range(n)]
        text = src
        for i, v in enumerate(vals):
            text = text.replace('{%d}' % i, v)
        log_texts.append('[12:34:56] ' + text + '\n')
        log_texts.append('  ' + text)
    strings = list(translator.catalogs['it'].get('strings', {}).keys())
    for s in strings[:40]:
        log_texts.append('[01:02:03] ' + s + '\n')
    log_texts += ['plain line\n', '[12:00:00] FAILED: x\n\n[12:00:01] Battery voltage: 12.5 V (ok)\n', '\n$ ssh_enable check --yes\n',
                  'TX F4>63 type 0001: 22 f1 01\n', '[99:99:99] odd\n', 'no newline', '\r\nwindows\r\n']
    reports = [
        {'quando': '2026-11-30 10:00:00 UTC', 'gateway': '169.254.1.1', 'vin': VIN, 'mgu_ip': ['169.254.199.99', '255.255.0.0', '0.0.0.0'],
         'seriale': 'ABC', 'hardware': 'HWEL 00005F31_001.000.000', 'batteria': 12.65, 'variante': {'it': 'MGU iDrive 7', 'confidence': 'sure'},
         'cafd': ['CAFD 000004D2_001.002.003'], 'svk': ['HWEL 00005F31_001.000.000', 'BTLD 00003F36_030.016.002'],
         'ident': {'F190': {'hex': VIN.encode().hex(), 'testo': VIN}, 'F18C': {'hex': '00ff', 'testo': '\ufffd'},
                   'F100': {'hex': '41' * 50, 'testo': 'A' * 50}, 'F101': {'hex': '2d2d', 'testo': '--'}},
         'dtc': ['B7F8E5', '123456']},
        {'quando': '2026-11-30 10:00:00 UTC', 'gateway': None, 'vin': None, 'mgu_ip': None, 'seriale': None, 'hardware': None,
         'batteria': None, 'variante': None, 'cafd': [], 'svk': [], 'ident': {}, 'dtc': []},
    ]
    argvs = [
        ['check', '--yes', '--vin', VIN, '--gateway', 'auto', '--mgu-ip', '1.2.3.4', '--arch', 'id8-bcp'],
        ['flash', '--persist', '--keep-debug', '--no-unique-key', '--yes', '--vin', VIN, '--gateway', 'hotspot'],
        ['enable', '--persist', '--unique-key', '--yes'],
        ['coding-restore', '--yes', '--backup', 'F', '--dry-run', '--restart-wait', '5', '--force', '--key', 'k'],
    ]
    return {
        'vin': VIN,
        'vins': [VIN, 'wmwxr510x0tz12345', ' WMWXR510X0TZ12345 ', 'WMWXR510X0TZ1234', 'WMWXR510I0TZ12345', ''],
        'seeds': seeds,
        'challenges': challenges,
        'challenge_payloads': [p.hex() for p in chal_payloads],
        'slugs': [VIN, 'a b/c', '', 'x' * 80, 'ÀÉ'],
        'svk_payloads': [p.hex() for p in svk_cases],
        'ip_payloads': [p.hex() for p in ip_cases],
        'volts': [None, 14.1, 13.2, 13.19, 12.4, 12.39, 12.0, 11.99, 0.0],
        'replies': [r.hex() for r in replies],
        'sums_texts': ['a' * 64 + '  file.gz\n' + 'B' * 64 + ' *other.exe\r\nbad line\n' + 'c' * 63 + '  short\n', ''],
        'versions': ['0.9.33', '1.2', '1.2.3-beta+5', 'v2.0.0', 'abc', '', None, '1.2.3.4', '10.x.7'],
        'asset_names': [{'system': 'Windows', 'machine': 'AMD64'}, {'system': 'Linux', 'machine': 'aarch64'},
                        {'system': 'Darwin', 'machine': 'x86_64'}, {'system': 'Windows', 'machine': 'x86'}],
        'statuses': STATUSES,
        'classify': [{'rc': 0, 'lines': ['ok']}, {'rc': 0, 'lines': ['a', store.LINE_RESTART]}, {'rc': 2, 'lines': []},
                     {'rc': 1, 'lines': [store.LINE_RESTART]}, {'rc': 10, 'lines': []}],
        'catalog_path': CATALOG,
        'installed': installed,
        'coding': coding_cases,
        'har': har_cases,
        'log_texts': log_texts,
        'strings': strings + ['not in the catalog'],
        'split_texts': ['a\nb\n', 'a\r\nb\rc', '', '\n\n', 'x\x0by\x0cz\x1c\x1d\x1e\x85\u2028\u2029end', 'no end'],
        'ascii': ['414243', '00ff7f80', ''],
        'reports': reports,
        'argvs': argvs,
    }


def err(f):
    try:
        return f()
    except Exception as e:  # noqa: BLE001
        return 'ERROR %s' % e


def openssh_checkint_zeroed(blob):
    """An openssh-key-v1 private key with the two random check integers set to zero (cryptography draws them
    with os.urandom, so two exports of the same key differ only there)."""
    import base64
    import struct
    text = blob.decode('ascii')
    body = base64.b64decode(''.join(l for l in text.splitlines() if not l.startswith('-----')))
    pos = len(b'openssh-key-v1\0')

    def skip_string(p):
        n = struct.unpack('>I', body[p:p + 4])[0]
        return p + 4 + n
    for _ in range(3):  # cipher, kdf, kdf options
        pos = skip_string(pos)
    pos += 4  # number of keys
    pos = skip_string(pos)  # public key
    pos += 4  # length of the private section
    body = body[:pos] + b'\0' * 8 + body[pos + 8:]
    lines = [l for l in text.splitlines() if l.startswith('-----')]
    return lines[0] + '|' + base64.b64encode(body).decode() + '|' + lines[1] + '|' + str(text.count('\n')) + '|' + str(
        [len(l) for l in text.splitlines()])


def frame_id(f):
    return '%d:%d:%d:%s' % (f.h.type, f.h.src, f.h.dst, hashlib.sha256(f.h.payload).hexdigest())


def expected(c):
    o = {}
    fl, pa = {}, {}
    keyfile = (identity.Identity.from_pem(raw(5)).authorized_key() + '\n').encode('ascii')
    for arch in (flash.ID7, flash.ID8_BDC3, flash.ID8_BCP):
        d = flash.FlashData.build(arch, VIN, raw(int(flash.CONTRACTS[arch][3])))
        fl[arch] = {'label': d.label, 'variant': d.variant, 'validated': d.validated, 'transfer_bytes': d.transfer_bytes,
                    'frames': [frame_id(f) for f in d.frames], 'kinds': [f.kind for f in d.frames],
                    'parts': [[p.start, p.end, p.index, p.count] for p in d.parts],
                    'part_at': [d.part_at(i) for i in range(len(d.frames))]}
        try:
            info = flash.patch_region_file(d, ssh_enable.Tool.SSH_KEY_PATH, keyfile)
            pa[arch] = {'rd_index': info['rd_index'], 'transfer_indices': info['transfer_indices'],
                        'region_bytes': info['region_bytes'], 'frames': [frame_id(f) for f in d.frames]}
        except Exception as e:  # noqa: BLE001
            pa[arch] = 'ERROR %s' % e
    o['flash'] = fl
    o['patch'] = pa
    o['normalize_vin'] = {v: err(lambda v=v: flash.FlashData._normalize_vin(v)) for v in c['vins']}
    ops = flash.SecurityOperands(raw(7))
    o['keys'] = [err(lambda s=s: ops.compute_key_payload(bytes.fromhex(s['seed']), s['level']).hex()) for s in c['seeds']]
    ek = enroll.RsaKeyPair.from_pem_bytes(raw(1), expect_pkcs8=True)
    pk = enroll.RsaKeyPair.from_pem_bytes(raw(4), expect_pkcs8=False)
    certs = {}
    for ch in c['challenges']:
        def one(ch=ch):
            cert = enroll.build_certificate(ch, ek, raw(3), pk)
            return '%s|%s|%s' % (cert.der.hex(), cert.pem.hex(), enroll.build_install_request(cert, raw(3)).hex())
        certs[ch] = err(one)
    o['certs'] = certs
    o['challenge_text'] = [err(lambda p=p: enroll.extract_challenge_text(bytes.fromhex(p))) for p in c['challenge_payloads']]
    ident = identity.Identity.from_pem(raw(5), comment='mgu-root@' + VIN)
    fp = ident.fingerprints()
    paths = {name: 'C:\\keys\\' + name for name in ident.formats()}
    o['identity'] = {'formats': {k: v.hex() for k, v in ident.formats().items()}, 'authorized': ident.authorized_key(),
                     'sha256': fp['sha256'], 'md5': fp['md5'], 'describe': identity.describe(ident, paths),
                     'slug': [identity._slug(s) for s in c['slugs']]}
    o['identity_other'] = []
    for n in (1, 4):
        k = identity.Identity.from_pem(raw(n), 'c%d' % n)
        o['identity_other'].append('|'.join('%s=%s' % (name, hashlib.sha256(b).hexdigest()) for name, b in sorted(k.formats().items())))
    svks = []
    for p in c['svk_payloads']:
        try:
            s = diag.parse_svk(bytes.fromhex(p))
            v = diag.detect_variant(s)
            svks.append({'records': [str(r) for r in s.records], 'summary': s.summary(), 'supported': s.is_supported_mgu(),
                         'nbt': s.is_nbt(), 'variant': {k: v[k] for k in ('code', 'family', 'confidence', 'software', 'it', 'en')}})
        except Exception as e:  # noqa: BLE001
            svks.append('ERROR %s' % e)
    o['svk'] = svks
    o['ip'] = [err(lambda p=p: ','.join(diag.parse_mgu_ip(bytes.fromhex(p)))) for p in c['ip_payloads']]
    o['battery'] = [diag.battery_level(v) for v in c['volts']]
    o['discovery'] = [discovery.parse_reply(bytes.fromhex(r)) for r in c['replies']]
    o['sums'] = [store.parse_sums(t) for t in c['sums_texts']]
    o['versions'] = [list(store.parse_version(v)) for v in c['versions']]
    o['asset_names'] = [err(lambda a=a: store.asset_name(a['system'], a['machine'])) for a in c['asset_names']]
    o['statuses'] = [err(lambda t=t: store.parse_installed(t)) for t in c['statuses']]
    o['classify'] = [store.classify(x['rc'], x['lines']) for x in c['classify']]
    with open(c['catalog_path'], encoding='utf-8') as f:
        rows = store.catalog_rows(json.load(f))

    def row(r):
        return {'id': r['id'], 'kind': r.get('kind'), 'latest': r.get('latest'), 'optional': r.get('optional', False), 'hmi': r.get('hmi'),
                'titles': r.get('titles'), 'installed': r.get('installed'), 'state': r.get('state')}
    o['catalog_rows'] = [row(r) for r in rows]
    o['compare'] = []
    for inst in c['installed']:
        cmp = store.compare(rows, inst)
        o['compare'].append({'rows': [row(r) for r in cmp], 'summary': store.summarize(cmp, inst)})
    o['coding'] = []
    for cc in c['coding']:
        b = dict(cc['backup'], folder='F')
        plan = err(lambda b=b: ','.join('%04X=%s' % (d, data.hex()) for d, data in coding.plan(b)))

        def chk(cc=cc, b=b):
            now = diag.parse_svk(bytes.fromhex(cc['svk_now']))
            serial = bytes.fromhex(cc['serial']) if cc['serial'] is not None else None
            return '|'.join(coding.check_backup(b, cc['vin'], now, serial))
        o['coding'].append({'plan': plan, 'check': err(chk)})
    hs = []
    for h in c['har']:
        data = bytes.fromhex(h['data'])
        files = har.dirs_for(h['path'], 1234567) + [har.HarFile(h['path'], data=data, mode=har.FILE_MODE, mtime=1234567)]
        region = har.build_region(files)
        hs.append({'region': region.hex(), 'zlib': zlib.compress(data, 9).hex(),
                   'parsed': ['%s|%s|%d|%s' % (p, 'True' if d else 'False', m, b.hex()) for p, d, m, b in har.parse_region(region)]})
    o['har'] = hs
    o['zlib_key'] = zlib.compress(keyfile, 9).hex()
    tr = i18n.Translator(os.path.join(ROOT, 'locales'))
    tr.select('it')
    o['i18n_log'] = [tr.log(t, keep_original=False) for t in c['log_texts']]
    o['i18n_t'] = [tr.t(s) for s in c['strings']]
    o['splitlines'] = [t.splitlines() for t in c['split_texts']]
    o['ascii_replace'] = [bytes.fromhex(t).decode('ascii', 'replace') for t in c['ascii']]
    o['report'] = [diagnose._report_text(r) for r in c['reports']]
    o['argv'] = []
    for a in c['argvs']:
        def parse(a=a):
            import argparse  # noqa: F401
            ns = ssh_enable_parse(a)
            return ';'.join(str(x) for x in (ns.action, ns.gateway, ns.vin, ns.arch, ns.mgu_ip, ns.restart_wait, ns.force,
                                              ns.unique_key, ns.persist, ns.keep_debug, ns.key, ns.backup, ns.dry_run))
        o['argv'].append(err(parse))
    return o


def ssh_enable_parse(argv):
    """The argparse of ssh_enable.main, without running the tool."""
    captured = {}
    real = ssh_enable.Tool

    class Stop(Exception):
        pass

    class Fake:
        def __init__(self, args):
            captured['args'] = args
            raise Stop()
    ssh_enable.Tool = Fake
    try:
        try:
            ssh_enable.main(list(argv) + ['--no-log'])
        except Stop:
            pass
    finally:
        ssh_enable.Tool = real
    return captured['args']


def compare(path, a, b, out):
    if isinstance(a, dict) and isinstance(b, dict):
        for k in sorted(set(a) | set(b)):
            if k not in a or k not in b:
                out.append('%s.%s: missing on the %s side' % (path, k, 'C#' if k not in b else 'Python'))
                continue
            compare('%s.%s' % (path, k), a[k], b[k], out)
    elif isinstance(a, list) and isinstance(b, list):
        if len(a) != len(b):
            out.append('%s: length %d (Python) != %d (C#)' % (path, len(a), len(b)))
        for i, (x, y) in enumerate(zip(a, b)):
            compare('%s[%d]' % (path, i), x, y, out)
    elif a != b:
        out.append('%s:\n    Python: %r\n    C#:     %r' % (path, a if not isinstance(a, str) or len(a) < 300 else a[:300] + '...',
                                                         b if not isinstance(b, str) or len(b) < 300 else b[:300] + '...'))


def count_leaves(x):
    if isinstance(x, dict):
        return sum(count_leaves(v) for v in x.values())
    if isinstance(x, list):
        return sum(count_leaves(v) for v in x) or 1
    return 1


def main():
    dll = sys.argv[1]
    c = cases()
    tmp = tempfile.mkdtemp(prefix='mgu-diff-')
    cp = os.path.join(tmp, 'cases.json')
    op = os.path.join(tmp, 'out.json')
    with open(cp, 'w', encoding='utf-8') as f:
        json.dump(c, f)
    subprocess.run(['dotnet', dll, 'pure', ASSETS, cp, op], check=True)
    with open(op, encoding='utf-8') as f:
        got = json.load(f)
    want = expected(c)
    # the OpenSSH exports carry random check integers: compared with them set to zero
    for side in (want, got):
        side['identity']['formats']['id_rsa'] = openssh_checkint_zeroed(bytes.fromhex(side['identity']['formats']['id_rsa']))
        side['identity_other'] = [x.split('|') for x in side['identity_other']]
        for entry in side['identity_other']:
            for i, kv in enumerate(entry):
                if kv.startswith('id_rsa='):
                    entry[i] = 'id_rsa=(random check integers, compared below)'
    for n in (1, 4):
        k = identity.Identity.from_pem(raw(n), 'c%d' % n)
        want.setdefault('openssh_other', []).append(openssh_checkint_zeroed(k.openssh_private()))
    got['openssh_other'] = [openssh_checkint_zeroed(bytes.fromhex(x)) for x in got['openssh_other']]
    diffs = []
    compare('', want, got, diffs)
    for section in sorted(want):
        n = count_leaves(want[section])
        bad = sum(1 for d in diffs if d.startswith('.' + section + '.') or d.startswith('.' + section + '[') or d.startswith('.' + section + ':'))
        print('%-16s %6d values  %s' % (section, n, 'OK' if bad == 0 else '%d DIFFERENT' % bad))
    for d in diffs[:80]:
        print(d)
    print('TOTAL: %d values, %d differences' % (count_leaves(want), len(diffs)))
    return 1 if diffs else 0


if __name__ == '__main__':
    sys.exit(main())
