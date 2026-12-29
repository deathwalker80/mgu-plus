"""The MGU's coding as a BMW NCD file (Motorola S-record text), next to backup.json.

Format as published by Bimmhacks (installer/srec.py, v1.27.0), checked there against the
checksums of a BimmerUtility backup and against a live ENET coding capture of an HU_MGU:
  - one S0: address 0000, CAFD id (4 bytes) + version (3 bytes);
  - S2 records: 3-byte address = (DID << 8) | offset inside the DID, at most 32 data bytes;
  - one S5: the number of S2 records;
  - uppercase hex, CRLF line ends, checksum = 0xFF - (low byte of the sum of count, address
    and data bytes).
The file name is CAFD_<8 hex>_<v1>_<v2>_<v3>.ncd, versions on three digits.
"""
import re

MAX_DATA = 32
DATA_FIRST, DATA_LAST = 0x3000, 0x303F     # the coding blocks (0x37FE, the VIN pairing, is not coding data)


def _record(rtype, addr, data):
    body = bytes((len(addr) + len(data) + 1,)) + bytes(addr) + bytes(data)
    return 'S%d%s%02X' % (rtype, body.hex().upper(), 0xFF - (sum(body) & 0xFF))


def no_coding(text):
    """True for the CAFD text of a unit without coding ('none', or FFFFFFFF after a flash)."""
    return text is not None and (text == 'none' or 'FFFFFFFF' in text.upper())


def parse_cafd(text):
    """'CAFD 00003E52_008.010.101' -> ('00003E52', (8, 10, 101)), or None when absent or empty."""
    m = re.search(r'CAFD[ _]([0-9A-Fa-f]{8})_(\d{1,3})[._](\d{1,3})[._](\d{1,3})', text or '')
    if not m or m.group(1).upper() == 'FFFFFFFF':
        return None
    return m.group(1).upper(), (int(m.group(2)), int(m.group(3)), int(m.group(4)))


def file_name(cafd_id, version):
    return 'CAFD_%s_%03d_%03d_%03d.ncd' % (cafd_id, version[0], version[1], version[2])


def write(cafd_id, version, coding):
    """coding: {'3000': hex, ...} -> the NCD text. Only the coding blocks 0x3000-0x303F, in order."""
    lines = [_record(0, b'\x00\x00', bytes.fromhex(cafd_id) + bytes(version))]
    count = 0
    for key in sorted(coding, key=lambda k: int(k, 16)):
        did = int(key, 16)
        if not DATA_FIRST <= did <= DATA_LAST:
            continue
        data = bytes.fromhex(coding[key])
        for off in range(0, len(data), MAX_DATA):
            lines.append(_record(2, bytes((did >> 8, did & 0xFF, off)), data[off:off + MAX_DATA]))
            count += 1
    lines.append(_record(5, bytes((count >> 8, count & 0xFF)), b''))
    return '\r\n'.join(lines) + '\r\n'
