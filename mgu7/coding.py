"""Riscrive sulla MGU, via ENET, la codifica salvata da "Backup codifica"
(preflight.py), senza passare da E-Sys dopo il flash.

La sequenza è quella che la MGU accetta per una codifica, uguale in due fonti
indipendenti: il motore di ripristino dell'app di riferimento (MGU Store
Manager Installator 1.8.2, modulo coding_restore_engine) e la cattura ENET di
una codifica HU_MGU pubblicata da Bimmhacks (v1.27.0):
    10 03                 sessione estesa
    10 41                 sessione di codifica
    27 01 FF FF FF FF     richiesta seed
    27 02 <chiave>        chiave M7F1 (la stessa del flash, data/assets/07)
    2E <DID> <dati>       ogni blocco di codifica 0x3000-0x303F, riletto subito
    31 01 0F 01           finalizzazione della codifica
    2E 37 FE <VIN corto>  abbinamento VIN, dopo la finalizzazione
    11 01                 riavvio
Dopo il riavvio i blocchi vengono riletti e confrontati col backup, poi si
cancellano gli errori della MGU (14 FF FF FF).

Prudenza:
  - si scrivono solo i blocchi del backup di QUESTA auto (stesso VIN, stesso
    hardware, numero di serie e bootloader);
  - senza sessione di codifica o senza accesso di sicurezza non si scrive nulla;
  - al primo rifiuto o silenzio della MGU ci si ferma, senza ripetere la
    scrittura (come l'app di riferimento: nessun retry, nessun rollback);
  - ogni blocco scritto viene riletto e confrontato;
  - qualunque cosa succeda, alla fine la MGU viene riavviata;
  - ogni comando e ogni risposta finiscono nel registro.
Nel caso peggiore la MGU resta senza codifica, come dopo il flash: si rimedia
con E-Sys. La scrittura della codifica non tocca il firmware.
"""

import hashlib
import json
import os
import time

from .flash import (RESET_REACHABLE_POLL_MS, RESET_REACHABLE_WAIT_MS, RESPONSE_TIMEOUT_MS,
                    SecurityOperands, extract_seed)
from .hsfz import MGU, TYPE_DIAG, HsfzError, UdsReject
from . import ncd as ncd_mod

CODING_FIRST, CODING_LAST = 0x3000, 0x3FFF   # area letta dal backup
CODING_DATA_LAST = 0x303F            # i blocchi di codifica che si riscrivono (0x3000-0x3016 sulle MGU viste)
CPS_DID = 0x37FE                     # abbinamento VIN (VIN corto): si scrive dopo la finalizzazione
CAFD_EMPTY = 'FFFFFFFF'

REQ_EXTENDED = bytes.fromhex('10 03')
REQ_CODING_SESSION = bytes.fromhex('10 41')
REQ_FINALIZE = bytes.fromhex('31 01 0F 01')
REQ_RESET = bytes.fromhex('11 01')
REQ_CLEAR_DTC = bytes.fromhex('14 FF FF FF')
SEED_LEVEL = 0x01                    # 27 01 / 27 02, come l'app di riferimento
WRITE_TIMEOUT_MS = 30000             # una scrittura di codifica può richiedere più di una lettura

# Risposte negative UDS (ISO 14229) che possono comparire qui, per il registro.
NRC_TEXT = {
    0x10: 'generalReject', 0x11: 'serviceNotSupported', 0x12: 'subFunctionNotSupported',
    0x13: 'incorrectMessageLengthOrInvalidFormat', 0x14: 'responseTooLong', 0x21: 'busyRepeatRequest',
    0x22: 'conditionsNotCorrect', 0x24: 'requestSequenceError', 0x31: 'requestOutOfRange',
    0x33: 'securityAccessDenied', 0x35: 'invalidKey', 0x36: 'exceededNumberOfAttempts',
    0x37: 'requiredTimeDelayNotExpired', 0x72: 'generalProgrammingFailure',
    0x7E: 'subFunctionNotSupportedInActiveSession', 0x7F: 'serviceNotSupportedInActiveSession',
}
# Una sessione appena chiesta dopo un reset può rispondere così finché la MGU riparte.
SESSION_NOT_READY = (0x22, 0x7E, 0x7F)


class CodingError(Exception):
    """Il ripristino si è fermato; il messaggio dice dove e perché."""


def _hex(data):
    return bytes(data).hex(' ').upper()


def _nrc(nrc):
    return '0x%02X %s' % (nrc, NRC_TEXT.get(nrc, ''))


# --- backup ----------------------------------------------------------------

def find_backups(root, vin=None):
    """I backup in *root* (data/preflight), dal più recente: dict con folder, vin,
    taken, cafd, blocks, verified (False anche per un backup fatto a codifica già cancellata). Con *vin* solo quelli di quell'auto."""
    found = []
    if not os.path.isdir(root):
        return found
    for name in os.listdir(root):
        folder = os.path.join(root, name)
        path = os.path.join(folder, 'backup.json')
        try:
            with open(path, 'r', encoding='utf-8') as f:
                data = json.load(f)
        except (OSError, ValueError):
            continue
        if vin and (data.get('vin') or '').upper() != vin.upper():
            continue
        found.append({'folder': folder, 'vin': data.get('vin'), 'taken': data.get('taken') or '',
                      'cafd': data.get('cafd'), 'blocks': len(data.get('coding') or {}),
                      'verified': bool(data.get('verified')) and not ncd_mod.no_coding(data.get('cafd'))})
    found.sort(key=lambda b: b['taken'], reverse=True)
    return found


def load_backup(folder):
    """Legge un backup e ne controlla l'integrità (SHA256SUMS scritto dal backup)."""
    path = os.path.join(folder, 'backup.json')
    with open(path, 'rb') as f:
        raw = f.read()
    sums = os.path.join(folder, 'SHA256SUMS')
    if os.path.isfile(sums):
        with open(sums, 'r', encoding='utf-8') as f:
            want = {line.split(None, 1)[1].strip(): line.split(None, 1)[0]
                    for line in f if len(line.split(None, 1)) == 2}
        if want.get('backup.json') and want['backup.json'] != hashlib.sha256(raw).hexdigest():
            raise CodingError('backup.json in %s non corrisponde al suo SHA256SUMS: backup alterato' % folder)
    data = json.loads(raw.decode('utf-8'))
    data['folder'] = folder
    return data


def plan(backup):
    """I blocchi di codifica da scrivere, [(did, dati)], 0x3000-0x303F in ordine.
    Il 37FE (abbinamento VIN) non è un blocco di codifica: si scrive a parte,
    dopo la finalizzazione (vedi short_vin)."""
    blocks = []
    for key, value in (backup.get('coding') or {}).items():
        did = int(key, 16)
        if not CODING_FIRST <= did <= CODING_LAST:
            raise CodingError('il backup contiene il DID 0x%04X fuori dall\'area di codifica' % did)
        if did == CPS_DID or did > CODING_DATA_LAST:
            continue
        data = bytes.fromhex(value)
        if not data:
            raise CodingError('il blocco 0x%04X del backup è vuoto' % did)
        blocks.append((did, data))
    blocks.sort(key=lambda b: b[0])
    if not blocks:
        raise CodingError('il backup non contiene blocchi di codifica (0x3000-0x303F)')
    return blocks


def short_vin(backup, vin):
    """Il contenuto del 37FE: quello letto nel backup se valido, altrimenti le
    ultime 7 cifre del VIN in ASCII (come nella cattura di Bimmhacks)."""
    saved = (backup.get('coding') or {}).get('%04X' % CPS_DID) or (backup.get('coding') or {}).get('%04x' % CPS_DID)
    if saved:
        data = bytes.fromhex(saved)
        if data and any(b not in (0x00, 0xFF) for b in data):
            return data
    v = (vin or backup.get('vin') or '').strip().upper()
    if len(v) != 17:
        raise CodingError('VIN completo necessario per l\'abbinamento 0x37FE')
    return v[-7:].encode('ascii')


def _svk_records(svk_strings, name):
    return sorted(s for s in svk_strings if s.split(' ', 1)[0] == name)


def check_backup(backup, vin, svk_now, serial_now=None):
    """Controlli prima di scrivere. Bloccanti (CodingError): backup non verificato,
    VIN diverso, hardware (HWEL) o numero di serie diversi = un'altra unità,
    bootloader (BTLD) diverso = MGU aggiornata a un'altra versione dopo il
    backup, su cui una codifica vecchia non va riscritta; una CAFD già presente
    sulla MGU ma diversa da quella del backup (identificativo o versione) = i
    blocchi del backup sono di un'altra CAFD (una CAFD FFFFFFFF, cancellata dal
    flash, non blocca). Restituisce gli avvisi
    non bloccanti (i moduli software cambiati: il flash di debug ne riscrive uno)."""
    if not backup.get('verified'):
        raise CodingError('il backup non è verificato (le due letture non coincidevano): non lo riscrivo')
    if ncd_mod.no_coding(backup.get('cafd')):
        raise CodingError('il backup è stato fatto con la codifica già cancellata (%s): non lo riscrivo. Serve quello '
                          'fatto prima del flash' % backup.get('cafd'))
    if not vin or (backup.get('vin') or '').upper() != vin.upper():
        raise CodingError('il backup è del VIN %s, l\'auto collegata è %s' % (backup.get('vin'), vin or '?'))
    before = backup.get('svk') or []
    now = [str(r) for r in svk_now.records]
    if _svk_records(before, 'HWEL') != _svk_records(now, 'HWEL'):
        raise CodingError('hardware (HWEL) della MGU diverso da quello del backup: non è la stessa unità')
    serial_then = ((backup.get('identification') or {}).get('F18C') or '').lower()
    if serial_then and serial_now and serial_then != serial_now.hex():
        raise CodingError('numero di serie della MGU diverso da quello del backup: non è la stessa unità')
    if _svk_records(before, 'BTLD') != _svk_records(now, 'BTLD'):
        raise CodingError('la MGU riporta un bootloader diverso da quello del backup (adesso %s, nel backup %s): '
                          'non riscrivo una codifica presa su un\'altra versione software. Se la MGU non è stata '
                          'aggiornata, spegni e riaccendi il quadro e riprova; se è stata aggiornata, ricodificala '
                          'da FA (VO) con E-Sys'
                          % (', '.join(_svk_records(now, 'BTLD')) or '?', ', '.join(_svk_records(before, 'BTLD')) or '?'))
    cafd_text_now = next((r for r in now if r.startswith('CAFD')), '')
    cafd_then = ncd_mod.parse_cafd(backup.get('cafd'))
    cafd_now = ncd_mod.parse_cafd(cafd_text_now)
    if cafd_then and cafd_now and cafd_then != cafd_now:
        raise CodingError('la MGU ha già una CAFD diversa da quella del backup (adesso %s, nel backup %s): i blocchi del '
                          'backup appartengono a un\'altra CAFD e non li riscrivo. Ricodifica HU_MGU da FA (VO) con '
                          'E-Sys, poi rifai a mano le tue modifiche' % (cafd_text_now, backup.get('cafd')))
    changed = sorted(set(_svk_records(now, 'SWFL')) - set(_svk_records(before, 'SWFL')))
    warnings = []
    if len(changed) == 1:
        warnings.append('un modulo software cambiato dal flash di debug (atteso): %s' % changed[0])
    elif changed:
        warnings.append('%d moduli software diversi dal backup: %s' % (len(changed), ', '.join(changed)))
    return warnings


# --- scrittura ----------------------------------------------------------------

class Restorer:
    """Esegue la sequenza sulla MGU tramite un EnetClient già connesso."""

    def __init__(self, client, operands_blob, log, timeout_ms=RESPONSE_TIMEOUT_MS,
                 reachable_wait_ms=RESET_REACHABLE_WAIT_MS, reachable_poll_ms=RESET_REACHABLE_POLL_MS,
                 sleep=time.sleep, clock=time.monotonic):
        self.client = client
        self.operands = SecurityOperands(operands_blob)
        self.log = log
        self.timeout_ms = timeout_ms
        self.reachable_wait_ms = reachable_wait_ms
        self.reachable_poll_ms = reachable_poll_ms
        self.sleep = sleep
        self.clock = clock
        self.write_started = False

    # trasporto
    def _send(self, payload, what, timeout_ms=None):
        self.log('  TX %s  (%s)' % (_hex(payload), what))
        resp = self.client.await_answer(MGU, payload, timeout_ms or self.timeout_ms)
        if resp.timeout:
            self.log('  RX nessuna risposta')
            return None
        if resp.type != TYPE_DIAG:
            self.log('  RX frame del gateway tipo 0x%04X (MGU non raggiungibile)' % resp.type)
            return 'unreachable'
        x = resp.payload
        if x.negative:
            self.log('  RX %s  (rifiuto %s)' % (_hex(x.data), _nrc(x.nrc)))
        else:
            self.log('  RX %s' % _hex(x.data[:24]) + (' …' if len(x.data) > 24 else ''))
        return x

    @staticmethod
    def _why(x):
        if x is None:
            return 'nessuna risposta'
        if x == 'unreachable':
            return 'MGU non raggiungibile'
        return 'rifiuto %s' % _nrc(x.nrc)

    def _positive(self, x, request):
        return (x is not None and x != 'unreachable' and not x.negative and x.data
                and x.data[0] == (request[0] + 0x40) & 0xFF)

    def _session(self, request, what):
        """Chiede una sessione, aspettando la MGU se sta ancora ripartendo."""
        deadline = self.clock() + self.reachable_wait_ms / 1000.0
        while True:
            x = self._send(request, what)
            if self._positive(x, request):
                return True
            retry = x is None or x == 'unreachable' or (x.negative and x.nrc in SESSION_NOT_READY)
            if not retry or self.clock() >= deadline:
                return False
            self.sleep(self.reachable_poll_ms / 1000.0)

    def _reset(self):
        self.log('  TX %s  (ECUReset)' % _hex(REQ_RESET))
        resp = self.client.await_reset(MGU, REQ_RESET, self.timeout_ms)
        self.log('  RX %s' % ('nessuna risposta (normale durante il riavvio)' if resp.timeout
                              else _hex(resp.payload.data)))

    def _security_access(self):
        x = self._send(bytes((0x27, SEED_LEVEL)) + b'\xFF\xFF\xFF\xFF', 'SecurityAccess richiesta seed 0x%02X' % SEED_LEVEL)
        if not self._positive(x, b'\x27'):
            return False
        seed = extract_seed(x.data, SEED_LEVEL)
        if seed is None:
            if len(x.data) >= 2 and not any(x.data[2:]):
                self.log('  seed tutto a zero: accesso già concesso')
                return True
            self.log('  seed inatteso')
            return False
        key = self.operands.compute_key_payload(seed, SEED_LEVEL + 1)
        k = self._send(key, 'SecurityAccess chiave M7F1')
        return self._positive(k, b'\x27')

    def enter(self):
        """Sessione estesa, sessione di codifica, accesso. Senza uno dei tre non si scrive."""
        self.log('Ingresso in codifica:')
        if not self._session(REQ_EXTENDED, 'sessione estesa'):
            raise CodingError('la MGU non entra in sessione estesa: nessuna scrittura')
        if not self._session(REQ_CODING_SESSION, 'sessione di codifica'):
            raise CodingError('la MGU non concede la sessione di codifica (10 41): nessuna scrittura')
        if not self._security_access():
            raise CodingError('la MGU non concede l\'accesso di sicurezza per la codifica: nessuna scrittura')
        self.log('  accesso di codifica autorizzato dalla MGU')

    def read(self, did, what):
        x = self._send(bytes((0x22, did >> 8, did & 0xFF)), what)
        return bytes(x.data[3:]) if self._positive(x, b'\x22') else None

    def _write_one(self, did, data):
        req = bytes((0x2E, did >> 8, did & 0xFF)) + data
        x = self._send(req, 'scrivi 0x%04X, %d byte' % (did, len(data)), WRITE_TIMEOUT_MS)
        self.write_started = True
        if not self._positive(x, req):
            if x is None and self.read(did, 'rileggi 0x%04X dopo il silenzio' % did) == data:
                self.log('  la MGU non ha risposto ma 0x%04X risulta scritto' % did)
                return
            raise CodingError('blocco 0x%04X non scritto (%s)' % (did, self._why(x)))
        if self.read(did, 'rileggi 0x%04X' % did) != data:
            raise CodingError('blocco 0x%04X scritto ma la rilettura non coincide' % did)

    def write(self, blocks):
        """Scrive e rilegge ogni blocco; al primo rifiuto o silenzio si ferma. Ritorna i DID scritti."""
        self.log('Scrittura di %d blocchi:' % len(blocks))
        first, first_data = blocks[0]
        now = self.read(first, 'contenuto attuale di 0x%04X' % first)
        self.log('  0x%04X sulla MGU adesso: %s' % (first, 'non leggibile' if now is None else (
            'uguale al backup' if now == first_data else '%d byte, diverso dal backup' % len(now))))
        written = []
        for did, data in blocks:
            try:
                self._write_one(did, data)
            except CodingError as e:
                raise CodingError('%s; %d blocchi scritti prima' % (e, len(written)))
            written.append(did)
        self.log('  %d blocchi scritti e riletti identici' % len(written))
        return written

    def finalize(self):
        """31 01 0F 01: la MGU verifica e chiude la codifica. Gli eventuali byte di stato devono essere zero."""
        self.log('Finalizzazione della codifica:')
        x = self._send(REQ_FINALIZE, 'finalizzazione codifica', WRITE_TIMEOUT_MS)
        if not self._positive(x, REQ_FINALIZE) or bytes(x.data[1:4]) != REQ_FINALIZE[1:4]:
            raise CodingError('finalizzazione della codifica non confermata (%s)' % (
                self._why(x) if not self._positive(x, REQ_FINALIZE) else 'risposta inattesa'))
        status = bytes(x.data[4:])
        if any(status):
            raise CodingError('la MGU non ha accettato la codifica alla finalizzazione (stato %s)' % _hex(status))
        self.log('  finalizzazione confermata')

    def stamp(self, data):
        """2E 37 FE: abbinamento VIN, dopo la finalizzazione."""
        self.log('Abbinamento VIN (0x%04X):' % CPS_DID)
        self._write_one(CPS_DID, data)
        self.log('  abbinamento scritto e riletto')

    def leave(self):
        """Sempre, anche dopo un errore: riavvio."""
        self.log('Riavvio della MGU:')
        try:
            self._reset()
        except (HsfzError, UdsReject, OSError) as e:
            self.log('  riavvio non completato: %s (riavviare la head unit tenendo premuta la manopola)' % e)

    def clear_dtc(self):
        """14 FF FF FF: cancella gli errori della MGU lasciati dal flash e dalla codifica mancante."""
        self.log('Cancellazione errori MGU:')
        x = self._send(REQ_CLEAR_DTC, 'cancella errori', WRITE_TIMEOUT_MS)
        if self._positive(x, REQ_CLEAR_DTC):
            self.log('  errori cancellati')
            return True
        self.log('  cancellazione non confermata (%s): non blocca il ripristino' % self._why(x))
        return False


def restore(client, svk_now, vin, backup, operands_blob, log, read_svk, dry_run=False, serial_now=None, **kw):
    """Tutto il ripristino. Ritorna un dict con l'esito; solleva CodingError per i
    blocchi prima di toccare la MGU e per ogni rifiuto durante la scrittura."""
    before = backup.get('svk') or []
    if (svk_now is not None and not dry_run
            and _svk_records(before, 'BTLD') != _svk_records([str(r) for r in svk_now.records], 'BTLD')):
        # una lettura fatta mentre la MGU si sta ancora avviando può non essere quella definitiva
        log('Bootloader diverso dal backup (%s): rileggo le versioni fra 10 secondi'
            % ', '.join(_svk_records([str(r) for r in svk_now.records], 'BTLD')))
        (kw.get('sleep') or time.sleep)(10)
        try:
            again = read_svk(client)
        except Exception as e:  # la verifica sotto decide comunque
            log('  rilettura non riuscita: %s' % e)
            again = None
        if again is not None:
            svk_now = again
            log('  bootloader riletto: %s' % ', '.join(_svk_records([str(r) for r in svk_now.records], 'BTLD')))
    warnings = check_backup(backup, vin, svk_now, serial_now)
    blocks = plan(backup)
    stamp = short_vin(backup, vin)
    for w in warnings:
        log('ATTENZIONE: %s' % w)
    log('Backup: %s (preso il %s UTC, CAFD %s, %d blocchi)' % (backup['folder'], backup.get('taken'),
                                                               backup.get('cafd'), len(blocks)))
    cafd_now = next((str(r) for r in svk_now.records if str(r).startswith('CAFD')), 'nessuna')
    log('CAFD sulla MGU adesso: %s' % cafd_now)
    if dry_run:
        log('Prova a vuoto: nessun comando inviato. Blocchi che verrebbero scritti:')
        for did, data in blocks:
            log('  0x%04X  %d byte' % (did, len(data)))
        log('  poi finalizzazione 31 01 0F 01 e abbinamento 0x%04X = %s' % (CPS_DID, _hex(stamp)))
        return {'written': 0, 'blocks': len(blocks), 'cafd_after': cafd_now, 'dry_run': True}
    r = Restorer(client, operands_blob, log, **kw)
    written = []
    try:
        r.enter()
        written = r.write(blocks)
        r.finalize()
        r.stamp(stamp)
        # before the reset, with the link still up: does the MGU already report a CAFD again?
        try:
            svk_mid = read_svk(client)
            log('CAFD letta prima del riavvio: %s' % next((str(r2) for r2 in svk_mid.records
                                                            if str(r2).startswith('CAFD')), 'nessuna'))
        except Exception as e:  # noqa: BLE001 - only informative
            log('CAFD non letta prima del riavvio: %s' % e)
    finally:
        r.leave()
    r.sleep(3.5)
    cafd_after = 'non letta'
    deadline = r.clock() + r.reachable_wait_ms / 1000.0
    while True:
        try:
            svk = read_svk(client)
            cafd_after = next((str(r2) for r2 in svk.records if str(r2).startswith('CAFD')), 'nessuna')
            break
        except (HsfzError, UdsReject, Exception) as e:  # noqa: BLE001 - la MGU sta ripartendo
            if r.clock() >= deadline:
                log('SVK non letto dopo il riavvio: %s' % e)
                break
            r.sleep(r.reachable_poll_ms / 1000.0)
    log('CAFD sulla MGU dopo il ripristino: %s' % cafd_after)
    log('Verifica dopo il riavvio:')
    differ = [did for did, data in blocks if r.read(did, 'rileggi 0x%04X' % did) != data]
    verified = not differ
    if verified:
        log('  %d blocchi riletti identici al backup' % len(blocks))
    else:
        log('  blocchi diversi dal backup dopo il riavvio: %s' % ', '.join('0x%04X' % d for d in differ))
    dtc_cleared = r.clear_dtc() if verified else False
    return {'written': len(written), 'blocks': len(blocks), 'cafd_after': cafd_after, 'dry_run': False,
            'cafd_set': CAFD_EMPTY not in cafd_after and cafd_after not in ('nessuna', 'non letta'),
            'verified': verified, 'dtc_cleared': dtc_cleared}
