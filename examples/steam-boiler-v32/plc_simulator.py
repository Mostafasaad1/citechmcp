#!/usr/bin/env python3
"""SteamBoilerV32 PLC simulator: Modbus TCP industrial steam boiler PLC.

Stdlib-only Modbus TCP server on 127.0.0.1:1514, Unit ID 1. Implements
FC01 (Read Coils), FC03 (Read Holding Registers), FC05 (Write Single
Coil), FC06 (Write Single Register), FC15 (Write Multiple Coils) and
FC16 (Write Multiple Registers), with proper Modbus exception
responses for unsupported functions, wrong unit id and out-of-range
addresses. FC01 reads past the last defined coil return OFF padding
(Citect MODNET polls coils in fixed 16-point blocks regardless of how
many DIGITAL tags are configured - live-proven in ReactorAnimV31 and
WaterPlantV32). One 250 ms tick advances the process model in live
mode; one lock guards the whole process image; the ticker runs on its
own thread and each accepted socket is served on a worker thread.
Never binds port 1504 (the unrelated pump simulator), 1508
(CoolingLoopV3), 1510 (ReactorAnimV31) or 1512 (WaterPlantV32).

Signal map (wire offsets; Citect MODNET 1-indexed address in brackets):
  coil 0      [00001] DIGITAL SB_BurnerFire        - burner firing
  coil 1      [00002] DIGITAL SB_FeedPumpRun       - feedwater pump run
  coil 2      [00003] DIGITAL SB_SteamValveOpen    - main steam valve open
  coil 3      [00004] DIGITAL SB_HighPressAlarm    - high steam pressure alarm
  regs 10-11  [40011] REAL    SB_DrumLevel         - 0..100 %, CDAB float
  regs 12-13  [40013] REAL    SB_SteamPressure     - 0..20 bar, CDAB float
  regs 14-15  [40015] REAL    SB_SteamTemp         - 100..450 C, CDAB float
  regs 16-17  [40017] REAL    SB_SteamFlow         - 0..50 t/h, CDAB float
  regs 18-19  [40019] REAL    SB_PressureSetpoint  - 0..20 bar, CDAB float

Float word order is MODNET-native CDAB (the proven Citect 2018 R2
MODNET format): struct '>f' bytes [A,B,C,D] are sent as register pair
(C,D),(A,B) - low word first. Drivers reading the REAL tags must use
CDAB word order.

Modes:
  --mode live      (default) Smooth first-order physics loop: firing
                   the burner drives steam pressure toward
                   setpoint + 2.5 bar (less with the steam valve open),
                   temperature follows pressure, drum level rises with
                   the feed pump running, steam flow follows pressure
                   while the valve is open, and the high-pressure
                   alarm asserts above 15 bar. FC05 writes set the
                   coil state persistently (operator toggles from the
                   Citect page buttons).
  --mode scripted  No physics: the process image holds exactly what
                   Modbus writes put there. --scenario standby seeds
                   State 1 (Cold Standby: Burner=0, FeedPump=0,
                   SteamValve=0, Alarm=0, Level=32.0, Pressure=2.4,
                   Temp=128.0, Flow=0.0, Setpoint=12.0);
                   --scenario firing seeds State 2 (Full Firing:
                   Burner=1, FeedPump=1, SteamValve=1, Alarm=1,
                   Level=76.5, Pressure=16.8, Temp=362.5, Flow=38.4,
                   Setpoint=14.5). The driver flips State 1 -> State 2
                   via FC05/FC16 writes over 127.0.0.1:1514 for
                   deterministic screenshot verification (aliases
                   idle/cold and running/active also accepted).

Usage:
  python plc_simulator.py                        live physics on 1514
  python plc_simulator.py --mode scripted        State 1 held on 1514
  python plc_simulator.py --mode scripted --scenario firing
  python plc_simulator.py --self-test            ephemeral checks, exit
"""

import math
import socket
import struct
import sys
import threading
import time

HOST = "127.0.0.1"
PORT = 1514
UNIT_ID = 1
TICK_SECONDS = 0.25

# Coil wire offsets (Citect address = offset + 1, zero-padded: 00001..)
COIL_BURNER = 0      # 00001 SB_BurnerFire
COIL_FEEDPUMP = 1    # 00002 SB_FeedPumpRun
COIL_STEAMVALVE = 2  # 00003 SB_SteamValveOpen
COIL_ALARM = 3       # 00004 SB_HighPressAlarm
COIL_COUNT = 4

# Holding register wire offsets (Citect address = offset + 40001).
# Every analog tag is a CDAB REAL occupying 2 registers.
REG_LEVEL = 10       # 40011 SB_DrumLevel (REAL CDAB, 2 registers)
REG_PRESSURE = 12    # 40013 SB_SteamPressure (REAL CDAB, 2 registers)
REG_TEMP = 14        # 40015 SB_SteamTemp (REAL CDAB, 2 registers)
REG_FLOW = 16        # 40017 SB_SteamFlow (REAL CDAB, 2 registers)
REG_SETPOINT = 18    # 40019 SB_PressureSetpoint (REAL CDAB, 2 registers)
REG_COUNT = 20       # regs 0..19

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
PRESSURE_MIN, PRESSURE_MAX = 0.0, 20.0
TEMP_MIN, TEMP_MAX = 100.0, 450.0
FLOW_MIN, FLOW_MAX = 0.0, 50.0
SETPOINT_MIN, SETPOINT_MAX = 0.0, 20.0
PRESSURE_IDLE_TARGET = 2.4
PRESSURE_ALARM_THRESHOLD = 15.0
LEVEL_RUN_TARGET = 68.0
LEVEL_IDLE_TARGET = 32.0

STATE_STANDBY = {
    "burner": False, "feedpump": False, "steamvalve": False, "alarm": False,
    "level": 32.0, "pressure": 2.4, "temp": 128.0, "flow": 0.0, "setpoint": 12.0,
}
STATE_FIRING = {
    "burner": True, "feedpump": True, "steamvalve": True, "alarm": True,
    "level": 76.5, "pressure": 16.8, "temp": 362.5, "flow": 38.4, "setpoint": 14.5,
}
_FLOAT_LIMITS = {
    REG_LEVEL: (LEVEL_MIN, LEVEL_MAX, "level"),
    REG_PRESSURE: (PRESSURE_MIN, PRESSURE_MAX, "pressure"),
    REG_TEMP: (TEMP_MIN, TEMP_MAX, "temp"),
    REG_FLOW: (FLOW_MIN, FLOW_MAX, "flow"),
    REG_SETPOINT: (SETPOINT_MIN, SETPOINT_MAX, "setpoint"),
}
_COIL_KEYS = {
    COIL_BURNER: "burner", COIL_FEEDPUMP: "feedpump",
    COIL_STEAMVALVE: "steamvalve", COIL_ALARM: "alarm",
}


def encode_pair_cdab(value):
    """REAL -> two holding registers, CDAB (low word first) order."""
    hi, lo = struct.unpack(">HH", struct.pack(">f", float(value)))
    return lo, hi


def decode_pair_cdab(reg_lo, reg_hi):
    """Two CDAB holding registers -> REAL (inverse of encode_pair_cdab)."""
    return struct.unpack(">f", struct.pack(">HH", reg_hi & 0xFFFF, reg_lo & 0xFFFF))[0]


class BoilerProcess:
    """Thread-safe steam boiler process model plus raw Modbus image."""

    def __init__(self, scripted=False, scenario="standby"):
        self._lock = threading.Lock()
        self._stc = scripted
        seed = STATE_FIRING if scenario == "firing" else STATE_STANDBY
        self._burner = bool(seed["burner"])
        self._feedpump = bool(seed["feedpump"])
        self._steamvalve = bool(seed["steamvalve"])
        self._alarm = bool(seed["alarm"])
        self._level = float(seed["level"])
        self._pressure = float(seed["pressure"])
        self._temp = float(seed["temp"])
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
            # Steam pressure: burner drives toward setpoint + 2.5 bar;
            # an open steam valve bleeds ~2 bar; cold boiler settles at
            # the standby pressure. First-order lag.
            if self._burner:
                pressure_target = self._setpoint + 2.5
                if self._steamvalve:
                    pressure_target -= 2.0
            else:
                pressure_target = PRESSURE_IDLE_TARGET
            pressure_target = max(PRESSURE_MIN, min(PRESSURE_MAX, pressure_target))
            self._pressure += (pressure_target - self._pressure) * 0.05
            self._pressure = max(PRESSURE_MIN, min(PRESSURE_MAX, self._pressure))
            # Steam temperature follows saturation pressure (with a
            # gentle wobble), floored at the 100 C instrument minimum.
            temp_target = 90.0 + self._pressure * 16.1
            wobble = 0.4 * math.sin(self._tick_count * 0.09)
            self._temp += (temp_target - self._temp) * 0.04 + wobble * 0.05
            self._temp = max(TEMP_MIN, min(TEMP_MAX, self._temp))
            # Drum level: feed pump fills toward its heel band, a
            # firing boiler without feed drains, cold drum holds.
            if self._feedpump:
                level_target = LEVEL_RUN_TARGET
            elif self._burner:
                level_target = 24.0
            else:
                level_target = LEVEL_IDLE_TARGET
            self._level += (level_target - self._level) * 0.05
            self._level = max(LEVEL_MIN, min(LEVEL_MAX, self._level))
            # Steam flow needs burner fire, an open valve and pressure.
            if self._burner and self._steamvalve and self._pressure > 4.0:
                flow_target = min(FLOW_MAX, self._pressure * 2.3)
            else:
                flow_target = 0.0
            self._flow += (flow_target - self._flow) * 0.06
            self._flow = max(FLOW_MIN, min(FLOW_MAX, self._flow))
            self._flow = min(self._flow, FLOW_MAX)
            # High-pressure alarm asserts on the trip threshold only.
            self._alarm = self._pressure > PRESSURE_ALARM_THRESHOLD

    # -- snapshot ----------------------------------------------------------
    def snapshot(self):
        with self._lock:
            return {
                "burner": bool(self._burner),
                "feedpump": bool(self._feedpump),
                "steamvalve": bool(self._steamvalve),
                "alarm": bool(self._alarm),
                "level": round(self._level, 2),
                "pressure": round(self._pressure, 2),
                "temp": round(self._temp, 2),
                "flow": round(self._flow, 2),
                "setpoint": round(self._setpoint, 2),
            }

    # -- Modbus image access ----------------------------------------------
    def coil_at(self, offset):
        with self._lock:
            key = _COIL_KEYS.get(offset)
            if key is None:
                return False
            return bool(getattr(self, "_" + key))

    def set_coil(self, offset, value):
        """FC05 write: persistent operator coil state (toggle buttons)."""
        with self._lock:
            key = _COIL_KEYS.get(offset)
            if key is not None:
                setattr(self, "_" + key, bool(value))

    def _float_value_locked(self, key):
        return {
            "level": self._level, "pressure": self._pressure,
            "temp": self._temp, "flow": self._flow, "setpoint": self._setpoint,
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
            elif key == "temp":
                self._temp = decoded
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
                             daemon=True, name="boiler-client").start()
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
                     struct.pack(">HHB", addr, len(values), len(blob)) + bytes(blob))


def _check(condition, message):
    if not condition:
        raise AssertionError(message)
    print(f"  ok: {message}", flush=True)


def self_test():
    # Pure CDAB codec checks (known vectors).
    for value in (0.0, 1.5, -12.25, 32.0, 76.5, 2.4, 16.8, 128.0, 362.5,
                  38.4, 12.0, 14.5, 3.1415927):
        lo, hi = encode_pair_cdab(value)
        back = decode_pair_cdab(lo, hi)
        _check(abs(back - value) < 1e-4, f"CDAB round-trip {value} -> {back}")
    lo, hi = encode_pair_cdab(1.0)  # IEEE754 1.0 = 0x3F800000 -> CDAB regs (0x0000, 0x3F80)
    _check((lo, hi) == (0x0000, 0x3F80), f"CDAB 1.0 registers lo=0x{lo:04X} hi=0x{hi:04X}")

    process = BoilerProcess(scripted=True, scenario="standby")
    halt = threading.Event()
    listener = make_listener(HOST, 0)
    port = listener.getsockname()[1]
    threading.Thread(target=serve_loop, args=(process, listener, halt),
                     daemon=True, name="boiler-server").start()
    print(f"self-test server on {HOST}:{port}", flush=True)
    client = _Client(port)
    try:
        coils = client.read_coils(0, 4)
        _check(coils == [False, False, False, False],
               f"FC01 State1 coils (cold standby): {coils}")
        level = client.read_float_cdab(REG_LEVEL)
        pressure = client.read_float_cdab(REG_PRESSURE)
        temp = client.read_float_cdab(REG_TEMP)
        flow = client.read_float_cdab(REG_FLOW)
        setpoint = client.read_float_cdab(REG_SETPOINT)
        _check(abs(level - 32.0) < 1e-4, f"FC03/CDAB Level State1 = {level}")
        _check(abs(pressure - 2.4) < 1e-4, f"FC03/CDAB Pressure State1 = {pressure}")
        _check(abs(temp - 128.0) < 1e-4, f"FC03/CDAB Temp State1 = {temp}")
        _check(abs(flow - 0.0) < 1e-4, f"FC03/CDAB Flow State1 = {flow}")
        _check(abs(setpoint - 12.0) < 1e-4, f"FC03/CDAB Setpoint State1 = {setpoint}")

        client.write_coil(COIL_BURNER, True)
        _check(client.read_coils(COIL_BURNER, 1)[0] is True, "FC05 burner ON readback")
        client.write_coil(COIL_BURNER, False)
        _check(client.read_coils(COIL_BURNER, 1)[0] is False, "FC05 burner OFF restore")

        # Citect MODNET polls coils in 16-point blocks (live-proven):
        # reads past the last defined coil must return OFF padding.
        block = client.read_coils(0, 16)
        _check(len(block) == 16 and block[:4] == [False, False, False, False]
               and not any(block[4:]), f"FC01 16-point block padding: {block}")
        client.write_coils(0, [True, True, True, True])
        _check(client.read_coils(0, 4) == [True, True, True, True],
               "FC15 multiple-coils write-readback")
        client.write_coils(0, [False, False, False, False])

        # FC06 pair write of the setpoint CDAB halves (lo then hi).
        lo_sp, hi_sp = encode_pair_cdab(12.0)
        client.write_reg(REG_SETPOINT, lo_sp)
        client.write_reg(REG_SETPOINT + 1, hi_sp)
        _check(abs(client.read_float_cdab(REG_SETPOINT) - 12.0) < 1e-4,
                "FC06-lo/hi setpoint write-readback 12.0")

        client.write_regs(REG_LEVEL, list(encode_pair_cdab(76.5)))
        _check(abs(client.read_float_cdab(REG_LEVEL) - 76.5) < 1e-4,
                "FC16/CDAB level write-readback 76.5")
        client.write_regs(REG_PRESSURE, list(encode_pair_cdab(16.8)))
        _check(abs(client.read_float_cdab(REG_PRESSURE) - 16.8) < 1e-4,
                "FC16/CDAB pressure write-readback 16.8")
        client.write_regs(REG_TEMP, list(encode_pair_cdab(362.5)))
        _check(abs(client.read_float_cdab(REG_TEMP) - 362.5) < 1e-4,
                "FC16/CDAB temp write-readback 362.5")
        client.write_regs(REG_FLOW, list(encode_pair_cdab(38.4)))
        _check(abs(client.read_float_cdab(REG_FLOW) - 38.4) < 1e-4,
                "FC16/CDAB flow write-readback 38.4")
        client.write_regs(REG_SETPOINT, list(encode_pair_cdab(14.5)))
        _check(abs(client.read_float_cdab(REG_SETPOINT) - 14.5) < 1e-4,
                "FC16/CDAB setpoint write-readback 14.5")
    finally:
        client.close()
        halt.set()
        listener.close()
        time.sleep(0.6)  # let daemon serve threads drain before exit
    print("SELF-TEST PASS: plc_simulator.py (CDAB, FC01/03/05/06/15/16)", flush=True)
    return 0


_SCENARIO_ALIASES = {"standby": "standby", "idle": "standby", "cold": "standby",
                     "firing": "firing", "running": "firing", "active": "firing"}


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
        raise SystemExit("--scenario must be standby|firing (idle/cold, running/active aliases)")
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
    process = BoilerProcess(scripted=scripted, scenario=scenario)
    halt = threading.Event()
    if not scripted:
        threading.Thread(target=ticker, args=(process, halt), daemon=True,
                         name="boiler-ticker").start()
    listener = make_listener(HOST, PORT)
    print(f"SteamBoilerV32 simulator listening {HOST}:{PORT} unit={UNIT_ID} "
          f"mode={mode} scenario={scenario} Burner coil@{COIL_BURNER} "
          f"FeedPump coil@{COIL_FEEDPUMP} SteamValve coil@{COIL_STEAMVALVE} "
          f"Alarm coil@{COIL_ALARM} Level regs@{REG_LEVEL} "
          f"Pressure regs@{REG_PRESSURE} Temp regs@{REG_TEMP} "
          f"Flow regs@{REG_FLOW} Setpoint regs@{REG_SETPOINT} (CDAB) "
          f"initial={process.snapshot()}", flush=True)
    try:
        while True:
            conn, peer = listener.accept()
            threading.Thread(target=serve_one, args=(process, conn, peer),
                             daemon=True, name="boiler-client").start()
    except KeyboardInterrupt:
        print("interrupted; exiting", flush=True)
    finally:
        halt.set()
        listener.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
