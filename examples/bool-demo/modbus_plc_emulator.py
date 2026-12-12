#!/usr/bin/env python3
"""Sample Modbus TCP PLC emulator for the CitechMCP bool-demo.

Stdlib sockets only. TCP server on 127.0.0.1:1502, unit/slave id 1.

Data map (Modbus protocol addresses, 0-based on the wire):
  Coil 0          (00001, 1-indexed)  BOOLEAN "PumpRun"   - cycles True ~3s / False ~2s
  Holding 0..1    (40001..40002)     REAL    "TankLevel" - float32 ABCD, varies every 1s
  Holding 2..3    (40003..40004)     REAL    "Pressure"  - float32 ABCD, varies every 1s

Function codes: 1 Read Coils, 3 Read Holding Registers, 5 Write Single Coil,
16 Write Multiple Registers. Every served request is logged to stdout.

Run:  python modbus_plc_emulator.py
"""
import math
import socket
import struct
import sys
import threading
import time

HOST = "127.0.0.1"
PORT = 1502
UNIT_ID = 1

_lock = threading.Lock()
_coils = [False]          # protocol coil addr 0 = PumpRun
_regs = [0, 0, 0, 0]      # protocol holding addrs 0..3


def _float_to_regs(value):
    hi, lo = struct.unpack(">HH", struct.pack(">f", float(value)))
    return [hi, lo]


def _pump_thread():
    while True:
        with _lock:
            _coils[0] = True
        time.sleep(3.0)
        with _lock:
            _coils[0] = False
        time.sleep(2.0)


def _process_thread():
    start = time.time()
    while True:
        t = time.time() - start
        tank = 50.0 + 30.0 * math.sin(t / 10.0)
        pressure = 2.5 + 0.8 * math.sin(t / 7.0 + 1.0)
        with _lock:
            _regs[0:2] = _float_to_regs(tank)
            _regs[2:4] = _float_to_regs(pressure)
        time.sleep(1.0)


def _exception(tid, unit, fc, code):
    pdu = bytes([fc | 0x80, code])
    return struct.pack(">HHHB", tid, 0, len(pdu) + 1, unit) + pdu


def handle_pdu(tid, unit, pdu):
    fc = pdu[0]
    if fc == 1:  # Read Coils
        if len(pdu) < 5:
            return _exception(tid, unit, fc, 3)
        addr, qty = struct.unpack(">HH", pdu[1:5])
        if qty == 0 or qty > 2000:
            return _exception(tid, unit, fc, 3)
        with _lock:
            if addr + qty > len(_coils):
                return _exception(tid, unit, fc, 2)
            vals = list(_coils[addr:addr + qty])
        nbytes = (qty + 7) // 8
        data = bytearray(nbytes)
        for i, v in enumerate(vals):
            if v:
                data[i // 8] |= (1 << (i % 8))
        body = bytes([fc, nbytes]) + bytes(data)
        print(f"[plc] FC1 ReadCoils addr={addr} qty={qty} -> {vals}", flush=True)
        return struct.pack(">HHHB", tid, 0, len(body) + 1, unit) + body
    if fc == 3:  # Read Holding Registers
        if len(pdu) < 5:
            return _exception(tid, unit, fc, 3)
        addr, qty = struct.unpack(">HH", pdu[1:5])
        if qty == 0 or qty > 125:
            return _exception(tid, unit, fc, 3)
        with _lock:
            if addr + qty > len(_regs):
                return _exception(tid, unit, fc, 2)
            vals = list(_regs[addr:addr + qty])
        body = bytes([fc, qty * 2]) + b"".join(struct.pack(">H", v) for v in vals)
        print(f"[plc] FC3 ReadHolding addr={addr} qty={qty} -> regs={vals} "
              f"TankLevel={struct.unpack('>f', struct.pack('>HH', _regs[0], _regs[1]))[0]:.3f} "
              f"Pressure={struct.unpack('>f', struct.pack('>HH', _regs[2], _regs[3]))[0]:.3f}", flush=True)
        return struct.pack(">HHHB", tid, 0, len(body) + 1, unit) + body
    if fc == 5:  # Write Single Coil
        if len(pdu) < 5:
            return _exception(tid, unit, fc, 3)
        addr, value = struct.unpack(">HH", pdu[1:5])
        with _lock:
            if addr >= len(_coils):
                return _exception(tid, unit, fc, 2)
            _coils[addr] = (value == 0xFF00)
            state = _coils[addr]
        print(f"[plc] FC5 WriteSingleCoil addr={addr} value={value:#06x} -> {state}", flush=True)
        body = pdu[:5]
        return struct.pack(">HHHB", tid, 0, len(body) + 1, unit) + body
    if fc == 16:  # Write Multiple Registers
        if len(pdu) < 6:
            return _exception(tid, unit, fc, 3)
        addr, qty, byte_count = struct.unpack(">HHB", pdu[1:6])
        if qty == 0 or byte_count != qty * 2 or len(pdu) < 6 + byte_count:
            return _exception(tid, unit, fc, 3)
        vals = list(struct.unpack(f">{qty}H", pdu[6:6 + byte_count]))
        with _lock:
            if addr + qty > len(_regs):
                return _exception(tid, unit, fc, 2)
            _regs[addr:addr + qty] = vals
        print(f"[plc] FC16 WriteMultipleRegs addr={addr} qty={qty} -> {vals}", flush=True)
        body = bytes([fc]) + struct.pack(">HH", addr, qty)
        return struct.pack(">HHHB", tid, 0, len(body) + 1, unit) + body
    print(f"[plc] FC{fc} unsupported", flush=True)
    return _exception(tid, unit, fc, 1)


def client_thread(conn, addr):
    print(f"[plc] client connected {addr}", flush=True)
    try:
        while True:
            header = b""
            while len(header) < 7:
                chunk = conn.recv(7 - len(header))
                if not chunk:
                    return
                header += chunk
            tid, pid, length, unit = struct.unpack(">HHHB", header)
            rest = b""
            need = length - 1
            while len(rest) < need:
                chunk = conn.recv(need - len(rest))
                if not chunk:
                    return
                rest += chunk
            if unit != UNIT_ID:
                print(f"[plc] ignoring unit {unit} (expecting {UNIT_ID}) tid={tid}", flush=True)
                continue
            reply = handle_pdu(tid, unit, rest)
            conn.sendall(reply)
    except (ConnectionResetError, BrokenPipeError, OSError) as exc:
        print(f"[plc] client {addr} gone: {exc}", flush=True)
    finally:
        conn.close()


def main():
    threading.Thread(target=_pump_thread, daemon=True).start()
    threading.Thread(target=_process_thread, daemon=True).start()
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((HOST, PORT))
    srv.listen(16)
    print(f"[plc] Modbus TCP emulator listening on {HOST}:{PORT} unit={UNIT_ID} pid={__import__('os').getpid()}", flush=True)
    print("[plc] Coil0 PumpRun cycles 3s on / 2s off; HR0-1 TankLevel, HR2-3 Pressure (REAL ABCD) update 1s", flush=True)
    try:
        while True:
            conn, addr = srv.accept()
            threading.Thread(target=client_thread, args=(conn, addr), daemon=True).start()
    except KeyboardInterrupt:
        print("[plc] shutting down", flush=True)


if __name__ == "__main__":
    sys.exit(main())
