"""PumpDemoLive PLC simulator — fresh, class-based process model.

Stdlib-only Modbus TCP server bound to 127.0.0.1:1504, unit id 1.
Implements FC1 (read coils), FC3 (read holding registers),
FC5 (write single coil) and FC16 (write multiple registers).

Signal map (wire/protocol offsets; Citect 1-indexed address in brackets):
  * coil    5       [00006]  BOOLEAN MotorRun   — ON 5 s / OFF 3 s cycle
  * holding 20-21   [40021]  REAL    LevelPct   — integrates +0.8/tick while
                                  the motor runs, -0.5/tick while it is off,
                                  clamped to [5, 95]
  * holding 22-23   [40023]  REAL    SpeedRpm   — first-order lag toward
                                  1450 rpm (motor on) or 0 rpm (motor off),
                                  rounded to one decimal place

One tick is TICK_SECONDS (0.25 s). A single lock guards the whole process
image; the simulation advances on its own thread while each accepted
socket is served on a worker thread. Every request is logged to stdout.
"""

import socket
import struct
import threading
import time

HOST = "127.0.0.1"
PORT = 1504
UNIT_ID = 1
TICK_SECONDS = 0.25

COIL_MOTOR_RUN = 5                 # Citect 00006
REG_LEVEL = 20                     # Citect 40021 (REAL, two registers)
REG_SPEED = 22                     # Citect 40023 (REAL, two registers)

MOTOR_ON_SECONDS = 5.0
MOTOR_OFF_SECONDS = 3.0
LEVEL_RISE_PER_TICK = 0.8
LEVEL_FALL_PER_TICK = 0.5
LEVEL_MIN, LEVEL_MAX = 5.0, 95.0
LEVEL_START = 50.0
SPEED_TARGET_ON = 1450.0
SPEED_LAG = 0.18                   # fraction of gap closed per tick


def encode_pair(value):
    """REAL -> two holding registers, ABCD word order."""
    return struct.unpack(">HH", struct.pack(">f", float(value)))


class PumpProcess:
    """Stateful pump/tank model plus the raw Modbus register/coil image."""

    def __init__(self):
        self._guard = threading.Lock()
        self._cycle_elapsed = 0.0
        self._motor_on = True
        self._level = LEVEL_START
        self._speed = 0.0
        self._coils = {}
        self._registers = {}

    # -- simulation ------------------------------------------------------
    def tick(self):
        """Advance the model by one TICK_SECONDS step."""
        with self._guard:
            self._cycle_elapsed += TICK_SECONDS
            cycle = MOTOR_ON_SECONDS + MOTOR_OFF_SECONDS
            if self._cycle_elapsed >= cycle:
                self._cycle_elapsed -= cycle
            self._motor_on = self._cycle_elapsed < MOTOR_ON_SECONDS

            if self._motor_on:
                self._level += LEVEL_RISE_PER_TICK
                target = SPEED_TARGET_ON
            else:
                self._level -= LEVEL_FALL_PER_TICK
                target = 0.0
            self._level = max(LEVEL_MIN, min(LEVEL_MAX, self._level))
            self._speed += (target - self._speed) * SPEED_LAG
            shown_speed = round(self._speed, 1)

            self._coils[COIL_MOTOR_RUN] = self._motor_on
            hi, lo = encode_pair(self._level)
            self._registers[REG_LEVEL], self._registers[REG_LEVEL + 1] = hi, lo
            hi, lo = encode_pair(shown_speed)
            self._registers[REG_SPEED], self._registers[REG_SPEED + 1] = hi, lo

    # -- thread-safe image access ----------------------------------------
    def coil_at(self, offset):
        with self._guard:
            return bool(self._coils.get(offset, False))

    def set_coil(self, offset, value):
        with self._guard:
            self._coils[offset] = bool(value)

    def register_at(self, offset):
        with self._guard:
            return int(self._registers.get(offset, 0)) & 0xFFFF

    def set_register(self, offset, value):
        with self._guard:
            self._registers[offset] = int(value) & 0xFFFF

    def snapshot(self):
        with self._guard:
            return {
                "motor_on": self._motor_on,
                "level_pct": round(self._level, 2),
                "speed_rpm": round(self._speed, 1),
            }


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
        return exception_frame(txn, unit, function, 0x0B)

    if function == 1:                                   # FC1 read coils
        if len(body) < 4:
            return exception_frame(txn, unit, function, 0x03)
        start, qty = struct.unpack(">HH", body[:4])
        packed = bytearray((qty + 7) // 8)
        for i in range(qty):
            if process.coil_at(start + i):
                packed[i // 8] |= 1 << (i % 8)
        print(f"{clock} txn={txn} FC1 @{start} q={qty} -> {bytes(packed).hex()} "
              f"{process.snapshot()}", flush=True)
        reply_body = bytes((function, len(packed))) + bytes(packed)

    elif function == 3:                                 # FC3 read holdings
        if len(body) < 4:
            return exception_frame(txn, unit, function, 0x03)
        start, qty = struct.unpack(">HH", body[:4])
        values = [process.register_at(start + i) for i in range(qty)]
        print(f"{clock} txn={txn} FC3 @{start} q={qty} -> "
              f"{[hex(v) for v in values]} {process.snapshot()}", flush=True)
        reply_body = bytes((function, qty * 2)) + b"".join(
            struct.pack(">H", v) for v in values)

    elif function == 5:                                 # FC5 write coil
        if len(body) < 4:
            return exception_frame(txn, unit, function, 0x03)
        addr, value = struct.unpack(">HH", body[:4])
        if value not in (0x0000, 0xFF00):
            print(f"{clock} txn={txn} FC5 @{addr} val=0x{value:04X} -> exc 0x03", flush=True)
            return exception_frame(txn, unit, function, 0x03)
        process.set_coil(addr, value == 0xFF00)
        print(f"{clock} txn={txn} FC5 @{addr} = {'ON' if value == 0xFF00 else 'OFF'}", flush=True)
        reply_body = bytes((function,)) + body[:4]

    elif function == 16:                                # FC16 write registers
        if len(body) < 6:
            return exception_frame(txn, unit, function, 0x03)
        start, qty = struct.unpack(">HH", body[:4])
        nbytes = body[4]
        blob = body[5:5 + nbytes]
        for i in range(qty):
            if 2 * i + 2 <= len(blob):
                process.set_register(start + i, struct.unpack(">H", blob[2 * i:2 * i + 2])[0])
        print(f"{clock} txn={txn} FC16 @{start} q={qty} bytes={blob.hex()}", flush=True)
        reply_body = bytes((function,)) + struct.pack(">HH", start, qty)

    else:
        print(f"{clock} txn={txn} fc={function} -> exc 0x01", flush=True)
        return exception_frame(txn, unit, function, 0x01)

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


def main():
    process = PumpProcess()
    halt = threading.Event()
    threading.Thread(target=ticker, args=(process, halt), daemon=True,
                     name="pump-ticker").start()

    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind((HOST, PORT))
    listener.listen(16)
    print(f"PumpDemoLive simulator listening {HOST}:{PORT} unit={UNIT_ID} "
          f"MotorRun coil@{COIL_MOTOR_RUN} LevelPct regs@{REG_LEVEL} "
          f"SpeedRpm regs@{REG_SPEED}", flush=True)
    try:
        while True:
            conn, peer = listener.accept()
            threading.Thread(target=serve_one, args=(process, conn, peer),
                             daemon=True, name="pump-client").start()
    except KeyboardInterrupt:
        print("interrupted; exiting", flush=True)
    finally:
        halt.set()
        listener.close()


if __name__ == "__main__":
    main()
