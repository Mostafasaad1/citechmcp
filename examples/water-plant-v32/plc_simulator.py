#!/usr/bin/env python3
"""WaterPlantV32 PLC simulator: Modbus TCP water treatment / booster PLC.

Stdlib-only Modbus TCP server on 127.0.0.1:1512, Unit ID 1. Implements
FC01 (Read Coils), FC03 (Read Holding Registers), FC05 (Write Single
Coil), FC06 (Write Single Register), FC15 (Write Multiple Coils) and
FC16 (Write Multiple Registers), with proper Modbus exception
responses for unsupported functions, wrong unit id and out-of-range
addresses. FC01 reads past the last defined coil return OFF padding
(Citect MODNET polls coils in fixed 16-point blocks regardless of how
many DIGITAL tags are configured - live-proven in ReactorAnimV31).
One 250 ms tick advances the process model in live mode; one lock
guards the whole process image; the ticker runs on its own thread and
each accepted socket is served on a worker thread. Never binds port
1504 (the unrelated pump simulator), 1508 (CoolingLoopV3) or 1510
(ReactorAnimV31).

Signal map (wire offsets; Citect MODNET 1-indexed address in brackets):
  coil 0      [00001] DIGITAL WP_BoosterRun          - booster pump run
  coil 1      [00002] DIGITAL WP_InletValveOpen      - inlet valve open
  coil 2      [00003] DIGITAL WP_HighTurbidityAlarm  - high turbidity alarm
  regs 10-11  [40011] REAL    WP_ClearwellLevel      - 0..100 %, CDAB float
  regs 12-13  [40013] REAL    WP_HeaderPressure      - 0..10 bar, CDAB float
  regs 14-15  [40015] REAL    WP_FlowRate            - 0..250 m3/h, CDAB float
  regs 16-17  [40017] REAL    WP_Setpoint            - 0..100 %, CDAB float

Float word order is MODNET-native CDAB (the proven Citect 2018 R2
MODNET format): struct '>f' bytes [A,B,C,D] are sent as register pair
(C,D),(A,B) - low word first. Drivers reading the REAL tags must use
CDAB word order.

Modes:
  --mode live      (default) Smooth first-order physics loop: with the
                   booster pump and inlet valve on, the clearwell level
                   ramps toward the setpoint, header pressure toward
                   6.4 bar and flow toward 185 m3/h; with the pump off,
                   level drains toward 15 %, pressure decays toward
                   1.2 bar and flow stops. The turbidity alarm coil
                   asserts while the level is starved (< 30 %). FC05
                   writes set the coil state persistently (operator
                   toggles from the Citect page buttons).
  --mode scripted  No physics: the process image holds exactly what
                   Modbus writes put there. --scenario standby seeds
                   State 1 (Booster=0, Valve=0, Alarm=1, Level=24.0,
                   Pressure=1.2, Flow=0.0, Setpoint=75.0);
                   --scenario running seeds State 2 (Booster=1,
                   Valve=1, Alarm=0, Level=82.5, Pressure=6.4,
                   Flow=185.0, Setpoint=75.0). The driver flips
                   State 1 -> State 2 via FC05/FC16 writes over
                   127.0.0.1:1512 for deterministic screenshot
                   verification (aliases idle/active also accepted).

Usage:
  python plc_simulator.py                        live physics on 1512
  python plc_simulator.py --mode scripted        State 1 held on 1512
  python plc_simulator.py --mode scripted --scenario running
  python plc_simulator.py --self-test            ephemeral checks, exit
"""

import math
import socket
import struct
import sys
import threading
import time

HOST = "127.0.0.1"
PORT = 1512
UNIT_ID = 1
TICK_SECONDS = 0.25

# Coil wire offsets (Citect address = offset + 1, zero-padded: 00001..)
COIL_BOOSTER = 0     # 00001 WP_BoosterRun
COIL_VALVE = 1       # 00002 WP_InletValveOpen
COIL_ALARM = 2       # 00003 WP_HighTurbidityAlarm
COIL_COUNT = 3

# Holding register wire offsets (Citect address = offset + 40001).
# Every analog tag is a CDAB REAL occupying 2 registers.
REG_LEVEL = 10       # 40011 WP_ClearwellLevel (REAL CDAB, 2 registers)
REG_PRESSURE = 12    # 40013 WP_HeaderPressure (REAL CDAB, 2 registers)
REG_FLOW = 14        # 40015 WP_FlowRate (REAL CDAB, 2 registers)
REG_SETPOINT = 16    # 40017 WP_Setpoint (REAL CDAB, 2 registers)
REG_COUNT = 18       # regs 0..17

FC_READ_COILS = 0x01
FC_READ_HOLDING = 0x03
FC_WRITE_SINGLE_COIL = 0x05
FC_WRITE_SINGLE_REG = 0x06
FC_WRITE_MULTIPLE_COILS = 0x0F
FC_WRITE_MULTIPLE_REGS = 0x10

EX_ILLEGAL_FUNCTION = 0x01
EX_ILLEGAL_DATA_ADDRESS = 0x02
EX_ILLEGAL_DATA_VALUE = 0x03
EX_GATEWAY_TARGET_FAILED_TO_RESPOND = 0x0B

LEVEL_MIN, LEVEL_MAX = 0.0, 100.0
PRESSURE_MIN, PRESSURE_MAX = 0.0, 10.0
FLOW_MIN, FLOW_MAX = 0.0, 250.0
SETPOINT_MIN, SETPOINT_MAX = 0.0, 100.0
LEVEL_DRAIN_TARGET = 15.0
PRESSURE_RUN_TARGET = 6.4
PRESSURE_IDLE_TARGET = 1.2
FLOW_RUN_TARGET = 185.0
TURBIDITY_LEVEL_THRESHOLD = 30.0

STATE_STANDBY = {
    "booster": False, "valve": False, "alarm": True,
    "level": 24.0, "pressure": 1.2, "flow": 0.0, "setpoint": 75.0,
}
STATE_RUNNING = {
    "booster": True, "valve": True, "alarm": False,
    "level": 82.5, "pressure": 6.4, "flow": 185.0, "setpoint": 75.0,
}
_FLOAT_LIMITS = {
    REG_LEVEL: (LEVEL_MIN, LEVEL_MAX, "level"),
    REG_PRESSURE: (PRESSURE_MIN, PRESSURE_MAX, "pressure"),
    REG_FLOW: (FLOW_MIN, FLOW_MAX, "flow"),
    REG_SETPOINT: (SETPOINT_MIN, SETPOINT_MAX, "setpoint"),
}


def encode_pair_cdab(value):
    """REAL -> two holding registers, CDAB (low word first) order."""
    hi, lo = struct.unpack(">HH", struct.pack(">f", float(value)))
    return lo, hi


def decode_pair_cdab(reg_lo, reg_hi):
    """Two CDAB holding registers -> REAL (inverse of encode_pair_cdab)."""
    return struct.unpack(">f", struct.pack(">HH", reg_hi & 0xFFFF, reg_lo & 0xFFFF))[0]


class WaterProcess:
    """Thread-safe water plant process model plus raw Modbus image."""

    def __init__(self, scripted=False, scenario="standby"):
        self._lock = threading.Lock()
        self._stc = scripted
        seed = STATE_RUNNING if scenario == "running" else STATE_STANDBY
        self._booster = bool(seed["booster"])
        self._valve = bool(seed["valve"])
        self._alarm = bool(seed["alarm"])
        self._level = float(seed["level"])
        self._pressure = float(seed["pressure"])
        self._flow = float(seed["flow"])
        self._setpoint = float(seed["setpoint"])
        self._tick_count = 0
        self._raw_regs = {}  # FC16/FC06-written shadow regs (pairs in flight)

    # -- simulation (live mode only; scripted tick is a no-op) -------------
    def tick(self):
        with self._lock:
            if self._stc:
                return
            self._tick_count += 1
            running = self._booster and self._valve
            # Clearwell level: fills toward setpoint with booster+valve
            # on, drains to the heel level when starved. First-order lag.
            level_target = self._setpoint if running else LEVEL_DRAIN_TARGET
            wobble = 0.15 * math.sin(self._tick_count * 0.09)
            self._level += (level_target - self._level) * 0.06 + wobble * 0.03
            self._level = max(LEVEL_MIN, min(LEVEL_MAX, self._level))
            # Header pressure follows the booster directly.
            pressure_target = PRESSURE_RUN_TARGET if self._booster else PRESSURE_IDLE_TARGET
            self._pressure += (pressure_target - self._pressure) * 0.08
            self._pressure = max(PRESSURE_MIN, min(PRESSURE_MAX, self._pressure))
            # Flow needs both the booster and the open inlet valve.
            flow_target = FLOW_RUN_TARGET if running else 0.0
            self._flow += (flow_target - self._flow) * 0.08
            self._flow = max(FLOW_MIN, min(FLOW_MAX, self._flow))
            self._flow = min(self._flow, FLOW_MAX)
            # Turbidity alarm asserts while the clearwell is starved.
            self._alarm = self._level < TURBIDITY_LEVEL_THRESHOLD

    # -- snapshot ----------------------------------------------------------
    def snapshot(self):
        with self._lock:
            return {
                "booster": bool(self._booster),
                "valve": bool(self._valve),
                "alarm": bool(self._alarm),
                "level": round(self._level, 2),
                "pressure": round(self._pressure, 2),
                "flow": round(self._flow, 2),
                "setpoint": round(self._setpoint, 2),
            }

    # -- Modbus image access ----------------------------------------------
    def coil_at(self, offset):
        with self._lock:
            if offset == COIL_BOOSTER:
                return bool(self._booster)
            if offset == COIL_VALVE:
                return bool(self._valve)
            if offset == COIL_ALARM:
                return bool(self._alarm)
            return False

    def set_coil(self, offset, value):
        """FC05 write: persistent operator coil state (toggle buttons)."""
        with self._lock:
            if offset == COIL_BOOSTER:
                self._booster = bool(value)
            elif offset == COIL_VALVE:
                self._valve = bool(value)
            elif offset == COIL_ALARM:
                self._alarm = bool(value)

    def _float_value_locked(self, key):
        return {
            "level": self._level, "pressure": self._pressure,
            "flow": self._flow, "setpoint": self._setpoint,
        }[key]

    def register_at(self, offset):
        with self._lock:
            if offset in self._raw_regs:
                return int(self._raw_regs[offset]) & 0xFFFF
            for start, (_lo, _hi, key) in _FLOAT_LIMITS.items():
                if offset in (start, start + 1):
                    lo_r, hi_r = encode_pair_cdab(self._float_value_locked(key))
                    return lo_r if offset == start else hi_r
            return 0

    def set_register(self, offset, value):
        """FC06/FC16 write. Float pairs land in the process model once
        both halves arrive; gap registers land in the raw shadow image."""
        with self._lock:
            value16 = int(value) & 0xFFFF
            for start in _FLOAT_LIMITS:
                if offset in (start, start + 1):
                    self._raw_regs[offset] = value16
                    self._apply_float_pair_locked(start)
                    return
            self._raw_regs[offset] = value16

    def _apply_float_pair_locked(self, start):
        """Fold a fully written CDAB pair back into the float model."""
        if start in self._raw_regs and start + 1 in self._raw_regs:
            lo_lim, hi_lim, key = _FLOAT_LIMITS[start]
            decoded = decode_pair_cdab(
                self._raw_regs[start], self._raw_regs[start + 1])
            decoded = max(lo_lim, min(hi_lim, decoded))
            if key == "level":
                self._level = decoded
            elif key == "pressure":
                self._pressure = decoded
            elif key == "flow":
                self._flow = decoded
            else:
                self._setpoint = decoded
            del self._raw_regs[start]
            del self._raw_regs[start + 1]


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
        if qty == 0 or qty > 2000:
            print(f"{clock} txn={txn} FC01 @{start} q={qty} -> exc 0x03", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        if start >= COIL_COUNT:
            print(f"{clock} txn={txn} FC01 @{start} q={qty} -> exc 0x02", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        packed = bytearray((qty + 7) // 8)
        for i in range(qty):
            # Coils past the last defined point read OFF (block padding).
            if start + i < COIL_COUNT and process.coil_at(start + i):
                packed[i // 8] |= 1 << (i % 8)
        print(f"{clock} txn={txn} FC01 @{start} q={qty} -> {bytes(packed).hex()} "
              f"{process.snapshot()}", flush=True)
        reply_body = bytes((function, len(packed))) + bytes(packed)

    elif function == FC_READ_HOLDING:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        if qty == 0 or start + qty > REG_COUNT:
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
        print(f"{clock} txn={txn} FC05 @{addr} = {'ON' if value == 0xFF00 else 'OFF'}", flush=True)
        reply_body = bytes((function,)) + body[:4]

    elif function == FC_WRITE_MULTIPLE_COILS:
        if len(body) < 6:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        nbytes = body[4]
        if qty == 0 or qty > 1968 or nbytes != (qty + 7) // 8 or len(body) < 5 + nbytes:
            print(f"{clock} txn={txn} FC15 @{start} q={qty} -> exc 0x03", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        blob = body[5:5 + nbytes]
        for i in range(qty):
            if start + i < COIL_COUNT and (blob[i // 8] >> (i % 8)) & 1:
                process.set_coil(start + i, True)
            elif start + i < COIL_COUNT:
                process.set_coil(start + i, False)
        print(f"{clock} txn={txn} FC15 @{start} q={qty} bytes={blob.hex()} "
              f"{process.snapshot()}", flush=True)
        reply_body = bytes((function,)) + struct.pack(">HH", start, qty)

    elif function == FC_WRITE_SINGLE_REG:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        addr, value = struct.unpack(">HH", body[:4])
        if addr >= REG_COUNT:
            print(f"{clock} txn={txn} FC06 @{addr} -> exc 0x02", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        process.set_register(addr, value)
        print(f"{clock} txn={txn} FC06 @{addr} = {value} {process.snapshot()}", flush=True)
        reply_body = bytes((function,)) + body[:4]

    elif function == FC_WRITE_MULTIPLE_REGS:
        if len(body) < 6:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        nbytes = body[4]
        if start + qty > REG_COUNT or nbytes != qty * 2:
            print(f"{clock} txn={txn} FC16 @{start} q={qty} -> exc 0x02", flush=True)
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        blob = body[5:5 + nbytes]
        for i in range(qty):
            process.set_register(start + i, struct.unpack(">H", blob[2 * i:2 * i + 2])[0])
        print(f"{clock} txn={txn} FC16 @{start} q={qty} bytes={blob.hex()} "
              f"{process.snapshot()}", flush=True)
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
                             daemon=True, name="water-client").start()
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

    def write_coils(self, addr, values):
        blob = bytearray((len(values) + 7) // 8)
        for i, v in enumerate(values):
            if v:
                blob[i // 8] |= 1 << (i % 8)
        self.request(bytes([FC_WRITE_MULTIPLE_COILS]) +
                     struct.pack(">HHB", addr, len(values), len(blob)) + bytes(blob))

    def write_reg(self, addr, value):
        self.request(bytes([FC_WRITE_SINGLE_REG]) + struct.pack(">HH", addr, value))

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
    for value in (0.0, 1.5, -12.25, 24.0, 82.5, 6.4, 1.2, 185.0, 75.0, 3.1415927):
        lo, hi = encode_pair_cdab(value)
        back = decode_pair_cdab(lo, hi)
        _check(abs(back - value) < 1e-4, f"CDAB round-trip {value} -> {back}")
    lo, hi = encode_pair_cdab(1.0)  # IEEE754 1.0 = 0x3F800000 -> CDAB regs (0x0000, 0x3F80)
    _check((lo, hi) == (0x0000, 0x3F80), f"CDAB 1.0 registers lo=0x{lo:04X} hi=0x{hi:04X}")

    process = WaterProcess(scripted=True, scenario="standby")
    halt = threading.Event()
    listener = make_listener(HOST, 0)
    port = listener.getsockname()[1]
    threading.Thread(target=serve_loop, args=(process, listener, halt),
                     daemon=True, name="water-server").start()
    print(f"self-test server on {HOST}:{port}", flush=True)
    client = _Client(port)
    try:
        coils = client.read_coils(0, 3)
        _check(coils == [False, False, True], f"FC01 State1 coils (standby/alarm): {coils}")
        level = client.read_float_cdab(REG_LEVEL)
        pressure = client.read_float_cdab(REG_PRESSURE)
        flow = client.read_float_cdab(REG_FLOW)
        setpoint = client.read_float_cdab(REG_SETPOINT)
        _check(abs(level - 24.0) < 1e-4, f"FC03/CDAB Level State1 = {level}")
        _check(abs(pressure - 1.2) < 1e-4, f"FC03/CDAB Pressure State1 = {pressure}")
        _check(abs(flow - 0.0) < 1e-4, f"FC03/CDAB Flow State1 = {flow}")
        _check(abs(setpoint - 75.0) < 1e-4, f"FC03/CDAB Setpoint State1 = {setpoint}")

        client.write_coil(COIL_BOOSTER, True)
        _check(client.read_coils(COIL_BOOSTER, 1)[0] is True, "FC05 booster ON readback")
        client.write_coil(COIL_BOOSTER, False)
        _check(client.read_coils(COIL_BOOSTER, 1)[0] is False, "FC05 booster OFF restore")

        # Citect MODNET polls coils in 16-point blocks (live-proven):
        # reads past the last defined coil must return OFF padding.
        block = client.read_coils(0, 16)
        _check(len(block) == 16 and block[:3] == [False, False, True]
               and not any(block[3:]), f"FC01 16-point block padding: {block}")
        client.write_coils(0, [True, True, False])
        _check(client.read_coils(0, 3) == [True, True, False],
               "FC15 multiple-coils write-readback")
        client.write_coils(0, [False, False, True])

        # FC06 pair write of the setpoint CDAB halves (lo then hi).
        lo_sp, hi_sp = encode_pair_cdab(75.0)
        client.write_reg(REG_SETPOINT, lo_sp)
        client.write_reg(REG_SETPOINT + 1, hi_sp)
        _check(abs(client.read_float_cdab(REG_SETPOINT) - 75.0) < 1e-4,
               "FC06-lo/hi setpoint write-readback 75.0")

        client.write_regs(REG_LEVEL, list(encode_pair_cdab(82.5)))
        _check(abs(client.read_float_cdab(REG_LEVEL) - 82.5) < 1e-4,
               "FC16/CDAB level write-readback 82.5")
        client.write_regs(REG_PRESSURE, list(encode_pair_cdab(6.4)))
        _check(abs(client.read_float_cdab(REG_PRESSURE) - 6.4) < 1e-4,
               "FC16/CDAB pressure write-readback 6.4")
        client.write_regs(REG_FLOW, list(encode_pair_cdab(185.0)))
        _check(abs(client.read_float_cdab(REG_FLOW) - 185.0) < 1e-4,
               "FC16/CDAB flow write-readback 185.0")
        client.write_regs(REG_SETPOINT, list(encode_pair_cdab(75.0)))
        _check(abs(client.read_float_cdab(REG_SETPOINT) - 75.0) < 1e-4,
               "FC16/CDAB setpoint write-readback 75.0")
    finally:
        client.close()
        halt.set()
        listener.close()
        time.sleep(0.6)  # let daemon serve threads drain before exit
    print("SELF-TEST PASS: plc_simulator.py (CDAB, FC01/03/05/06/15/16)", flush=True)
    return 0


_SCENARIO_ALIASES = {"standby": "standby", "idle": "standby",
                     "running": "running", "active": "running"}


def _parse_args(argv):
    mode = "live"
    scenario = "standby"
    i = 0
    while i < len(argv):
        arg = argv[i]
        if arg == "--mode" and i + 1 < len(argv):
            mode = argv[i + 1]
            i += 2
            continue
        if arg.startswith("--mode="):
            mode = arg.split("=", 1)[1]
        elif arg == "--scenario" and i + 1 < len(argv):
            scenario = argv[i + 1]
            i += 2
            continue
        elif arg.startswith("--scenario="):
            scenario = arg.split("=", 1)[1]
        i += 1
    if mode not in ("live", "scripted"):
        raise SystemExit(f"--mode must be live|scripted, got {mode!r}")
    scenario = _SCENARIO_ALIASES.get(scenario)
    if scenario is None:
        raise SystemExit("--scenario must be standby|running (idle|active aliases)")
    return mode, scenario


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    if "--self-test" in argv:
        try:
            return self_test()
        except AssertionError as exc:
            print(f"SELF-TEST FAIL: {exc}", flush=True)
            return 1

    mode, scenario = _parse_args(argv)
    scripted = mode == "scripted"
    process = WaterProcess(scripted=scripted, scenario=scenario)
    halt = threading.Event()
    if not scripted:
        threading.Thread(target=ticker, args=(process, halt), daemon=True,
                         name="water-ticker").start()
    listener = make_listener(HOST, PORT)
    print(f"WaterPlantV32 simulator listening {HOST}:{PORT} unit={UNIT_ID} "
          f"mode={mode} scenario={scenario} Booster coil@{COIL_BOOSTER} "
          f"Valve coil@{COIL_VALVE} Alarm coil@{COIL_ALARM} "
          f"Level regs@{REG_LEVEL} Pressure regs@{REG_PRESSURE} "
          f"Flow regs@{REG_FLOW} Setpoint regs@{REG_SETPOINT} (CDAB) "
          f"initial={process.snapshot()}", flush=True)
    try:
        while True:
            conn, peer = listener.accept()
            threading.Thread(target=serve_one, args=(process, conn, peer),
                             daemon=True, name="water-client").start()
    except KeyboardInterrupt:
        print("interrupted; exiting", flush=True)
    finally:
        halt.set()
        listener.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
