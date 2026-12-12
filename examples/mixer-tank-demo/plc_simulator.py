#!/usr/bin/env python3
"""MixerTankLive PLC simulator: Modbus TCP server simulating a batch
chemical mixer / reactor tank PLC, implemented from scratch using only
the Python standard library.

Binds 127.0.0.1:1506, Unit ID 1. Implements Modbus TCP (MBAP header +
PDU) with function codes 01 (Read Coils), 03 (Read Holding Registers),
05 (Write Single Coil) and 16 (Write Multiple Registers), returning
proper Modbus exception responses for unsupported functions and
out-of-range addresses.

Process model (250 ms tick, thread-safe):
  Coil 0     Bool_AgitatorRun - cycles 6 s ON / 4 s OFF automatically.
  Coil 1     Bool_HeaterOn    - thermostat: ON below 60 C, OFF above 78 C.
  Regs 10-11 Real_BatchTempC  - warms toward 85 C (heater ON) / cools
                               toward 22 C (heater OFF).
  Regs 12-13 Real_ViscosityCp - 120 - 0.85*(T-20) clamped to [15, 140].
  Regs 14-15 Real_TorqueNm    - 0.35*viscosity while agitator ON,
                               decaying smoothly to 0 when OFF.
Registers are 32-bit IEEE-754 floats, big-endian ABCD across two
consecutive 16-bit holding registers.

FC05 writes act as operator overrides: the written value is held for
OVERRIDE_SECONDS, then the automatic cycle / thermostat resumes.

Usage:
  python plc_simulator.py              serve on 127.0.0.1:1506
  python plc_simulator.py --self-test  serve briefly, run live Modbus
                                       checks against itself, exit.
"""

import math
import socket
import struct
import sys
import threading
import time

HOST = "127.0.0.1"
PORT = 1506
UNIT_ID = 1
TICK_SECONDS = 0.25
OVERRIDE_SECONDS = 8.0

# Coil addresses
COIL_AGITATOR = 0   # Citect MODNET 00001  Bool_AgitatorRun
COIL_HEATER = 1     # Citect MODNET 00002  Bool_HeaterOn
COIL_COUNT = 2

# Holding register addresses (each REAL occupies two consecutive regs)
REG_TEMP = 10       # Citect MODNET 40011  Real_BatchTempC
REG_VISCOSITY = 12  # Citect MODNET 40013  Real_ViscosityCp
REG_TORQUE = 14     # Citect MODNET 40015  Real_TorqueNm
REG_COUNT = 6       # regs 10..15

FC_READ_COILS = 0x01
FC_READ_HOLDING = 0x03
FC_WRITE_SINGLE_COIL = 0x05
FC_WRITE_MULTIPLE_REGS = 0x10

EX_ILLEGAL_FUNCTION = 0x01
EX_ILLEGAL_DATA_ADDRESS = 0x02
EX_ILLEGAL_DATA_VALUE = 0x03


class MixerProcess:
    """Thread-safe simulated mixer process state."""

    def __init__(self):
        self._lock = threading.Lock()
        self._temp_c = 42.0
        self._heater_on = False
        self._viscosity_cp = 120.0 - 0.85 * (self._temp_c - 20.0)
        self._torque_nm = 0.0
        self._agitator_on = True
        self._t0 = time.monotonic()
        self._coil_override = {}  # addr -> (value, expiry_monotonic)
        self._raw_regs = {}       # FC16-written shadow regs 10..15

    # -- process tick -------------------------------------------------
    def tick(self):
        with self._lock:
            now = time.monotonic()
            elapsed = now - self._t0

            agitator = self._coil_value_locked(COIL_AGITATOR, now)
            if agitator is None:
                agitator_auto = (elapsed % 10.0) < 6.0
                agitator = agitator_auto
            self._agitator_on = bool(agitator)

            heater = self._coil_value_locked(COIL_HEATER, now)
            if heater is None:
                if self._temp_c < 60.0:
                    heater = True
                elif self._temp_c > 78.0:
                    heater = False
                else:
                    heater = self._heater_on
            self._heater_on = bool(heater)

            if self._heater_on:
                self._temp_c += (85.0 - self._temp_c) * 0.02
            else:
                self._temp_c += (22.0 - self._temp_c) * 0.008

            visc = 120.0 - 0.85 * (self._temp_c - 20.0)
            self._viscosity_cp = max(15.0, min(140.0, visc))

            target_torque = 0.35 * self._viscosity_cp if self._agitator_on else 0.0
            self._torque_nm += (target_torque - self._torque_nm) * 0.08

            # Refresh the holding-register image from the live process.
            self._raw_regs = self._float_regs_locked()

    def _coil_value_locked(self, addr, now):
        entry = self._coil_override.get(addr)
        if entry is None:
            return None
        value, expiry = entry
        if now >= expiry:
            del self._coil_override[addr]
            return None
        return value

    def _float_regs_locked(self):
        regs = {}
        for base, value in ((REG_TEMP, self._temp_c),
                            (REG_VISCOSITY, self._viscosity_cp),
                            (REG_TORQUE, self._torque_nm)):
            packed = struct.pack(">f", float(value))  # ABCD byte order
            hi, lo = struct.unpack(">HH", packed)
            regs[base] = hi
            regs[base + 1] = lo
        return regs

    # -- Modbus-visible state -----------------------------------------
    def snapshot(self):
        with self._lock:
            return {
                "agitator": self._agitator_on,
                "heater": self._heater_on,
                "temp_c": self._temp_c,
                "viscosity_cp": self._viscosity_cp,
                "torque_nm": self._torque_nm,
                "regs": dict(self._raw_regs),
            }

    def read_coils(self, addr, qty):
        with self._lock:
            values = []
            for a in range(addr, addr + qty):
                if a == COIL_AGITATOR:
                    values.append(self._agitator_on)
                elif a == COIL_HEATER:
                    values.append(self._heater_on)
                else:
                    values.append(False)
            return values

    def read_registers(self, addr, qty):
        with self._lock:
            return [self._raw_regs.get(a, 0) for a in range(addr, addr + qty)]

    def write_coil(self, addr, on):
        with self._lock:
            if addr == COIL_AGITATOR:
                self._agitator_on = bool(on)
            elif addr == COIL_HEATER:
                self._heater_on = bool(on)
            self._coil_override[addr] = (bool(on), time.monotonic() + OVERRIDE_SECONDS)

    def write_registers(self, addr, values):
        # Stored in the register image; the 250 ms process tick refreshes
        # regs 10..15 from the live process model, so FC16 writes are
        # visible until the next tick (a process-owned register file).
        with self._lock:
            for i, v in enumerate(values):
                self._raw_regs[addr + i] = v & 0xFFFF


def _exception_pdu(fc, code):
    return bytes([fc | 0x80, code])


def handle_pdu(process, pdu):
    """Process one Modbus PDU, return response PDU bytes."""
    if len(pdu) < 1:
        return _exception_pdu(0, EX_ILLEGAL_DATA_VALUE)
    fc = pdu[0]

    if fc == FC_READ_COILS:
        if len(pdu) < 5:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        addr, qty = struct.unpack(">HH", pdu[1:5])
        if qty == 0 or qty > 2000:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        if addr + qty - 1 >= COIL_COUNT:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_ADDRESS)
        values = process.read_coils(addr, qty)
        nbytes = (qty + 7) // 8
        data = bytearray(nbytes)
        for i, v in enumerate(values):
            if v:
                data[i // 8] |= (1 << (i % 8))
        return bytes([fc, nbytes]) + bytes(data)

    if fc == FC_READ_HOLDING:
        if len(pdu) < 5:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        addr, qty = struct.unpack(">HH", pdu[1:5])
        if qty == 0 or qty > 125:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        if addr < REG_TEMP or addr + qty - 1 > REG_TEMP + REG_COUNT - 1:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_ADDRESS)
        regs = process.read_registers(addr, qty)
        body = b"".join(struct.pack(">H", r) for r in regs)
        return bytes([fc, len(body)]) + body

    if fc == FC_WRITE_SINGLE_COIL:
        if len(pdu) < 5:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        addr, value = struct.unpack(">HH", pdu[1:5])
        if addr >= COIL_COUNT:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_ADDRESS)
        if value == 0xFF00:
            on = True
        elif value == 0x0000:
            on = False
        else:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        process.write_coil(addr, on)
        return bytes(pdu[:5])  # echo addr + value

    if fc == FC_WRITE_MULTIPLE_REGS:
        if len(pdu) < 6:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        addr, qty = struct.unpack(">HH", pdu[1:5])
        byte_count = pdu[5]
        if qty == 0 or qty > 123 or byte_count != qty * 2 or len(pdu) < 6 + byte_count:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_VALUE)
        if addr < REG_TEMP or addr + qty - 1 > REG_TEMP + REG_COUNT - 1:
            return _exception_pdu(fc, EX_ILLEGAL_DATA_ADDRESS)
        values = [struct.unpack(">H", pdu[6 + 2 * i:8 + 2 * i])[0] for i in range(qty)]
        process.write_registers(addr, values)
        return bytes([fc]) + struct.pack(">HH", addr, qty)

    return _exception_pdu(fc, EX_ILLEGAL_FUNCTION)


def _read_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            return None
        buf.extend(chunk)
    return bytes(buf)


def serve_client(process, conn):
    log = _log
    try:
        while True:
            header = _read_exact(conn, 7)
            if header is None:
                return
            txid, proto, length, unit = struct.unpack(">HHHB", header)
            if proto != 0 or length < 2:
                return
            pdu_len = length - 1
            pdu = _read_exact(conn, pdu_len)
            if pdu is None:
                return
            if unit != UNIT_ID:
                log(f"ignoring frame for unit {unit} (this PLC is unit {UNIT_ID})")
                continue
            resp_pdu = handle_pdu(process, pdu)
            resp = struct.pack(">HHHB", txid, 0, len(resp_pdu) + 1, unit) + resp_pdu
            conn.sendall(resp)
    except (ConnectionResetError, BrokenPipeError, OSError):
        pass
    finally:
        try:
            conn.close()
        except OSError:
            pass


def _log(msg):
    print(f"[plc_simulator] {msg}", flush=True)


def run_process_loop(process, stop_event):
    while not stop_event.is_set():
        process.tick()
        stop_event.wait(TICK_SECONDS)


def serve(host=HOST, port=PORT, ready_event=None, stop_event=None):
    process = MixerProcess()
    if stop_event is None:
        stop_event = threading.Event()
    ticker = threading.Thread(target=run_process_loop, args=(process, stop_event), daemon=True)
    ticker.start()

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((host, port))
    srv.listen(16)
    srv.settimeout(0.5)
    _log(f"MixerTankLive PLC listening on {host}:{port} (unit {UNIT_ID})")
    if ready_event is not None:
        ready_event.set()
    try:
        while not stop_event.is_set():
            try:
                conn, addr = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            _log(f"client connected from {addr}")
            t = threading.Thread(target=serve_client, args=(process, conn), daemon=True)
            t.start()
    finally:
        srv.close()
        _log("server socket closed")
    return process


# ----------------------------------------------------------------------
# --self-test: minimal Modbus client checks against our own server.
# The standalone external verifier is verify_plc.py.
# ----------------------------------------------------------------------
def _mbap_request(txid, pdu):
    return struct.pack(">HHHB", txid, 0, len(pdu) + 1, UNIT_ID) + pdu


def _send_recv(sock, txid, pdu):
    sock.sendall(_mbap_request(txid, pdu))
    header = _read_exact(sock, 7)
    if header is None:
        raise ConnectionError("server closed connection")
    r_txid, r_proto, r_len, r_unit = struct.unpack(">HHHB", header)
    body = _read_exact(sock, r_len - 1)
    return body


def _decode_float(regs, index):
    packed = struct.pack(">HH", regs[index], regs[index + 1])
    return struct.unpack(">f", packed)[0]


def self_test():
    ready = threading.Event()
    stop = threading.Event()
    thread = threading.Thread(target=serve, kwargs={"ready_event": ready, "stop_event": stop}, daemon=True)
    thread.start()
    if not ready.wait(10):
        print("SELF-TEST FAIL: server did not start")
        return 1
    ok = True
    try:
        with socket.create_connection((HOST, PORT), timeout=10) as sock:
            for sample in (1, 2):
                coils = _send_recv(sock, sample * 10 + 1,
                                   bytes([FC_READ_COILS]) + struct.pack(">HH", 0, 2))
                regs = _send_recv(sock, sample * 10 + 2,
                                  bytes([FC_READ_HOLDING]) + struct.pack(">HH", REG_TEMP, 6))
                bits = coils[2]
                vals = [struct.unpack(">H", regs[2 + 2 * i:4 + 2 * i])[0] for i in range(6)] if len(regs) >= 14 else []
                temp = _decode_float(vals, 0) if len(vals) >= 2 else float("nan")
                visc = _decode_float(vals, 2) if len(vals) >= 4 else float("nan")
                torque = _decode_float(vals, 4) if len(vals) >= 6 else float("nan")
                print(f"sample {sample}: coils raw={coils.hex()} agitator={bool(bits & 1)} "
                      f"heater={bool(bits & 2)} tempC={temp:.2f} viscCp={visc:.2f} torqueNm={torque:.2f}")
                if not (math.isfinite(temp) and math.isfinite(visc) and math.isfinite(torque)
                        and 0.0 < temp < 120.0 and 15.0 <= visc <= 140.0 and 0.0 <= torque < 60.0):
                    ok = False
                if sample == 1:
                    time.sleep(2.0)
            # FC05 write / read-back / restore on coil 0
            cur = _send_recv(sock, 91, bytes([FC_READ_COILS]) + struct.pack(">HH", 0, 1))
            orig = bool(cur[2] & 1)
            _send_recv(sock, 92, bytes([FC_WRITE_SINGLE_COIL]) + struct.pack(">HH", 0, 0x0000 if orig else 0xFF00))
            after = _send_recv(sock, 93, bytes([FC_READ_COILS]) + struct.pack(">HH", 0, 1))
            toggled = bool(after[2] & 1)
            print(f"FC05: original={orig} after_write={toggled}")
            ok = ok and (toggled == (not orig))
            _send_recv(sock, 94, bytes([FC_WRITE_SINGLE_COIL]) + struct.pack(">HH", 0, 0xFF00 if orig else 0x0000))
    except Exception as exc:  # noqa: BLE001
        print(f"SELF-TEST FAIL: {exc!r}")
        ok = False
    finally:
        stop.set()
    print("SELF-TEST " + ("PASS" if ok else "FAIL"))
    return 0 if ok else 1


def main(argv):
    if "--self-test" in argv:
        return self_test()
    try:
        serve()
    except KeyboardInterrupt:
        _log("interrupted, shutting down")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
