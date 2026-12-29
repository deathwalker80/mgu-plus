"""A simulated MGU behind an ENET gateway, for the trace comparison of the C# core against the Python MGU Plus.

It listens on 127.0.0.1 (HSFZ over TCP, as the real gateway on 6801), records every frame the tester sends and
answers by fixed rules, so the Python and the C# runs meet exactly the same unit. A scenario changes the answers
to exercise the rules of the flash engine, the enrollment and the coding restore (pending responses, the
compatibility answers, the gateway saying the MGU is unreachable, a session not ready after a reset, silences,
refusals). The behaviour depends only on what was received before, so two clients that send the same frames get
the same answers; any difference shows up in the recorded frames.
"""
import hashlib
import socket
import struct
import threading
import time

TESTER = 0xF4
MGU = 0x63
GATEWAY = 0xDF
DME = 0x12

CHALLENGE = 'A1B2C3D4E5F60718293A4B5C6D7E8F90' * 2
SERIAL = b'1234567890'
VIN = b'WMWXR510X0TZ12345'


def frame(ftype, src, dst, payload):
    body = bytes((src, dst)) + payload
    return struct.pack('>IH', len(body), ftype) + body


def svk_payload(records):
    out = bytes.fromhex('62 F1 01')
    for t, version, a, b, c in records:
        out += bytes((t,)) + version.to_bytes(4, 'big') + bytes((a, b, c))
    return out


SVK_ID7 = [(1, 0x5F31, 1, 0, 0), (6, 0x3F36, 30, 16, 2), (8, 0x1234, 30, 16, 2), (5, 0x4D2, 1, 2, 3)]


class FakeMgu:
    def __init__(self, scenario='clean', port=0):
        self.scenario = scenario
        self.received = []          # (type, src, dst, payload hex)
        self.seen = {}              # payload -> times received
        self.count = 0
        self.resets = 0
        self.after_reset = 0
        self.lock = threading.Lock()
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind(('127.0.0.1', port))
        self.sock.listen(4)
        self.port = self.sock.getsockname()[1]
        self.stop = False
        self.coding = {}
        self.coding_mode = False
        self.cafd_written = False
        threading.Thread(target=self._accept, daemon=True).start()

    def close(self):
        self.stop = True
        try:
            self.sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        try:
            self.sock.close()
        except OSError:
            pass

    def _accept(self):
        while not self.stop:
            try:
                conn, _ = self.sock.accept()
            except OSError:
                return
            threading.Thread(target=self._serve, args=(conn,), daemon=True).start()

    def _serve(self, conn):
        buf = b''
        try:
            while not self.stop:
                chunk = conn.recv(65536)
                if not chunk:
                    return
                buf += chunk
                while len(buf) >= 6:
                    length, ftype = struct.unpack('>IH', buf[:6])
                    if len(buf) < 6 + length:
                        break
                    body = buf[6:6 + length]
                    buf = buf[6 + length:]
                    src, dst, payload = body[0], body[1], body[2:]
                    with self.lock:
                        self.received.append((ftype, src, dst, payload.hex()))
                        actions = self._answer(ftype, src, dst, payload)
                    for delay, data in actions:
                        if delay:
                            time.sleep(delay)
                        conn.sendall(data)
        except OSError:
            return
        finally:
            conn.close()

    # ------------------------------------------------------------------ answers

    def _seed(self):
        return hashlib.sha256(b'seed%d' % self.count).digest()[:8]

    def _positive(self, dst, p):
        sid = p[0]
        src = MGU if dst == GATEWAY else dst
        if sid == 0x27:
            if p[1] & 1:
                return src, bytes((0x67, p[1])) + self._seed()
            return src, bytes((0x67, p[1]))
        if sid == 0x10:
            return src, bytes((0x50, p[1], 0x00, 0x32, 0x01, 0xF4))
        if sid == 0x11:
            return src, bytes((0x51, p[1]))
        if sid == 0x31:
            if p[1:4] == bytes.fromhex('01 A6 71'):
                return src, bytes.fromhex('71 01 A6 71 00') + CHALLENGE.encode()
            if p[1:4] == bytes.fromhex('01 A0 FD'):
                return src, bytes.fromhex('71 01 A0 FD') + bytes((0x01 if self.scenario == 'refuse-activation' else 0x00,))
            return src, bytes((0x71,)) + p[1:4] + b'\x00'
        if sid == 0x22:
            did = (p[1] << 8) | p[2]
            if did == 0xF101:
                if self.scenario == 'no-coding' and not self.cafd_written:
                    return src, svk_payload(SVK_ID7[:3] + [(5, 0xFFFFFFFF, 255, 255, 255)])
                return src, svk_payload(SVK_ID7 if not self.cafd_written else SVK_ID7[:3] + [(5, 0x4D2, 1, 2, 3)])
            if did == 0xF190:
                return src, bytes((0x62, p[1], p[2])) + VIN
            if did == 0xF18C:
                return src, bytes((0x62, p[1], p[2])) + SERIAL
            if did == 0x172A:
                return src, bytes.fromhex('62 17 2A 00') + bytes((169, 254, 199, 99, 255, 255, 0, 0, 0, 0, 0, 0))
            if 0x3000 <= did <= 0x3007 or did == 0x37FE:
                data = self.coding.get(did, bytes(((did >> 4) & 0xFF, did & 0xFF, 0x5A)))
                return src, bytes((0x62, p[1], p[2])) + data
            if 0xF100 <= did <= 0xF105:
                return src, bytes((0x62, p[1], p[2])) + b'ID%04X' % did
            return src, bytes((0x7F, 0x22, 0x31))
        if sid == 0x2E:
            did = (p[1] << 8) | p[2]
            self.coding[did] = p[3:]
            if did == 0x37FE:
                self.cafd_written = True
            return src, bytes((0x6E, p[1], p[2]))
        if sid == 0x34:
            return src, bytes.fromhex('74 20 0F FA')
        if sid == 0x36:
            return src, bytes((0x76, p[1]))
        if sid == 0x37:
            return src, bytes((0x77,))
        if sid == 0x3E:
            return src, bytes((0x7E, 0x00))
        if sid == 0x19:
            if self.scenario == 'audio-faults':
                return src, bytes.fromhex('59 02 FF B7 F8 7B 2F B7 F5 00 08')
            return src, bytes.fromhex('59 02 FF B7 F8 E5 2F 12 34 56 08')
        if sid == 0x01 and dst == DME:
            return src, bytes.fromhex('41 42 31 3A')
        return src, bytes(((sid + 0x40) & 0xFF,)) + p[1:2]

    def _answer(self, ftype, src_in, dst, p):
        if ftype != 1 or not p:
            return []
        self.count += 1
        key = (dst, p)
        n = self.seen.get(key, 0) + 1
        self.seen[key] = n
        sid = p[0]
        echo = frame(2, TESTER, dst, p)
        out = [(0, echo)]
        s = self.scenario
        if p == b'\x3e\x80':
            return out
        if sid == 0x11 and p[1:2] == b'\x01':
            self.resets += 1
            self.after_reset = 0
            if s == 'mixed' and self._last_reset(p):
                return out  # the final reset: no answer, the engine waits its pause
            src, body = self._positive(dst, p)
            return out + [(0.01, frame(1, src, TESTER, body))]
        self.after_reset += 1
        if s == 'mixed':
            # the gateway: MGU not reachable for the first two frames after the first reset
            if self.resets == 1 and self.after_reset <= 2:
                return out + [(0, frame(0x43, GATEWAY, TESTER, b''))]
            # session not ready yet after the second reset
            if self.resets == 2 and sid == 0x10 and self.seen[key] <= 2:
                return out + [(0, frame(1, dst, TESTER, bytes((0x7F, 0x10, 0x7E))))]
            if p == bytes.fromhex('31 03 A0 FD') and n == 1:
                return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 31 31')))]
            if p == bytes.fromhex('22 F1 86') and n == 1:
                return out  # readiness probe silent
            if sid == 0x36 and self._nth_transfer() in (3, 4):
                return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 36 24')))]
        if s == 'pending' and self.count % 5 == 0:
            src, body = self._positive(dst, p)
            pend = frame(1, src, TESTER, bytes((0x7F, sid, 0x78)))
            return out + [(0.005, pend), (0.005, pend), (0.01, frame(1, src, TESTER, body))]
        if s == 'stop3624' and sid == 0x36:
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 36 24')))]
        if s == 'seed-timeout' and sid == 0x27 and p[1] & 1:
            return out
        if s == 'bad-key' and sid == 0x27 and not p[1] & 1:
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 27 35')))]
        if s == 'busy-readback' and p == bytes.fromhex('22 17 2A') and n <= 3:
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 22 21')))]
        if s == 'prog-refused' and p == bytes.fromhex('10 02'):
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 10 22')))]
        if s == 'coding-session-refused' and p == bytes.fromhex('10 41'):
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 10 22')))]
        if s == 'finalize-refused' and p == bytes.fromhex('31 01 0F 01'):
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 31 22')))]
        if s == 'finalize-status' and p == bytes.fromhex('31 01 0F 01'):
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('71 01 0F 01 03')))]
        if s == 'write-refused' and sid == 0x2E and ((p[1] << 8) | p[2]) == 0x3002:
            return out + [(0, frame(1, dst, TESTER, bytes.fromhex('7F 2E 33')))]
        if s == 'write-silent' and sid == 0x2E and ((p[1] << 8) | p[2]) == 0x3001 and n == 1:
            self.coding[0x3001] = p[3:]
            return out
        src, body = self._positive(dst, p)
        block = (p[1] << 8) | p[2] if sid == 0x22 and len(p) == 3 else None
        if s == 'slow-block' and block == 0x3002:
            return out + [(0.2, frame(1, src, TESTER, body))]  # later than the quiet time after the echo
        if s == 'slow' and sid in (0x01, 0x19, 0x22, 0x31):
            return out + [(0.5, frame(1, src, TESTER, body))]  # later than every quiet time after the echo
        if s == 'slow-pending' and sid in (0x01, 0x19, 0x22, 0x31):
            return out + [(0, frame(1, src, TESTER, bytes((0x7F, sid, 0x78)))), (0.5, frame(1, src, TESTER, body))]
        if s == 'no-answer' and block == 0x3002:
            return out  # neither the block nor a refusal
        if s == 'stale' and sid in (0x22, 0x2E, 0x10):
            # an answer to an earlier request comes before the right one
            old = bytes((body[0], body[1] ^ 0x01)) + (body[2:3] if sid != 0x10 else b'') + b'\xEE'
            return out + [(0, frame(1, src, TESTER, old)), (0, frame(1, src, TESTER, body))]
        if s == 'alive':
            # the gateway asks whether the tester is still there, with and without the two addresses
            ask = struct.pack('>IH', 0, 0x12) if self.count % 2 else frame(0x12, 0, TESTER, b'')
            return out + [(0, ask), (0, frame(1, src, TESTER, body))]
        return out + [(0, frame(1, src, TESTER, body))]

    def _nth_transfer(self):
        return sum(v for (d, pl), v in self.seen.items() if pl[:1] == b'\x36')

    def _last_reset(self, p):
        # the contracts end with 31 01 10 0F to the gateway and then 11 01: that last one gets no answer
        return self.seen.get((GATEWAY, bytes.fromhex('31 01 10 0F')), 0) > 0
