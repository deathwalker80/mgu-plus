"""Read-only coding backup, taken before a flash.

`flash` and `fix-key` invalidate the MGU's CAFD coding, which then has to be re-applied
afterwards (README, "Back up your coding before flashing"). This reads a full record of
the coding over the same ENET link the tool already uses, so the backup needs no extra
adapter or coding tool, and writes it next to a plain-text restore note.

Every read here is UDS 0x22 (ReadDataByIdentifier) in the default session: it opens no
diagnostic session, takes no SecurityAccess and sends no write. It cannot change the car.
"""
import datetime
import hashlib
import json
import os

from . import ncd as ncd_mod
from .hsfz import MGU, Profile, match_response

# A present identifier answers at once; an absent one answers with a negative response
# at once too, so the scan is paced by this short quiet window, not by the overall cap.
P_CODING = Profile('coding-scan', 2001, 80, 50, 0)

CODING_RANGE = (0x3000, 0x3FFF)       # the MGU's coding store
IDENT_RANGE = (0xF100, 0xF1FF)        # identification (part numbers, VIN, ...)
MAX_SILENT = 16                        # this many reads with no answer at all: the unit went quiet

RESTORE_NOTE = """MGU coding backup, taken read-only before a flash
VIN:   {vin}
Taken: {taken} UTC
CAFD:  {cafd}
SVK:   {svk}

Files
- coding_MGU.txt : the MGU's coding, byte for byte ({blocks} blocks, DID 0x3000-0x3FFF),
                   read twice and compared
- {ncd_line}
- backup.json    : the same, plus the identification DIDs and the full SVK, as JSON
- SHA256SUMS     : checksums of the files above

Restoring after a flash
The flash invalidates the CAFD coding. Put it back with:
  1. MGU Plus, Coding > Restore: writes these blocks back over ENET (coding session, M7F1 key,
     finalize, VIN pairing, restart) and reads them back after the restart.
  2. E-Sys, if HU_MGU still reports the CAFD of this backup (the CAFD line above): put the .ncd
     file above in the project's NCD folder and code HU_MGU with it (Code FDL).
  3. E-Sys, if HU_MGU reports CAFD FFFFFFFF (normal after a flash): Read FA and Activate FA, read
     the SVT, right-click the CAFD entry under HU_MGU > Detect CAF for SWE (it only reads).
     - If the list has the CAFD of this backup: pick it, Code, then Code FDL with the .ncd file.
     - If it does not: pick the last one (the newest your PSdZData has) and Code (VO coding):
       HU_MGU is coded by vehicle order, from the car's FA. The .ncd file belongs to the older
       CAFD and does not fit the newer one: set your own changes again by hand, with the .ncd
       file as the record of your coding.
     The .ncd alone does not apply while the CAFD is missing. Prefer E-Sys to BimmerCode: on some
     cars BimmerCode's restore does not write the full coding back and reports no error.
Navigation maps are not coding (they live on a separate disk partition), so the flash does not
touch them. BMW Digital Key pairings and some personal settings are lost on a flash regardless.
"""


def _read_did(client, dst, ident, profile=P_CODING):
    """Payload after `62 <DID>`, or None for a negative or absent identifier. Read only."""
    return _ask_did(client, dst, ident, profile)[0]


def _ask_did(client, dst, ident, profile=P_CODING):
    """(payload or None, answered): answered is False when the unit sent nothing for this identifier, not even a
    refusal. The answer is awaited up to the overall time: a slow block is not an absent one."""
    raw = client.request(dst, bytes((0x22, ident >> 8, ident & 0xFF)), profile, own_only=True)
    x = match_response(raw, dst)
    if x is None or x.is_pending():
        return None, False
    if x.negative:
        return None, True
    head = bytes((0x62, ident >> 8, ident & 0xFF))
    return (x.data[3:] if x.data[:3] == head else None), True


def _scan(client, dst, first, last, label, log):
    """(blocks found, identifiers without any answer that have a block after them: possible holes)."""
    log('  %s (0x%04X-0x%04X)...' % (label, first, last))
    found, silent = {}, 0
    unanswered, holes = [], []
    for d in range(first, last + 1):
        body, answered = _ask_did(client, dst, d)
        if body is None:
            silent += 1
            if not answered:
                unanswered.append('%04X' % d)
            if silent >= MAX_SILENT:
                log('    stopped at 0x%04X: the unit is no longer answering this range' % d)
                break
            continue
        silent = 0
        holes, unanswered = holes + unanswered, []
        found['%04X' % d] = body.hex()
    log('    %d block(s)' % len(found))
    return found, holes


def read_vin(client, dst=MGU):
    body = _read_did(client, dst, 0xF190)
    return body.decode('ascii', 'replace').strip('\x00 ') if body else None


def backup(client, svk, out_root, vin=None, log=print):
    """Read the MGU coding (twice, compared), identification and SVK, and write the backup.

    `client` is a connected EnetClient, `svk` the already-read Svk. Returns the backup dict;
    its 'verified' is True only when every coding block read the same both times, none was
    left without an answer and the unit has its coding (after a flash it has none).
    """
    vin = (vin or read_vin(client) or 'UNKNOWN').strip()
    taken = datetime.datetime.utcnow().strftime('%Y-%m-%d %H:%M:%S')
    cafd = svk.find('CAFD')
    data = {
        'taken': taken, 'vin': vin,
        'svk': [str(r) for r in svk.records],
        'cafd': str(cafd) if cafd else 'none',
    }

    log('Reading the MGU coding and identification (read-only):')
    coding, holes = _scan(client, MGU, *CODING_RANGE, 'coding', log)
    data['coding'] = coding
    data['identification'] = _scan(client, MGU, *IDENT_RANGE, 'identification', log)[0]

    log('  verifying the coding (second read)...')
    diff = [d for d in coding if (_read_did(client, MGU, int(d, 16)) or b'').hex() != coding[d]]
    data['verified'] = not diff and not holes and bool(coding) and not ncd_mod.no_coding(data['cafd'])
    log('    %s' % ('identical: %d blocks' % len(coding) if coding and not diff and not holes
                    else ('differences in ' + ', '.join(diff)) if diff
                    else ('no answer for ' + ', '.join(holes)) if holes else 'no coding read'))
    if ncd_mod.no_coding(data['cafd']):
        log('WARNING: the head unit has no coding now (CAFD FFFFFFFF, normal after a flash): this backup cannot be used for a restore. Use the one taken before the flash.')

    folder = os.path.join(out_root, '%s-%s' % (datetime.datetime.utcnow().strftime('%Y%m%d-%H%M%S'),
                                               ''.join(c for c in vin if c.isalnum()) or 'UNKNOWN'))
    os.makedirs(folder)
    with open(os.path.join(folder, 'backup.json'), 'w') as f:
        json.dump(data, f, indent=1)
    with open(os.path.join(folder, 'coding_MGU.txt'), 'w') as f:
        f.write('# MGU (0x63) %s  VIN %s  %s UTC\n' % (data['cafd'], vin, taken))
        for d in sorted(coding):
            f.write('%s: %s\n' % (d, coding[d]))
    names = ['backup.json', 'coding_MGU.txt', 'RESTORE.txt']
    cafd_id = ncd_mod.parse_cafd(data['cafd'])
    ncd_name = ncd_mod.file_name(*cafd_id) if cafd_id and coding else None
    if ncd_name:
        with open(os.path.join(folder, ncd_name), 'wb') as f:
            f.write(ncd_mod.write(cafd_id[0], cafd_id[1], coding).encode('ascii'))
        names.append(ncd_name)
        ncd_line = '%s : the coding blocks 0x3000-0x303F as a BMW NCD file (E-Sys, BimmerUtility, Autel)' % ncd_name
    else:
        ncd_line = 'no .ncd file: the MGU reported no CAFD when the backup was taken'
    with open(os.path.join(folder, 'RESTORE.txt'), 'w') as f:
        f.write(RESTORE_NOTE.format(vin=vin, taken=taken, cafd=data['cafd'],
                                    svk=svk.summary(), blocks=len(coding), ncd_line=ncd_line))
    with open(os.path.join(folder, 'SHA256SUMS'), 'w') as f:
        for name in names:
            with open(os.path.join(folder, name), 'rb') as g:
                f.write('%s  %s\n' % (hashlib.sha256(g.read()).hexdigest(), name))

    data['folder'] = folder
    data['ncd'] = ncd_name
    return data
