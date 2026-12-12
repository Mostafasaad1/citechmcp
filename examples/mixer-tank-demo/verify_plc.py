#!/usr/bin/env python3
"""Standalone live verifier for the MixerTankLive PLC simulator.

Connects over Modbus TCP to 127.0.0.1:1506 (Unit ID 1), reads all
2 coils + 3 IEEE-754 floats (ABCD across register pairs) twice,
2 seconds apart, proving live changing Boolean + Real values, then
performs one FC05 coil write + read-back + restore on coil 0
(Bool_AgitatorRun). Logs exact raw response bytes and decoded values.

Exit code 0 = every check passed, 1 = failure. Standard library only.
"""

import socket
import struct
import sys
import time

HOST = "127.0.0.1"
PORT = 1506
UNIT = 1

FC_READ_COILS = 0x01
FC_READ_HOLDING = 0x03
FC_WRITE_SINGLE_COIL = 0x05

COIL_AGITATOR = 0  # Citect MODNET 00001
REG_TEMP = 10      # Citect MODNET 40011..40012 Real_BatchTempC
REG_VISCOSITY = 12  # Citect MODNET 40013..40014 Real_ViscosityCp
REG_TORQUE = 14    # Citect MODNET 40015..40016 Real_TorqueNm


def read_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("connection closed by PLC simulator")
        buf.extend(chunk)
    return bytes(buf)


class ModbusClient:
    def __init__(self, host=HOST, port=PORT, unit=UNIT):
        self.sock = socket.create_connection((host, port), timeout=10)
        self.unit = unit
        self.txid = 0

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass

    def request(self, pdu, label):
        self.txid += 1
        frame = struct.pack(">HHHB", self.txid, 0, len(pdu) + 1, self.unit) + pdu
        print(f"  TX {label}: {frame.hex(' ')}")
        self.sock.sendall(frame)
        header = read_exact(self.sock, 7)
        txid, proto, length, unit = struct.unpack(">HHHB", header)
        body = read_exact(self.sock, length - 1)
        frame_rx = header + body
        print(f"  RX {label}: {frame_rx.hex(' ')}")
        if txid != self.txid or proto != 0:
            raise ConnectionError(f"bad MBAP header: txid={txid} proto={proto}")
        if body and body[0] & 0x80:
            raise ConnectionError(
                f"Modbus exception for {label}: function=0x{body[0]:02x} code={body[1] if len(body)>1 else '?'}")
        return body

    def read_coils(self, addr, qty):
        body = self.request(bytes([FC_READ_COILS]) + struct.pack(">HH", addr, qty),
                            f"READ_COILS addr={addr} qty={qty}")
        nbytes = body[1]
        bits = [bool(body[2 + (i // 8)] >> (i % 8) & 1) for i in range(qty)]
        return bits

    def read_holding(self, addr, qty):
        body = self.request(bytes([FC_READ_HOLDING]) + struct.pack(">HH", addr, qty),
                            f"READ_HOLDING addr={addr} qty={qty}")
        regs = [struct.unpack(">H", body[2 + 2 * i:4 + 2 * i])[0] for i in range(qty)]
        return regs

    def write_single_coil(self, addr, on):
        pdu = bytes([FC_WRITE_SINGLE_COIL]) + struct.pack(">HH", addr, 0xFF00 if on else 0x0000)
        body = self.request(pdu, f"WRITE_SINGLE_COIL addr={addr} on={on}")
        echo_addr, echo_val = struct.unpack(">HH", body[1:5])
        return echo_addr == addr and echo_val == (0xFF00 if on else 0x0000)


def decode_float(regs, index):
    packed = struct.pack(">HH", regs[index], regs[index + 1])
    return struct.unpack(">f", packed)[0]


def take_sample(client, label):
    print(f"[{label}] t={time.strftime('%H:%M:%S')}")
    coils = client.read_coils(0, 2)
    regs = client.read_holding(REG_TEMP, 6)
    temp = decode_float(regs, 0)
    visc = decode_float(regs, 2)
    torque = decode_float(regs, 4)
    print(f"  Bool_AgitatorRun (coil 0 / 00001)   = {coils[0]}")
    print(f"  Bool_HeaterOn    (coil 1 / 00002)   = {coils[1]}")
    print(f"  Real_BatchTempC  (40011)            = {temp:.3f} degC  (regs {regs[0]:04X} {regs[1]:04X})")
    print(f"  Real_ViscosityCp (40013)            = {visc:.3f} cP    (regs {regs[2]:04X} {regs[3]:04X})")
    print(f"  Real_TorqueNm    (40015)            = {torque:.3f} Nm   (regs {regs[4]:04X} {regs[5]:04X})")
    return {"coils": coils, "temp": temp, "visc": visc, "torque": torque}


def main():
    failures = []
    client = ModbusClient()
    try:
        s1 = take_sample(client, "sample 1")
        print("  ... waiting 2 seconds ...")
        time.sleep(2.0)
        s2 = take_sample(client, "sample 2")

        changed = (s1["coils"] != s2["coils"] or abs(s1["temp"] - s2["temp"]) > 1e-6
                    or abs(s1["visc"] - s2["visc"]) > 1e-6
                    or abs(s1["torque"] - s2["torque"]) > 1e-6)
        print(f"  LIVE CHANGE between samples: "
              f"temp {s1['temp']:.3f}->{s2['temp']:.3f} degC, "
              f"visc {s1['visc']:.3f}->{s2['visc']:.3f} cP, "
              f"torque {s1['torque']:.3f}->{s2['torque']:.3f} Nm, "
              f"coils {s1['coils']}->{s2['coils']}  changed={changed}")
        if not changed:
            failures.append("no live change between the two samples")

        print("[FC05 write / read-back / restore on coil 0 Bool_AgitatorRun]")
        orig = s2["coils"][0]
        target = not orig
        echoed = client.write_single_coil(COIL_AGITATOR, target)
        back = client.read_coils(COIL_AGITATOR, 1)[0]
        print(f"  original={orig} wrote={target} echo_ok={echoed} readback={back}")
        if not echoed or back != target:
            failures.append("FC05 write/read-back mismatch")
        client.write_single_coil(COIL_AGITATOR, orig)
        restored = client.read_coils(COIL_AGITATOR, 1)[0]
        print(f"  restored write={orig} readback={restored}")
        if restored != orig:
            failures.append("FC05 restore mismatch (note: automatic cycle may intervene)")

        # Sanity ranges
        for key, lo, hi in (("temp", 0.0, 120.0), ("visc", 15.0, 140.0), ("torque", 0.0, 60.0)):
            for tag, s in (("sample1", s1), ("sample2", s2)):
                if not (lo <= s[key] <= hi):
                    failures.append(f"{key} out of range in {tag}: {s[key]}")
    finally:
        client.close()

    if failures:
        print("VERIFY FAIL: " + "; ".join(failures))
        return 1
    print("VERIFY PASS: live Boolean + Real values changing, FC05 write/read-back/restore OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
