#!/usr/bin/env python3
"""ReactorAnimV31 PLC simulator: Modbus TCP reactor PLC.

Stdlib-only Modbus TCP server on 127.0.0.1:1510, Unit ID 1. Implements
FC01 (Read Coils), FC03 (Read Holding Registers), FC05 (Write Single
Coil), FC06 (Write Single Register), FC15 (Write Multiple Coils) and
FC16 (Write Multiple Registers), with proper Modbus exception
responses for unsupported functions, wrong unit id and out-of-range
addresses. FC01 reads past the last defined coil return OFF padding
(Citect MODNET polls coils in fixed 16-point blocks regardless of how
many DIGITAL tags are configured - live-proven run 4: FC01 @0 q=16). One 250 ms tick
advances the process model in live mode; one lock guards the whole
process image; the ticker runs on its own thread and each accepted
socket is served on a worker thread. Never binds port 1504 (the
unrelated pump simulator) or 1508 (CoolingLoopV3).

Signal map (wire offsets; Citect MODNET 1-indexed address in brackets):
  coil 0      [00001] DIGITAL R101_FeedPump_Run     - feed pump run
  coil 1      [00002] DIGITAL R101_InletValve_Open   - inlet valve open
  coil 2      [00003] DIGITAL R101_Agitator_Run      - agitator run
  reg  0      [40001] INT     R101_Mode_Code         - 0 = IDLE, 1 = ACTIVE
  reg  2      [40003] INT     R101_Setpoint_Pct      - 0..100, slider-writable
  regs 10-11  [40011] REAL    R101_Level_Pct         - 0.0..100.0, CDAB float
  regs 12-13  [40013] REAL    R101_Temp_C            - 0.0..120.0, CDAB float

Float word order is MODNET-native CDAB (the proven Citect 2018 R2
MODNET format): struct '>f' bytes [A,B,C,D] are sent as register pair
(C,D),(A,B) - low word first. Drivers reading the REAL tags must use
CDAB word order.

Modes:
  --mode live      (default) Smooth first-order physics loop: with the
                   feed pump and inlet valve on, level ramps toward the
                   setpoint; with the agitator on, temperature warms
                   toward 95 C (cools toward 30 C when off); with the
                   pump/valve off, level drains toward 15%. FC05 writes
                   set the coil state persistently (operator toggles);
                   FC06 writes the setpoint (slider) directly.
  --mode scripted  No physics: the process image holds exactly what
                   Modbus writes put there. --scenario idle seeds
                   State 1 (Pump=0, Valve=0, Agitator=0, Mode=0,
                   Setpoint=50, Level=18.0, Temp=28.5); --scenario
                   active seeds State 2 (Pump=1, Valve=1, Agitator=1,
                   Mode=1, Setpoint=85, Level=84.0, Temp=86.5). The
                   driver flips State 1 -> State 2 via FC05/FC06/FC16
                   writes for deterministic screenshot verification.

Usage:
  python plc_simulator.py                        live physics on 1510
  python plc_simulator.py --mode scripted        State 1 held on 1510
  python plc_simulator.py --mode scripted --scenario active
  python plc_simulator.py --self-test            ephemeral checks, exit
"""

import math
import socket
import struct
import sys
import threading
import time

HOST = "127.0.0.1"
PORT = 1510
UNIT_ID = 1
TICK_SECONDS = 0.25

# Coil wire offsets (Citect address = offset + 1, zero-padded: 00001..)
COIL_PUMP = 0      # 00001 R101_FeedPump_Run
COIL_VALVE = 1     # 00002 R101_InletValve_Open
COIL_AGITATOR = 2  # 00003 R101_Agitator_Run
COIL_COUNT = 3

# Holding register wire offsets (Citect address = offset + 40001)
REG_MODE = 0       # 40001 R101_Mode_Code (INT, 1 register)
REG_SETPOINT = 2   # 40003 R101_Setpoint_Pct (INT, 1 register)
REG_LEVEL = 10     # 40011 R101_Level_Pct (REAL CDAB, 2 registers)
REG_TEMP = 12      # 40013 R101_Temp_C (REAL CDAB, 2 registers)
REG_COUNT = 14     # regs 0..13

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
TEMP_MIN, TEMP_MAX = 0.0, 120.0
LEVEL_DRAIN_TARGET = 15.0
TEMP_WARM_TARGET = 95.0
TEMP_COOL_TARGET = 30.0

STATE_IDLE = {
    "pump": False, "valve": False, "agitator": False,
    "mode": 0, "setpoint": 50, "level": 18.0, "temp": 28.5,
}
STATE_ACTIVE = {
    "pump": True, "valve": True, "agitator": True,
    "mode": 1, "setpoint": 85, "level": 84.0, "temp": 86.5,
}


def encode_pair_cdab(value):
    """REAL -> two holding registers, CDAB (low word first) order."""
    hi, lo = struct.unpack(">HH", struct.pack(">f", float(value)))
    return lo, hi


def decode_pair_cdab(reg_lo, reg_hi):
    """Two CDAB holding registers -> REAL (inverse of encode_pair_cdab)."""
    return struct.unpack(">f", struct.pack(">HH", reg_hi & 0xFFFF, reg_lo & 0xFFFF))[0]


def _to_signed16(value):
    value = int(value) & 0xFFFF
    return value - 0x10000 if value & 0x8000 else value


class ReactorProcess:
    """Thread-safe reactor process model plus raw Modbus image."""

    def __init__(self, scripted=False, scenario="idle"):
        self._lock = threading.Lock()
        self._stc = scripted
        seed = STATE_ACTIVE if scenario == "active" else STATE_IDLE
        self._pump = bool(seed["pump"])
        self._valve = bool(seed["valve"])
        self._agitator = bool(seed["agitator"])
        self._mode = int(seed["mode"])
        self._setpoint = int(seed["setpoint"])
        self._level = float(seed["level"])
        self._temp = float(seed["temp"])
        self._tick_count = 0
        self._raw_regs = {}  # FC16/FC06-written shadow regs (gaps 1, 3..9)

    # -- simulation (live mode only; scripted tick is a no-op) -------------
    def tick(self):
        with self._lock:
            if self._stc:
                return
            self._tick_count += 1
            # Level: fills toward setpoint with pump+valve on, drains to
            # the heel level when starved. First-order lag + tiny wobble.
            if self._pump and self._valve:
                level_target = float(self._setpoint)
            else:
                level_target = LEVEL_DRAIN_TARGET
            wobble = 0.15 * math.sin(self._tick_count * 0.09)
            self._level += (level_target - self._level) * 0.06 + wobble * 0.03
            self._level = max(LEVEL_MIN, min(LEVEL_MAX, self._level))
            # Temperature: warms under agitation (reaction), cools when idle.
            temp_target = TEMP_WARM_TARGET if self._agitator else TEMP_COOL_TARGET
            self._temp += (temp_target - self._temp) * 0.03
            self._temp = max(TEMP_MIN, min(TEMP_MAX, self._temp))
            # Mode code mirrors the run permissive in live mode.
            self._mode = 1 if (self._pump and self._valve and self._agitator) else 0

    # -- snapshot ----------------------------------------------------------
    def snapshot(self):
        with self._lock:
            return {
                "pump": bool(self._pump),
                "valve": bool(self._valve),
                "agitator": bool(self._agitator),
                "mode": int(self._mode),
                "setpoint": int(self._setpoint),
                "level": round(self._level, 2),
                "temp": round(self._temp, 2),
            }

    # -- Modbus image access ----------------------------------------------
    def coil_at(self, offset):
        with self._lock:
            if offset == COIL_PUMP:
                return bool(self._pump)
            if offset == COIL_VALVE:
                return bool(self._valve)
            if offset == COIL_AGITATOR:
                return bool(self._agitator)
            return False

    def set_coil(self, offset, value):
        """FC05 write: persistent operator coil state (toggle buttons)."""
        with self._lock:
            if offset == COIL_PUMP:
                self._pump = bool(value)
            elif offset == COIL_VALVE:
                self._valve = bool(value)
            elif offset == COIL_AGITATOR:
                self._agitator = bool(value)

    def register_at(self, offset):
        with self._lock:
            if offset in self._raw_regs:
                return int(self._raw_regs[offset]) & 0xFFFF
            if offset == REG_MODE:
                return int(self._mode) & 0xFFFF
            if offset == REG_SETPOINT:
                return int(self._setpoint) & 0xFFFF
            values = {
                REG_LEVEL: round(self._level, 2),
                REG_TEMP: round(self._temp, 2),
            }
            for start, value in values.items():
                lo, hi = encode_pair_cdab(value)
                if offset == start:
                    return lo
                if offset == start + 1:
                    return hi
            return 0

    def set_register(self, offset, value):
        """FC06/FC16 write. Mode/setpoint/floats land in the process
        model; gap registers land in the raw shadow image."""
        with self._lock:
            value16 = int(value) & 0xFFFF
            if offset == REG_MODE:
                self._mode = _to_signed16(value16)
            elif offset == REG_SETPOINT:
                self._setpoint = max(0, min(100, _to_signed16(value16)))
            elif offset in (REG_LEVEL, REG_LEVEL + 1, REG_TEMP, REG_TEMP + 1):
                self._raw_regs[offset] = value16
                self._apply_float_pair_locked()
            else:
                self._raw_regs[offset] = value16

    def _apply_float_pair_locked(self):
        """Fold a fully written CDAB pair back into the float model."""
        for start in (REG_LEVEL, REG_TEMP):
            if start in self._raw_regs and start + 1 in self._raw_regs:
                decoded = decode_pair_cdab(
                    self._raw_regs[start], self._raw_regs[start + 1])
                if start == REG_LEVEL:
                    self._level = max(LEVEL_MIN, min(LEVEL_MAX, decoded))
                else:
                    self._temp = max(TEMP_MIN, min(TEMP_MAX, decoded))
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
                             daemon=True, name="reactor-client").start()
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
    for value in (0.0, 1.5, -12.25, 18.0, 84.0, 86.5, 3.1415927):
        lo, hi = encode_pair_cdab(value)
        back = decode_pair_cdab(lo, hi)
        _check(abs(back - value) < 1e-5, f"CDAB round-trip {value} -> {back}")
    lo, hi = encode_pair_cdab(1.0)  # IEEE754 1.0 = 0x3F800000 -> CDAB regs (0x0000, 0x3F80)
    _check((lo, hi) == (0x0000, 0x3F80), f"CDAB 1.0 registers lo=0x{lo:04X} hi=0x{hi:04X}")

    process = ReactorProcess(scripted=True, scenario="idle")
    halt = threading.Event()
    listener = make_listener(HOST, 0)
    port = listener.getsockname()[1]
    threading.Thread(target=serve_loop, args=(process, listener, halt),
                     daemon=True, name="reactor-server").start()
    print(f"self-test server on {HOST}:{port}", flush=True)
    client = _Client(port)
    try:
        coils = client.read_coils(0, 3)
        _check(coils == [False, False, False], f"FC01 State1 coils all OFF: {coils}")
        _check(client.read_regs(REG_MODE, 1)[0] == 0, "FC03 Mode_Code State1 = 0")
        _check(client.read_regs(REG_SETPOINT, 1)[0] == 50, "FC03 Setpoint State1 = 50")
        level = client.read_float_cdab(REG_LEVEL)
        temp = client.read_float_cdab(REG_TEMP)
        _check(abs(level - 18.0) < 1e-4, f"FC03/CDAB Level State1 = {level}")
        _check(abs(temp - 28.5) < 1e-4, f"FC03/CDAB Temp State1 = {temp}")

        client.write_coil(COIL_PUMP, True)
        _check(client.read_coils(COIL_PUMP, 1)[0] is True, "FC05 pump ON readback")
        client.write_coil(COIL_PUMP, False)
        _check(client.read_coils(COIL_PUMP, 1)[0] is False, "FC05 pump OFF restore")

        # Citect MODNET polls coils in 16-point blocks (live run 4):
        # reads past the last defined coil must return OFF padding.
        block = client.read_coils(0, 16)
        _check(len(block) == 16 and block[:3] == [False, False, False]
               and not any(block[3:]), f"FC01 16-point block padding: {block}")
        client.write_coils(0, [True, True, False])
        _check(client.read_coils(0, 3) == [True, True, False],
               "FC15 multiple-coils write-readback")
        client.write_coils(0, [False, False, False])

        client.write_reg(REG_SETPOINT, 85)
        _check(client.read_regs(REG_SETPOINT, 1)[0] == 85, "FC06 setpoint write-readback 85")
        client.write_reg(REG_MODE, 1)
        _check(client.read_regs(REG_MODE, 1)[0] == 1, "FC06 mode write-readback 1")

        probe = encode_pair_cdab(84.0)
        client.write_regs(REG_LEVEL, list(probe))
        readback = client.read_float_cdab(REG_LEVEL)
        _check(abs(readback - 84.0) < 1e-4, f"FC16/CDAB level write-readback {readback}")
        probe = encode_pair_cdab(86.5)
        client.write_regs(REG_TEMP, list(probe))
        readback = client.read_float_cdab(REG_TEMP)
        _check(abs(readback - 86.5) < 1e-4, f"FC16/CDAB temp write-readback {readback}")
    finally:
        client.close()
        halt.set()
        listener.close()
        time.sleep(0.6)  # let daemon serve threads drain before exit
    print("SELF-TEST PASS: plc_simulator.py (CDAB, FC01/03/05/06/15/16)", flush=True)
    return 0


def _parse_args(argv):
    mode = "live"
    scenario = "idle"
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
    if scenario not in ("idle", "active"):
        raise SystemExit(f"--scenario must be idle|active, got {scenario!r}")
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
    process = ReactorProcess(scripted=scripted, scenario=scenario)
    halt = threading.Event()
    if not scripted:
        threading.Thread(target=ticker, args=(process, halt), daemon=True,
                         name="reactor-ticker").start()
    listener = make_listener(HOST, PORT)
    print(f"ReactorAnimV31 simulator listening {HOST}:{PORT} unit={UNIT_ID} "
          f"mode={mode} scenario={scenario} Pump coil@{COIL_PUMP} "
          f"Valve coil@{COIL_VALVE} Agitator coil@{COIL_AGITATOR} "
          f"Mode reg@{REG_MODE} Setpoint reg@{REG_SETPOINT} "
          f"Level regs@{REG_LEVEL} Temp regs@{REG_TEMP} (CDAB) "
          f"initial={process.snapshot()}", flush=True)
    try:
        while True:
            conn, peer = listener.accept()
            threading.Thread(target=serve_one, args=(process, conn, peer),
                             daemon=True, name="reactor-client").start()
    except KeyboardInterrupt:
        print("interrupted; exiting", flush=True)
    finally:
        halt.set()
        listener.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
