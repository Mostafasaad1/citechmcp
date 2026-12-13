#!/usr/bin/env python3
"""CoolingLoopV3 PLC simulator: Modbus TCP cooling-water loop PLC.

Stdlib-only Modbus TCP server on 127.0.0.1:1508, Unit ID 1. Implements
FC01 (Read Coils), FC03 (Read Holding Registers), FC05 (Write Single
Coil) and FC16 (Write Multiple Registers), with proper Modbus exception
responses for unsupported functions, wrong unit id and out-of-range
addresses. One 250 ms tick advances the process model; one lock guards
the whole process image; the ticker runs on its own thread and each
accepted socket is served on a worker thread.

Signal map (wire offsets; Citect MODNET 1-indexed address in brackets):
  coil 0      [00001] DIGITAL Bool_CircPumpRun      - 6 s ON / 4 s OFF
                                            auto-cycle + FC05 override
  coil 1      [00002] DIGITAL Bool_BypassValveOpen  - thermostat:
                                            open below 30 C supply,
                                            closed at/above 32 C supply
                                            + FC05 override
  coil 2      [00003] DIGITAL Bool_FanRun           - ON when
                                            Real_ReturnTempC > 35 C
  regs 10-11  [40011]   REAL    Real_SupplyTempC    - degC, CDAB float
  regs 12-13  [40013]   REAL    Real_ReturnTempC    - degC, CDAB float
  regs 14-15  [40015]   REAL    Real_FlowRateLpm    - lpm, CDAB float

Float word order is MODNET-native CDAB: the two 16-bit holding
registers carry the low word first (struct '>f' bytes [A,B,C,D] are
sent as register pair (C,D),(A,B)). Drivers reading these tags must use
CDAB word order, which is the Citect MODNET default for REAL tags.

FC05 writes act as operator overrides: the written coil value is held
for OVERRIDE_SECONDS, then the automatic cycle / thermostat resumes.

Process model (first-order lags, 250 ms tick):
  * Supply temperature drifts toward 28 C while the circulation pump
    runs (cooling) or toward 40 C while it is off.
  * Return temperature tracks supply plus a loop delta (about 9 C with
    the pump on, reduced to about 5 C while the bypass valve is open).
  * Flow rises toward 140 lpm with the pump on (95 lpm with the bypass
    open) and decays to 0 with the pump off.
  * The cooling fan follows the return temperature (> 35 C = ON).

Usage:
  python plc_simulator.py              serve on 127.0.0.1:1508
  python plc_simulator.py --self-test  serve ephemerally, run live
                                       Modbus checks, print PASS, exit
"""

import math
import socket
import struct
import sys
import threading
import time

HOST = "127.0.0.1"
PORT = 1508
UNIT_ID = 1
TICK_SECONDS = 0.25
OVERRIDE_SECONDS = 10.0

# Coil wire offsets (Citect address = offset + 1, zero-padded: 00001..)
COIL_PUMP = 0        # 00001 Bool_CircPumpRun
COIL_BYPASS = 1      # 00002 Bool_BypassValveOpen
COIL_FAN = 2         # 00003 Bool_FanRun
COIL_COUNT = 3

# Holding register wire offsets (Citect address = offset + 40001)
REG_SUPPLY = 10      # 40011 Real_SupplyTempC
REG_RETURN = 12      # 40013 Real_ReturnTempC
REG_FLOW = 14        # 40015 Real_FlowRateLpm
REG_COUNT = 6        # regs 10..15

FC_READ_COILS = 0x01
FC_READ_HOLDING = 0x03
FC_WRITE_SINGLE_COIL = 0x05
FC_WRITE_MULTIPLE_REGS = 0x10

EX_ILLEGAL_FUNCTION = 0x01
EX_ILLEGAL_DATA_ADDRESS = 0x02
EX_ILLEGAL_DATA_VALUE = 0x03
EX_GATEWAY_TARGET_FAILED_TO_RESPOND = 0x0B

PUMP_ON_SECONDS = 6.0
PUMP_OFF_SECONDS = 4.0
BYPASS_OPEN_BELOW_C = 30.0
BYPASS_CLOSE_AT_C = 32.0
FAN_ON_ABOVE_C = 35.0

SUPPLY_TARGET_PUMP_ON = 28.0
SUPPLY_TARGET_PUMP_OFF = 40.0
RETURN_DELTA_PUMP_ON = 9.0
RETURN_DELTA_BYPASS_OPEN = 5.0
RETURN_DELTA_PUMP_OFF = 4.0
FLOW_TARGET_PUMP_ON = 140.0
FLOW_TARGET_BYPASS_OPEN = 95.0

SUPPLY_MIN, SUPPLY_MAX = 18.0, 55.0
RETURN_MIN, RETURN_MAX = 18.0, 65.0
FLOW_MIN, FLOW_MAX = 0.0, 200.0


def encode_pair_cdab(value):
    """REAL -> two holding registers, CDAB (low word first) order."""
    hi, lo = struct.unpack(">HH", struct.pack(">f", float(value)))
    return lo, hi


def decode_pair_cdab(reg_lo, reg_hi):
    """Two CDAB holding registers -> REAL (inverse of encode_pair_cdab)."""
    return struct.unpack(">f", struct.pack(">HH", reg_hi & 0xFFFF, reg_lo & 0xFFFF))[0]


class CoolingProcess:
    """Thread-safe cooling-loop process model plus raw Modbus image."""

    def __init__(self):
        self._lock = threading.Lock()
        self._t0 = time.monotonic()
        self._tick_count = 0
        self._supply_c = 34.0
        self._return_c = 38.0
        self._flow_lpm = 0.0
        self._pump_on = True
        self._bypass_open = False
        self._fan_on = True
        self._coil_override = {}  # addr -> (value, expiry_monotonic)
        self._raw_regs = {}       # FC16-written shadow regs 10..15

    # -- automatic coil rules (called with the lock held) -----------------
    def _pump_auto_locked(self, elapsed):
        cycle = PUMP_ON_SECONDS + PUMP_OFF_SECONDS
        return (elapsed % cycle) < PUMP_ON_SECONDS

    def _bypass_auto_locked(self):
        if self._supply_c < BYPASS_OPEN_BELOW_C:
            return True
        if self._supply_c >= BYPASS_CLOSE_AT_C:
            return False
        return self._bypass_open

    def _coil_auto_locked(self, addr, elapsed):
        if addr == COIL_PUMP:
            return self._pump_auto_locked(elapsed)
        if addr == COIL_BYPASS:
            return self._bypass_auto_locked()
        if addr == COIL_FAN:
            return self._return_c > FAN_ON_ABOVE_C
        return False

    def _coil_value_locked(self, addr, elapsed):
        override = self._coil_override.get(addr)
        if override is not None and override[1] > time.monotonic():
            return override[0]
        return self._coil_auto_locked(addr, elapsed)

    # -- simulation --------------------------------------------------------
    def tick(self):
        with self._lock:
            self._tick_count += 1
            elapsed = time.monotonic() - self._t0

            self._pump_on = self._coil_value_locked(COIL_PUMP, elapsed)
            self._bypass_open = self._coil_value_locked(COIL_BYPASS, elapsed)
            self._fan_on = self._coil_value_locked(COIL_FAN, elapsed)

            supply_target = SUPPLY_TARGET_PUMP_ON if self._pump_on else SUPPLY_TARGET_PUMP_OFF
            wobble = 0.3 * math.sin(self._tick_count * 0.11)
            self._supply_c += (supply_target - self._supply_c) * 0.04 + wobble * 0.05
            self._supply_c = max(SUPPLY_MIN, min(SUPPLY_MAX, self._supply_c))

            if not self._pump_on:
                delta = RETURN_DELTA_PUMP_OFF
            elif self._bypass_open:
                delta = RETURN_DELTA_BYPASS_OPEN
            else:
                delta = RETURN_DELTA_PUMP_ON
            self._return_c += ((self._supply_c + delta) - self._return_c) * 0.10
            self._return_c = max(RETURN_MIN, min(RETURN_MAX, self._return_c))

            if not self._pump_on:
                flow_target = 0.0
            elif self._bypass_open:
                flow_target = FLOW_TARGET_BYPASS_OPEN
            else:
                flow_target = FLOW_TARGET_PUMP_ON
            self._flow_lpm += (flow_target - self._flow_lpm) * 0.25
            self._flow_lpm = max(FLOW_MIN, min(FLOW_MAX, self._flow_lpm))

            self._fan_on = self._return_c > FAN_ON_ABOVE_C

    # -- snapshot ----------------------------------------------------------
    def snapshot(self):
        with self._lock:
            return {
                "pump_on": bool(self._pump_on),
                "bypass_open": bool(self._bypass_open),
                "fan_on": bool(self._fan_on),
                "supply_c": round(self._supply_c, 2),
                "return_c": round(self._return_c, 2),
                "flow_lpm": round(self._flow_lpm, 1),
            }

    # -- Modbus image access ----------------------------------------------
    def coil_at(self, offset):
        with self._lock:
            elapsed = time.monotonic() - self._t0
            return bool(self._coil_value_locked(offset, elapsed))

    def set_coil(self, offset, value):
        """FC05 write: hold the written value for OVERRIDE_SECONDS."""
        with self._lock:
            self._coil_override[offset] = (
                bool(value), time.monotonic() + OVERRIDE_SECONDS)

    def register_at(self, offset):
        with self._lock:
            if offset in self._raw_regs:
                return int(self._raw_regs[offset]) & 0xFFFF
            values = {
                REG_SUPPLY: round(self._supply_c, 2),
                REG_RETURN: round(self._return_c, 2),
                REG_FLOW: round(self._flow_lpm, 1),
            }
            for start, value in values.items():
                lo, hi = encode_pair_cdab(value)
                if offset == start:
                    return lo
                if offset == start + 1:
                    return hi
            return 0

    def set_register(self, offset, value):
        with self._lock:
            self._raw_regs[offset] = int(value) & 0xFFFF


def ticker(process, halt):
    while not halt.is_set():
        process.tick()
        halt.wait(TICK_SECONDS)


def read_exactly(conn, count):
    buf = b""
    while len(buf) < count:
        chunk = conn.recv(count - len(buf))
        if not chunk:
            return None
        buf += chunk
    return buf


def exception_frame(txn, unit, function, code):
    payload = bytes((function | 0x80, code))
    return struct.pack(">HHHB", txn, 0, len(payload) + 1, unit) + payload


def answer_frame(process, frame):
    """Decode one MBAP/PDU frame and build the reply (None => close)."""
    if len(frame) < 8:
        return None
    txn = struct.unpack(">H", frame[0:2])[0]
    unit, function = frame[6], frame[7]
    body = frame[8:]
    clock = time.strftime("%H:%M:%S")

    if unit != UNIT_ID:
        print(f"{clock} txn={txn} unit={unit} fc={function} -> exc 0x0B", flush=True)
        return exception_frame(txn, unit, function, EX_GATEWAY_TARGET_FAILED_TO_RESPOND)

    if function == FC_READ_COILS:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        if qty == 0 or start + qty > COIL_COUNT:
            print(f"{clock} txn={txn} FC01 @{start} q={qty} -> exc 0x02", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        packed = bytearray((qty + 7) // 8)
        for i in range(qty):
            if process.coil_at(start + i):
                packed[i // 8] |= 1 << (i % 8)
        print(f"{clock} txn={txn} FC01 @{start} q={qty} -> {bytes(packed).hex()} "
              f"{process.snapshot()}", flush=True)
        reply_body = bytes((function, len(packed))) + bytes(packed)

    elif function == FC_READ_HOLDING:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        if qty == 0 or start < REG_SUPPLY or start + qty > REG_SUPPLY + REG_COUNT:
            print(f"{clock} txn={txn} FC03 @{start} q={qty} -> exc 0x02", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        values = [process.register_at(start + i) for i in range(qty)]
        print(f"{clock} txn={txn} FC03 @{start} q={qty} -> "
              f"{[hex(v) for v in values]} {process.snapshot()}", flush=True)
        reply_body = bytes((function, qty * 2)) + b"".join(
            struct.pack(">H", v) for v in values)

    elif function == FC_WRITE_SINGLE_COIL:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        addr, value = struct.unpack(">HH", body[:4])
        if addr >= COIL_COUNT:
            print(f"{clock} txn={txn} FC05 @{addr} -> exc 0x02", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        if value not in (0x0000, 0xFF00):
            print(f"{clock} txn={txn} FC05 @{addr} val=0x{value:04X} -> exc 0x03", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        process.set_coil(addr, value == 0xFF00)
        print(f"{clock} txn={txn} FC05 @{addr} = {'ON' if value == 0xFF00 else 'OFF'} "
              f"(override {OVERRIDE_SECONDS:.0f}s)", flush=True)
        reply_body = bytes((function,)) + body[:4]

    elif function == FC_WRITE_MULTIPLE_REGS:
        if len(body) < 6:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        nbytes = body[4]
        if start < REG_SUPPLY or start + qty > REG_SUPPLY + REG_COUNT or nbytes != qty * 2:
            print(f"{clock} txn={txn} FC16 @{start} q={qty} -> exc 0x02", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        blob = body[5:5 + nbytes]
        for i in range(qty):
            process.set_register(start + i, struct.unpack(">H", blob[2 * i:2 * i + 2])[0])
        print(f"{clock} txn={txn} FC16 @{start} q={qty} bytes={blob.hex()}", flush=True)
        reply_body = bytes((function,)) + struct.pack(">HH", start, qty)

    else:
        print(f"{clock} txn={txn} fc={function} -> exc 0x01", flush=True)
        return exception_frame(txn, unit, function, EX_ILLEGAL_FUNCTION)

    return struct.pack(">HHHB", txn, 0, len(reply_body) + 1, unit) + reply_body


def serve_one(process, conn, peer):
    print(f"client {peer} connected", flush=True)
    try:
        while True:
            head = read_exactly(conn, 7)
            if head is None:
                break
            length = struct.unpack(">H", head[4:6])[0]
            tail = read_exactly(conn, length - 1) if length > 1 else b""
            if tail is None:
                break
            reply = answer_frame(process, head + tail)
            if reply is None:
                break
            conn.sendall(reply)
    except (ConnectionError, OSError) as exc:
        print(f"client {peer} dropped: {exc}", flush=True)
    finally:
        conn.close()
        print(f"client {peer} disconnected", flush=True)


def make_listener(host, port):
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind((host, port))
    listener.listen(16)
    return listener


def serve_loop(process, listener, halt):
    try:
        while not halt.is_set():
            listener.settimeout(0.5)
            try:
                conn, peer = listener.accept()
            except socket.timeout:
                continue
            threading.Thread(target=serve_one, args=(process, conn, peer),
                             daemon=True, name="cooling-client").start()
    except OSError:
        pass
    finally:
        listener.close()


# ----------------------------------------------------------------------
# Self-test: live Modbus checks against an ephemeral instance
# ----------------------------------------------------------------------
class _Client:
    def __init__(self, port):
        self.sock = socket.create_connection((HOST, port), timeout=5)
        self.txid = 0

    def close(self):
        self.sock.close()

    def request(self, pdu):
        self.txid += 1
        self.sock.sendall(struct.pack(">HHHB", self.txid, 0, len(pdu) + 1, UNIT_ID) + pdu)
        header = read_exactly(self.sock, 7)
        _tx, _proto, length, _unit = struct.unpack(">HHHB", header)
        body = read_exactly(self.sock, length - 1)
        if body and body[0] & 0x80:
            raise AssertionError(f"Modbus exception fc=0x{body[0]:02x} code={body[1]}")
        return body

    def read_coils(self, addr, qty):
        body = self.request(bytes([FC_READ_COILS]) + struct.pack(">HH", addr, qty))
        return [bool(body[2 + (i // 8)] >> (i % 8) & 1) for i in range(qty)]

    def read_regs(self, addr, qty):
        body = self.request(bytes([FC_READ_HOLDING]) + struct.pack(">HH", addr, qty))
        return [struct.unpack(">H", body[2 + 2 * i:4 + 2 * i])[0] for i in range(qty)]

    def read_float_cdab(self, reg):
        lo, hi = self.read_regs(reg, 2)
        return decode_pair_cdab(lo, hi)

    def write_coil(self, addr, on):
        self.request(bytes([FC_WRITE_SINGLE_COIL]) +
                     struct.pack(">HH", addr, 0xFF00 if on else 0x0000))

    def write_regs(self, addr, values):
        blob = b"".join(struct.pack(">H", v) for v in values)
        self.request(bytes([FC_WRITE_MULTIPLE_REGS]) +
                     struct.pack(">HHB", addr, len(values), len(blob)) + blob)


def _check(condition, message):
    if not condition:
        raise AssertionError(message)
    print(f"  ok: {message}", flush=True)


def self_test():
    # Pure CDAB codec checks (known vectors).
    for value in (0.0, 1.5, -12.25, 34.0, 140.0, 3.1415927):
        lo, hi = encode_pair_cdab(value)
        back = decode_pair_cdab(lo, hi)
        _check(abs(back - value) < 1e-5, f"CDAB round-trip {value} -> {back}")
    lo, hi = encode_pair_cdab(1.0)  # IEEE754 1.0 = 0x3F800000 -> CDAB regs (0x0000, 0x3F80)
    _check((lo, hi) == (0x0000, 0x3F80), f"CDAB 1.0 registers lo=0x{lo:04X} hi=0x{hi:04X}")

    process = CoolingProcess()
    halt = threading.Event()
    threading.Thread(target=ticker, args=(process, halt), daemon=True,
                     name="cooling-ticker").start()
    listener = make_listener(HOST, 0)
    port = listener.getsockname()[1]
    threading.Thread(target=serve_loop, args=(process, listener, halt),
                     daemon=True, name="cooling-server").start()
    print(f"self-test server on {HOST}:{port}", flush=True)
    client = _Client(port)
    try:
        coils = client.read_coils(0, 3)
        _check(len(coils) == 3, f"FC01 coils 0..2 readable: {coils}")

        supply = client.read_float_cdab(REG_SUPPLY)
        ret = client.read_float_cdab(REG_RETURN)
        flow = client.read_float_cdab(REG_FLOW)
        _check(SUPPLY_MIN <= supply <= SUPPLY_MAX, f"FC03 supply {supply} in range")
        _check(RETURN_MIN <= ret <= RETURN_MAX, f"FC03 return {ret} in range")
        _check(FLOW_MIN <= flow <= FLOW_MAX, f"FC03 flow {flow} in range")

        before = client.read_coils(COIL_PUMP, 1)[0]
        client.write_coil(COIL_PUMP, not before)
        after = client.read_coils(COIL_PUMP, 1)[0]
        _check(after == (not before), f"FC05 pump override {before} -> {after}")
        client.write_coil(COIL_PUMP, before)
        restored = client.read_coils(COIL_PUMP, 1)[0]
        _check(restored == before, f"FC05 pump restore -> {restored}")

        probe_regs = encode_pair_cdab(42.5)
        client.write_regs(REG_SUPPLY, list(probe_regs))
        readback = client.read_float_cdab(REG_SUPPLY)
        _check(abs(readback - 42.5) < 1e-4, f"FC16/CDAB supply write-readback {readback}")
    finally:
        client.close()
        halt.set()
        listener.close()
    print("SELF-TEST PASS: plc_simulator.py (CDAB, FC01/03/05/16)", flush=True)
    return 0


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    if "--self-test" in argv:
        try:
            return self_test()
        except AssertionError as exc:
            print(f"SELF-TEST FAIL: {exc}", flush=True)
            return 1

    process = CoolingProcess()
    halt = threading.Event()
    threading.Thread(target=ticker, args=(process, halt), daemon=True,
                     name="cooling-ticker").start()
    listener = make_listener(HOST, PORT)
    print(f"CoolingLoopV3 simulator listening {HOST}:{PORT} unit={UNIT_ID} "
          f"Pump coil@{COIL_PUMP} Bypass coil@{COIL_BYPASS} Fan coil@{COIL_FAN} "
          f"SupplyTemp regs@{REG_SUPPLY} ReturnTemp regs@{REG_RETURN} "
          f"FlowRate regs@{REG_FLOW} (CDAB)", flush=True)
    try:
        while True:
            conn, peer = listener.accept()
            threading.Thread(target=serve_one, args=(process, conn, peer),
                             daemon=True, name="cooling-client").start()
    except KeyboardInterrupt:
        print("interrupted; exiting", flush=True)
    finally:
        halt.set()
        listener.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
