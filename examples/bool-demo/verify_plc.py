#!/usr/bin/env python3
"""Raw-socket verification: read coil 0 + holding regs 0-3 twice, ~5s apart."""
import socket
import struct
import time

HOST, PORT, UNIT = "127.0.0.1", 1502, 1
_tid = [1]


def request(fc_pdu):
    _tid[0] += 1
    frame = struct.pack(">HHHB", _tid[0], 0, len(fc_pdu) + 1, UNIT) + fc_pdu
    with socket.create_connection((HOST, PORT), timeout=5) as s:
        s.sendall(frame)
        header = s.recv(7)
        tid, pid, length, unit = struct.unpack(">HHHB", header)
        body = b""
        while len(body) < length - 1:
            body += s.recv(length - 1 - len(body))
        return body


def read_all(label):
    coils = request(bytes([1]) + struct.pack(">HH", 0, 1))
    pump = bool(coils[2] & 1)
    regs_pdu = request(bytes([3]) + struct.pack(">HH", 0, 4))
    regs = struct.unpack(">4H", regs_pdu[2:10])
    tank = struct.unpack(">f", struct.pack(">HH", regs[0], regs[1]))[0]
    press = struct.unpack(">f", struct.pack(">HH", regs[2], regs[3]))[0]
    print("%s PumpRun(coil0)=%s TankLevel(40001)=%.4f Pressure(40003)=%.4f regs=%s"
          % (label, pump, tank, press, regs))
    return pump, tank, press


if __name__ == "__main__":
    a = read_all("read-1 t=0s ")
    time.sleep(5)
    b = read_all("read-2 t=5s ")
    print("changed: pump=%s tank=%s press=%s" % (a[0] != b[0], abs(a[1] - b[1]) > 0.01, abs(a[2] - b[2]) > 0.001))
