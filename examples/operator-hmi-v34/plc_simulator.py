#!/usr/bin/env python3
"""OperatorHmiV34 PLC simulator: Modbus TCP condensate & feedwater PLC.

Stdlib-only Modbus TCP server on 127.0.0.1:1516, Unit ID 1. Implements
FC01 (Read Coils), FC03 (Read Holding Registers), FC05 (Write Single
Coil), FC06 (Write Single Register), FC15 (Write Multiple Coils) and
FC16 (Write Multiple Registers), with proper Modbus exception
responses for unsupported functions, wrong unit id and out-of-range
addresses. FC01 reads past the last defined coil return OFF padding
(Citect MODNET polls coils in fixed 16-point blocks regardless of how
many DIGITAL tags are configured). One 250 ms tick advances the
process model in live mode; one lock guards the whole process image.

Never binds port 1504 (the unrelated user pump simulator).

Signal map (wire offsets; Citect MODNET 1-indexed address in brackets):
  coil 0      [00001] DIGITAL V34_PumpRun    - feedwater pump P-101 running (actual)
  coil 1      [00002] DIGITAL V34_Alarm      - high header pressure alarm (P1)
  coil 2      [00003] DIGITAL V34_PumpCmd    - pump commanded state (Start/Stop Cicode)
  regs 10-11  [40011] REAL    V34_Level      - condensate tank level 0..100 %, CDAB float
  regs 12-13  [40013] REAL    V34_Pressure   - header pressure 0..100 bar, CDAB float
  regs 14-15  [40015] REAL    V34_Setpoint   - header pressure setpoint 0..100 bar, CDAB float

Float word order is MODNET-native CDAB (the proven Citect 2018 R2
MODNET format): struct '>f' bytes [A,B,C,D] are sent as register pair
(C,D),(A,B) - low word first.

Modes:
  --mode live      (default) Smooth first-order physics loop: pump
                   running drives pressure toward 86 and level toward
                   76.5 (%); stopped settles at pressure 42 / level
                   38. The high-pressure alarm asserts above 80.
  --mode scripted  No physics: the process image holds exactly what
                   Modbus writes put there. --scenario standby seeds
                   State 1 (Quiet Normal: Pump=0, Cmd=0, Alarm=0,
                   Level=38.0, Pressure=42.0, Setpoint=50.0);
                   --scenario running seeds State 2 (Active Run +
                   High Alarm: Pump=1, Cmd=1, Alarm=1, Level=76.5,
                   Pressure=86.0, Setpoint=50.0). The driver flips
                   State 1 -> State 2 via FC05/FC16 writes.

Usage:
  python plc_simulator.py                        live physics on 1516
  python plc_simulator.py --mode scripted        State 1 held on 1516
  python plc_simulator.py --mode scripted --scenario running
  python plc_simulator.py --self-test            ephemeral checks, exit 0 iff PASS
"""

import socket
import struct
import sys
import threading
import time

HOST = "127.0.0.1"
PORT = 1516
UNIT_ID = 1
TICK_SECONDS = 0.25

COIL_PUMP = 0        # 00001 V34_PumpRun
COIL_ALARM = 1       # 00002 V34_Alarm
COIL_CMD = 2         # 00003 V34_PumpCmd
COIL_COUNT = 3

REG_LEVEL = 10       # 40011 V34_Level (REAL CDAB, 2 registers)
REG_PRESSURE = 12    # 40013 V34_Pressure (REAL CDAB, 2 registers)
REG_SETPOINT = 14    # 40015 V34_Setpoint (REAL CDAB, 2 registers)
REG_COUNT = 16       # regs 0..15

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

ANALOG_MIN, ANALOG_MAX = 0.0, 100.0
ALARM_THRESHOLD = 80.0

STATE_STANDBY = {
    "pump": False, "alarm": False, "cmd": False,
    "level": 38.0, "pressure": 42.0, "setpoint": 50.0,
}
STATE_RUNNING = {
    "pump": True, "alarm": True, "cmd": True,
    "level": 76.5, "pressure": 86.0, "setpoint": 50.0,
}
_FLOAT_LIMITS = {
    REG_LEVEL: ("level",),
    REG_PRESSURE: ("pressure",),
    REG_SETPOINT: ("setpoint",),
}
_COIL_KEYS = {COIL_PUMP: "pump", COIL_ALARM: "alarm", COIL_CMD: "cmd"}


def encode_pair_cdab(value):
    """REAL -> two holding registers, CDAB (low word first) order."""
    hi, lo = struct.unpack(">HH", struct.pack(">f", float(value)))
    return lo, hi


def decode_pair_cdab(reg_lo, reg_hi):
    """Two CDAB holding registers -> REAL (inverse of encode_pair_cdab)."""
    return struct.unpack(">f", struct.pack(">HH", reg_hi & 0xFFFF, reg_lo & 0xFFFF))[0]


class OperatorProcess:
    """Thread-safe OperatorHmiV34 process model plus raw Modbus image."""

    def __init__(self, scripted=False, scenario="standby"):
        self._lock = threading.Lock()
        self._stc = scripted
        seed = STATE_RUNNING if scenario == "running" else STATE_STANDBY
        self._pump = bool(seed["pump"])
        self._alarm = bool(seed["alarm"])
        self._cmd = bool(seed["cmd"])
        self._level = float(seed["level"])
        self._pressure = float(seed["pressure"])
        self._setpoint = float(seed["setpoint"])
        self._raw_regs = {}

    def tick(self):
        with self._lock:
            if self._stc:
                return
            pressure_target = 86.0 if self._pump else 42.0
            level_target = 76.5 if self._pump else 38.0
            self._pressure += (pressure_target - self._pressure) * 0.05
            self._level += (level_target - self._level) * 0.04
            self._pressure = max(ANALOG_MIN, min(ANALOG_MAX, self._pressure))
            self._level = max(ANALOG_MIN, min(ANALOG_MAX, self._level))
            self._alarm = self._pressure > ALARM_THRESHOLD

    def snapshot(self):
        with self._lock:
            return {
                "pump": bool(self._pump), "alarm": bool(self._alarm),
                "cmd": bool(self._cmd),
                "level": round(self._level, 2),
                "pressure": round(self._pressure, 2),
                "setpoint": round(self._setpoint, 2),
            }

    def coil_at(self, offset):
        with self._lock:
            key = _COIL_KEYS.get(offset)
            return bool(getattr(self, "_" + key)) if key else False

    def set_coil(self, offset, value):
        with self._lock:
            key = _COIL_KEYS.get(offset)
            if key is not None:
                setattr(self, "_" + key, bool(value))

    def _float_value_locked(self, key):
        return {"level": self._level, "pressure": self._pressure,
                "setpoint": self._setpoint}[key]

    def register_at(self, offset):
        with self._lock:
            if offset in self._raw_regs:
                return int(self._raw_regs[offset]) & 0xFFFF
            for start, (key,) in _FLOAT_LIMITS.items():
                if offset in (start, start + 1):
                    lo_r, hi_r = encode_pair_cdab(self._float_value_locked(key))
                    return lo_r if offset == start else hi_r
            return 0

    def set_register(self, offset, value):
        with self._lock:
            value16 = int(value) & 0xFFFF
            self._raw_regs[offset] = value16
            if offset in _FLOAT_LIMITS or (offset - 1) in _FLOAT_LIMITS:
                self._apply_float_pair_locked(
                    offset if offset in _FLOAT_LIMITS else offset - 1)

    def _apply_float_pair_locked(self, start):
        if start in self._raw_regs and start + 1 in self._raw_regs:
            (key,) = _FLOAT_LIMITS[start]
            decoded = decode_pair_cdab(
                self._raw_regs[start], self._raw_regs[start + 1])
            decoded = max(ANALOG_MIN, min(ANALOG_MAX, decoded))
            setattr(self, "_" + key, decoded)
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
    if len(frame) < 8:
        return None
    txn = struct.unpack(">H", frame[0:2])[0]
    unit, function = frame[6], frame[7]
    body = frame[8:]

    if unit != UNIT_ID:
        return exception_frame(txn, unit, function, EX_GATEWAY_TARGET_FAILED_TO_RESPOND)

    if function == FC_READ_COILS:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        if qty == 0 or qty > 2000:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        if start >= COIL_COUNT:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        packed = bytearray((qty + 7) // 8)
        for i in range(qty):
            if start + i < COIL_COUNT and process.coil_at(start + i):
                packed[i // 8] |= 1 << (i % 8)
        reply_body = bytes((function, len(packed))) + bytes(packed)

    elif function == FC_READ_HOLDING:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        if qty == 0 or start + qty > REG_COUNT:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        values = [process.register_at(start + i) for i in range(qty)]
        reply_body = bytes((function, qty * 2)) + b"".join(
            struct.pack(">H", v) for v in values)

    elif function == FC_WRITE_SINGLE_COIL:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        addr, value = struct.unpack(">HH", body[:4])
        if addr >= COIL_COUNT:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        if value not in (0x0000, 0xFF00):
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        process.set_coil(addr, value == 0xFF00)
        reply_body = bytes((function,)) + body[:4]

    elif function == FC_WRITE_MULTIPLE_COILS:
        if len(body) < 6:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        nbytes = body[4]
        if qty == 0 or qty > 1968 or nbytes != (qty + 7) // 8 or len(body) < 5 + nbytes:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        blob = body[5:5 + nbytes]
        for i in range(qty):
            if start + i < COIL_COUNT:
                process.set_coil(start + i, bool((blob[i // 8] >> (i % 8)) & 1))
        reply_body = bytes((function,)) + struct.pack(">HH", start, qty)

    elif function == FC_WRITE_SINGLE_REG:
        if len(body) < 4:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        addr, value = struct.unpack(">HH", body[:4])
        if addr >= REG_COUNT:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        process.set_register(addr, value)
        reply_body = bytes((function,)) + body[:4]

    elif function == FC_WRITE_MULTIPLE_REGS:
        if len(body) < 6:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_VALUE)
        start, qty = struct.unpack(">HH", body[:4])
        nbytes = body[4]
        if start + qty > REG_COUNT or nbytes != qty * 2:
            return exception_frame(txn, unit, function, EX_ILLEGAL_DATA_ADDRESS)
        blob = body[5:5 + nbytes]
        for i in range(qty):
            process.set_register(start + i, struct.unpack(">H", blob[2 * i:2 * i + 2])[0])
        reply_body = bytes((function,)) + struct.pack(">HH", start, qty)

    else:
        return exception_frame(txn, unit, function, EX_ILLEGAL_FUNCTION)

    return struct.pack(">HHHB", txn, 0, len(reply_body) + 1, unit) + reply_body


def serve_one(process, conn, peer):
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
    except (ConnectionError, OSError):
        pass
    finally:
        conn.close()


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
                             daemon=True, name="operator-client").start()
    except OSError:
        pass
    finally:
        listener.close()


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
    for value in (0.0, 1.5, -12.25, 38.0, 42.0, 50.0, 76.5, 86.0, 3.1415927):
        lo, hi = encode_pair_cdab(value)
        back = decode_pair_cdab(lo, hi)
        _check(abs(back - value) < 1e-4, f"CDAB round-trip {value} -> {back}")
    lo, hi = encode_pair_cdab(1.0)
    _check((lo, hi) == (0x0000, 0x3F80), f"CDAB 1.0 registers lo=0x{lo:04X} hi=0x{hi:04X}")

    process = OperatorProcess(scripted=True, scenario="standby")
    halt = threading.Event()
    listener = make_listener(HOST, 0)
    port = listener.getsockname()[1]
    threading.Thread(target=serve_loop, args=(process, listener, halt),
                     daemon=True, name="operator-server").start()
    print(f"self-test server on {HOST}:{port}", flush=True)
    client = _Client(port)
    try:
        coils = client.read_coils(0, 3)
        _check(coils == [False, False, False], f"FC01 State1 coils (quiet normal): {coils}")
        level = client.read_float_cdab(REG_LEVEL)
        pressure = client.read_float_cdab(REG_PRESSURE)
        setpoint = client.read_float_cdab(REG_SETPOINT)
        _check(abs(level - 38.0) < 1e-4, f"FC03/CDAB Level State1 = {level}")
        _check(abs(pressure - 42.0) < 1e-4, f"FC03/CDAB Pressure State1 = {pressure}")
        _check(abs(setpoint - 50.0) < 1e-4, f"FC03/CDAB Setpoint State1 = {setpoint}")

        client.write_coil(COIL_PUMP, True)
        _check(client.read_coils(COIL_PUMP, 1)[0] is True, "FC05 pump ON readback")
        client.write_coil(COIL_PUMP, False)
        _check(client.read_coils(COIL_PUMP, 1)[0] is False, "FC05 pump OFF restore")

        block = client.read_coils(0, 16)
        _check(len(block) == 16 and block[:3] == [False, False, False]
               and not any(block[3:]), f"FC01 16-point block padding: {block}")
        client.write_coils(0, [True, True, True])
        _check(client.read_coils(0, 3) == [True, True, True],
               "FC15 multiple-coils write-readback")
        client.write_coils(0, [False, False, False])

        client.write_regs(REG_LEVEL, list(encode_pair_cdab(76.5)))
        _check(abs(client.read_float_cdab(REG_LEVEL) - 76.5) < 1e-4,
               "FC16/CDAB level write-readback 76.5")
        client.write_regs(REG_PRESSURE, list(encode_pair_cdab(86.0)))
        _check(abs(client.read_float_cdab(REG_PRESSURE) - 86.0) < 1e-4,
               "FC16/CDAB pressure write-readback 86.0")
        client.write_regs(REG_SETPOINT, list(encode_pair_cdab(50.0)))
        _check(abs(client.read_float_cdab(REG_SETPOINT) - 50.0) < 1e-4,
               "FC16/CDAB setpoint write-readback 50.0")
    finally:
        client.close()
        halt.set()
        listener.close()
        time.sleep(0.6)
    print("SELF-TEST PASS: plc_simulator.py (CDAB, FC01/03/05/06/15/16)", flush=True)
    return 0


_SCENARIO_ALIASES = {"standby": "standby", "normal": "standby", "quiet": "standby",
                     "idle": "standby", "running": "running", "active": "running",
                     "alarm": "running"}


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
        raise SystemExit("--scenario must be standby|running (normal/quiet/idle, active/alarm aliases)")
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
    process = OperatorProcess(scripted=scripted, scenario=scenario)
    halt = threading.Event()
    if not scripted:
        threading.Thread(target=ticker, args=(process, halt), daemon=True,
                         name="operator-ticker").start()
    listener = make_listener(HOST, PORT)
    print(f"OperatorHmiV34 simulator listening {HOST}:{PORT} unit={UNIT_ID} "
          f"mode={mode} scenario={scenario} Pump coil@{COIL_PUMP} "
          f"Alarm coil@{COIL_ALARM} Cmd coil@{COIL_CMD} "
          f"Level regs@{REG_LEVEL} Pressure regs@{REG_PRESSURE} "
          f"Setpoint regs@{REG_SETPOINT} (CDAB) initial={process.snapshot()}", flush=True)
    try:
        while True:
            conn, peer = listener.accept()
            threading.Thread(target=serve_one, args=(process, conn, peer),
                             daemon=True, name="operator-client").start()
    except KeyboardInterrupt:
        print("interrupted; exiting", flush=True)
    finally:
        halt.set()
        listener.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
