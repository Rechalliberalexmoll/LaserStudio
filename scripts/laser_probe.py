#!/usr/bin/env python3
"""Engraver 协议探针：通过 COM10/115200 与真机对话。"""
import struct, sys, time
import serial

PORT = "COM10"
BAUD = 115200

def frame(cmd, payload=b""):
    n = 6 + len(payload)
    b = bytearray([0xAB, cmd, (n >> 8) & 0xFF, n & 0xFF]) + bytearray(payload) + bytearray(2)
    s = sum(b[:-2]) & 0xFFFF
    b[-2] = (s >> 8) & 0xFF
    b[-1] = s & 0xFF
    return bytes(b)

def parse_status(f):
    assert len(f) == 28 and f[0] == 0xBA
    return dict(
        reply=f[1], length=(f[2] << 8) | f[3], hw=f[4], sw=(f[5] << 8) | f[6],
        w_mm=(f[7] << 8) | f[8], h_mm=(f[9] << 8) | f[10],
        x=(f[11] << 8) | f[12], y=(f[13] << 8) | f[14],
        progress=f[15], depth=f[16], power=f[17], speed=f[18],
        seq=(f[19] << 8) | f[20], flags1=f[21], flags2=f[22], machine=f[23],
        res=f[24], devtype=f[25], checksum_ok=(sum(f[:26]) & 0xFFFF) == ((f[26] << 8) | f[27]),
    )

class Link:
    def __init__(self, port=PORT, baud=BAUD):
        self.s = serial.Serial(port, baud, timeout=0.05, write_timeout=2)
        self.buf = b""
    def close(self):
        self.s.close()
    def send(self, cmd, payload=b""):
        self.s.write(frame(cmd, payload)); self.s.flush()
    def latest(self, wait=1.5):
        end = time.time() + wait
        last = None
        while time.time() < end:
            self.buf += self.s.read(256)
            while len(self.buf) >= 28:
                i = self.buf.find(b"\xBA")
                if i < 0: self.buf = b""; break
                self.buf = self.buf[i:]
                if len(self.buf) < 28: break
                cand = self.buf[:28]
                if (sum(cand[:26]) & 0xFFFF) == ((cand[26] << 8) | cand[27]):
                    last = parse_status(cand)
                    self.buf = self.buf[28:]
                    if time.time() > end - 0.05: return last
                else:
                    self.buf = self.buf[1:]
        return last

if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) > 1 else "status"
    L = Link()
    try:
        if cmd == "status":
            st = L.latest(2.0)
            print(st)
        elif cmd == "jog":
            dx, dy = int(sys.argv[2]), int(sys.argv[3])
            before = L.latest(1.2)
            print("before:", before["x"], before["y"], "flags1", hex(before["flags1"]))
            L.send(0x0E, bytes([dx & 0xFF, dy & 0xFF]))
            time.sleep(0.6)
            after = L.latest(2.0)
            print("after :", after["x"], after["y"], "flags1", hex(after["flags1"]), "delta", after["x"]-before["x"], after["y"]-before["y"])
        elif cmd == "cmd":
            # cmd <hexcmd> [payload hex]
            c = int(sys.argv[2], 16)
            p = bytes.fromhex(sys.argv[3]) if len(sys.argv) > 3 else b""
            L.send(c, p)
            st = L.latest(1.5)
            print("sent", frame(c, p).hex(), "->", st)
    finally:
        L.close()
