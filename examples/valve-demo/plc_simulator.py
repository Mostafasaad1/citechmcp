"""ValveDemoLive Modbus TCP PLC simulator (fresh code for this demo).

Stdlib-only Modbus TCP server on 127.0.0.1:1503, unit id 1.
Function codes: FC1 ReadCoils, FC3 ReadHoldingRegisters,
FC5 WriteSingleCoil, FC16 WriteMultipleRegisters.

Signal map (protocol offsets as transmitted on the wire; the parenthesised
form is the 1-indexed Citect-facing address):
  * coil offset 1 (Citect 00002): BOOLEAN "ValveOpen" -- open 4 s / closed 2 s
  * holding offsets 10-11 (Citect 40011): REAL "TempC" float32 ABCD,
    slow sine 18-26 degC, refreshed every 0.25 s (UPDATE_INTERVAL_SECONDS)
  * holding offsets 12-13 (Citect 40013): REAL "FlowRate" float32 ABCD,
    follows the valve (open: varying 4-6, closed: 0), refreshed every 0.25 s

All shared state is guarded by one lock; the process simulation runs on a
background thread while each client connection is served on its own thread.
"""

import argparse
import math
import socket
import struct
import threading
import time

HOST = "127.0.0.1"
PORT = 1503
UNIT_ID = 1

COIL_VALVE_OPEN = 1          # protocol offset; Citect address 00002
REG_TEMP_C = 10              # protocol offsets 10-11; Citect address 40011
REG_FLOW_RATE = 12           # protocol offsets 12-13; Citect address 40013

VALVE_OPEN_SECONDS = 4.0
VALVE_CLOSED_SECONDS = 2.0
TEMP_PERIOD_SECONDS = 60.0   # full sine period for 18-26 degC swing
UPDATE_INTERVAL_SECONDS = 0.25


def _float32_regs(value):
    """Split a float32 into (high, low) 16-bit registers, ABCD word order."""
    high, low = struct.unpack(">HH", struct.pack(">f", float(value)))
    return high, low


class PlcState:
    """Thread-safe simulated process image."""

    def __init__(self):
        self._lock = threading.Lock()
        self._coils = {}
        self._holding = {}

    # -- simulation -----------------------------------------------------
    def refresh(self, now, manual_valve=False):
        """Recompute the process signals for monotonic time ``now``.

        In manual-valve mode (``--manual-valve``) the simulation loop does
        not drive COIL_VALVE_OPEN: FC5 writes stick until the next write,
        while TempC/FlowRate keep refreshing (FlowRate follows the current
        coil state).
        """
        cycle = VALVE_OPEN_SECONDS + VALVE_CLOSED_SECONDS
        if manual_valve:
            valve_open = self.read_coil(COIL_VALVE_OPEN)
        else:
            valve_open = (now % cycle) < VALVE_OPEN_SECONDS

        phase = 2.0 * math.pi * (now % TEMP_PERIOD_SECONDS) / TEMP_PERIOD_SECONDS
        temp_c = 22.0 + 4.0 * math.sin(phase)

        if valve_open:
            flow = 5.0 + 0.9 * math.sin(now * 1.7)
            flow = max(4.0, min(6.0, flow))
        else:
            flow = 0.0

        with self._lock:
            if not manual_valve:
                self._coils[COIL_VALVE_OPEN] = valve_open
            hi, lo = _float32_regs(temp_c)
            self._holding[REG_TEMP_C] = hi
            self._holding[REG_TEMP_C + 1] = lo
            hi, lo = _float32_regs(flow)
            self._holding[REG_FLOW_RATE] = hi
            self._holding[REG_FLOW_RATE + 1] = lo

    # -- accessors ------------------------------------------------------
    def read_coil(self, offset):
        with self._lock:
            return bool(self._coils.get(offset, False))

    def write_coil(self, offset, value):
        with self._lock:
            self._coils[offset] = bool(value)

    def read_holding(self, offset):
        with self._lock:
            return int(self._holding.get(offset, 0)) & 0xFFFF

    def write_holding(self, offset, value):
        with self._lock:
            self._holding[offset] = int(value) & 0xFFFF


def _simulation_loop(state, stop_event, manual_valve=False):
    # Background loop: refreshes COIL_VALVE_OPEN, REG_TEMP_C and
    # REG_FLOW_RATE every UPDATE_INTERVAL_SECONDS (0.25 s). With
    # --manual-valve the coil is left to FC5 writes (see PlcState.refresh).
    started = time.monotonic()
    while not stop_event.is_set():
        state.refresh(time.monotonic() - started, manual_valve=manual_valve)
        stop_event.wait(UPDATE_INTERVAL_SECONDS)


def _recv_exact(conn, count):
    data = b""
    while len(data) < count:
        chunk = conn.recv(count - len(data))
        if not chunk:
            return None
        data += chunk
    return data


def _exception_response(txn, unit, function, code):
    body = bytes([function | 0x80, code])
    return struct.pack(">HHHB", txn, 0, len(body) + 1, unit) + body


def _handle_frame(state, frame):
    """Process one MBAP frame; return the response bytes (or None to close)."""
    if len(frame) < 8:
        return None
    txn, _protocol, _length = struct.unpack(">HHH", frame[:6])
    unit = frame[6]
    function = frame[7]
    payload = frame[8:]
    stamp = time.strftime("%H:%M:%S")

    if unit != UNIT_ID:
        print(f"[{stamp}] txn={txn} fc={function} unit={unit} -> exception 0x0B", flush=True)
        return _exception_response(txn, unit, function, 0x0B)

    if function == 0x01:  # Read Coils
        if len(payload) < 4:
            return _exception_response(txn, unit, function, 0x03)
        start, quantity = struct.unpack(">HH", payload[:4])
        byte_count = (quantity + 7) // 8
        packed = bytearray(byte_count)
        for i in range(quantity):
            if state.read_coil(start + i):
                packed[i // 8] |= (1 << (i % 8))
        body = bytes([function, byte_count]) + bytes(packed)
        print(f"[{stamp}] txn={txn} FC1 start={start} qty={quantity} -> {bytes(packed).hex()}", flush=True)

    elif function == 0x03:  # Read Holding Registers
        if len(payload) < 4:
            return _exception_response(txn, unit, function, 0x03)
        start, quantity = struct.unpack(">HH", payload[:4])
        values = [state.read_holding(start + i) for i in range(quantity)]
        body = bytes([function, quantity * 2]) + b"".join(
            struct.pack(">H", v) for v in values)
        print(f"[{stamp}] txn={txn} FC3 start={start} qty={quantity} -> "
              f"{[hex(v) for v in values]}", flush=True)

    elif function == 0x05:  # Write Single Coil
        if len(payload) < 4:
            return _exception_response(txn, unit, function, 0x03)
        address, value = struct.unpack(">HH", payload[:4])
        if value not in (0x0000, 0xFF00):
            # Modbus TCP spec: FC5 value must be 0xFF00 (ON) or 0x0000 (OFF).
            print(f"[{stamp}] txn={txn} FC5 addr={address} value=0x{value:04X} -> exception 0x03", flush=True)
            return _exception_response(txn, unit, function, 0x03)
        state.write_coil(address, value == 0xFF00)
        body = bytes([function]) + payload[:4]
        print(f"[{stamp}] txn={txn} FC5 addr={address} value=0x{value:04X} (echo)", flush=True)

    elif function == 0x10:  # Write Multiple Registers (FC16)
        if len(payload) < 6:
            return _exception_response(txn, unit, function, 0x03)
        start, quantity = struct.unpack(">HH", payload[:4])
        byte_count = payload[4]
        raw = payload[5:5 + byte_count]
        for i in range(quantity):
            if 2 * i + 2 <= len(raw):
                state.write_holding(start + i, struct.unpack(">H", raw[2 * i:2 * i + 2])[0])
        body = bytes([function]) + struct.pack(">HH", start, quantity)
        print(f"[{stamp}] txn={txn} FC16 start={start} qty={quantity} "
              f"bytes={raw.hex()} (echo addr/qty)", flush=True)

    else:
        print(f"[{stamp}] txn={txn} fc={function} -> exception 0x01", flush=True)
        return _exception_response(txn, unit, function, 0x01)

    return struct.pack(">HHHB", txn, 0, len(body) + 1, unit) + body


def _serve_client(state, conn, addr):
    print(f"client connected: {addr[0]}:{addr[1]}", flush=True)
    try:
        while True:
            header = _recv_exact(conn, 7)
            if header is None:
                break
            _txn, _protocol, length = struct.unpack(">HHH", header[:6])
            rest = _recv_exact(conn, length - 1) if length > 1 else b""
            if rest is None:
                break
            response = _handle_frame(state, header + rest)
            if response is None:
                break
            conn.sendall(response)
    except (ConnectionError, OSError) as exc:
        print(f"client {addr} ended: {exc}", flush=True)
    finally:
        try:
            conn.close()
        except OSError:
            pass
        print(f"client disconnected: {addr[0]}:{addr[1]}", flush=True)


def main():
    parser = argparse.ArgumentParser(description="ValveDemoLive Modbus TCP PLC simulator")
    parser.add_argument(
        "--manual-valve", action="store_true",
        help="do not auto-cycle COIL_VALVE_OPEN; FC5 writes stick (interactive Runtime testing)")
    args = parser.parse_args()

    state = PlcState()
    stop_event = threading.Event()
    sim = threading.Thread(
        target=_simulation_loop, args=(state, stop_event, args.manual_valve),
        name="valve-process", daemon=True)
    sim.start()
    if args.manual_valve:
        print("manual-valve mode: COIL_VALVE_OPEN is driven by FC5 writes only", flush=True)

    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind((HOST, PORT))
    listener.listen(16)
    print(f"ValveDemoLive PLC simulator listening on {HOST}:{PORT} unit {UNIT_ID} "
          f"(pid via launcher; signals: ValveOpen coil@{COIL_VALVE_OPEN}, "
          f"TempC regs@{REG_TEMP_C}, FlowRate regs@{REG_FLOW_RATE})", flush=True)
    try:
        while True:
            conn, addr = listener.accept()
            worker = threading.Thread(target=_serve_client, args=(state, conn, addr),
                                      name="modbus-client", daemon=True)
            worker.start()
    except KeyboardInterrupt:
        print("interrupted; shutting down", flush=True)
    finally:
        stop_event.set()
        listener.close()


if __name__ == "__main__":
    main()
