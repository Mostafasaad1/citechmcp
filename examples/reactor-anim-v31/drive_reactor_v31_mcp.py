#!/usr/bin/env python3
"""ReactorAnimV31 driver — build a live V3.1 animated SCADA showcase
through CitechMCP only, then prove it in the real Runtime.

Builds the REAL Citect SCADA project ``ReactorAnimV31`` in the real
workstation User root
(``D:\\ProgramData\\AVEVA\\Citect SCADA 2018 R2\\User\\ReactorAnimV31``)
exclusively through newline-delimited JSON-RPC (MCP over stdio) calls to
the built ``CitechMcp.Server.exe`` fresh from
``dotnet build CitechMcp.sln -p:Platform=x86``. Nothing here touches
project DBF files directly.

Flow:
  1. plc_simulator.py --self-test; MCP initialize + tools/list (55),
     diagnose_environment, list_starter_styles (situational_awareness).
  2. create_project ReactorAnimV31 (SA starter; idempotent reuse),
     standalone topology (Cluster1 / ReactorServer), Modbus TCP IO
     device ReactorPLC (MODNET/TCPIP 127.0.0.1:1510 unit 1), equipment
     Plant.Reactor101, the seven reactor variable tags.
  3. Alarm category 75 (ack_on_color omitted), digital+analog+advanced
     alarms, two trends, ReactorLogic.ci.
  4. search_graphics_library: SA blank template + real off/on Symbol
     pairs for feed pump, inlet valve and agitator.
  5. Studio-first session: ReactorOverview page with 3 real Symbol
     Sets, header bar, threshold banner, display-states text, fill-level
     vessel, movement pointer, setpoint slider, touch toggle buttons.
     inspect asserts every V3.1 block round-trips with zero
     non-whitelisted overlaps; full Builder preview saved.
  6. Close Builder, wire (Page,Startup) + (MultiMonitors,
     StartupPageScreen1), pack, relaunch Studio, compile (0 errors),
     close, configure_computer_setup against the real citect.ini.
  7. Live Runtime proof: scripted PLC on :1510 at State 1 (IDLE),
     runtime_start, demo-mode modal OK on our own tracked Runtime,
     CtAPI poll, screenshot 1; Modbus-write State 2 (ACTIVE), poll,
     screenshot 2; pixel diff; runtime_stop + teardown; stop the
     simulator. The project stays installed and configured; the
     unrelated pump simulator on :1504 (PID 9904) is never touched.

Usage:  python drive_reactor_v31_mcp.py
Exit 0 = every stage passed. Summary lands in driver-result.json.
"""

import base64
import ctypes
import json
import queue
import socket
import struct
import subprocess
import sys
import threading
import time
import zlib
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
SERVER_EXE = REPO / "src" / "CitechMcp.Server" / "bin" / "x86" / "Debug" / "net48" / "CitechMcp.Server.exe"
STUDIO_EXE = r"D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CitectIDE\CitectIDE.exe"
PLC_SCRIPT = HERE / "plc_simulator.py"
BUILDER_PREVIEW_PNG = HERE / "builder-preview.png"
SHOT1_PNG = HERE / "runtime-state1-idle.png"
SHOT2_PNG = HERE / "runtime-state2-active.png"
RESULT_PATH = HERE / "driver-result.json"
SERVER_STDERR_PATH = HERE / "server-stderr.log"
PLC_LOG_PATH = HERE / "plc-stdout.log"

PROJECT = "ReactorAnimV31"
PAGE = "ReactorOverview"
CLUSTER = "Cluster1"
COMPUTER = "ReactorServer"
BOARD = "ReactorBoard"
PORT_NAME = "ReactorPort"
IO_DEVICE = "ReactorPLC"
EQUIPMENT_ROOT = "Plant"
EQUIPMENT_LEAF = "Plant.Reactor101"
PLC_HOST = "127.0.0.1"
PLC_PORT = 1510
PLC_UNIT = 1
TITLE_TEXT = "REACTOR R-101 - LIVE V3.1 ANIMATED SCADA"
TEMPLATE_NAME = "situational_awareness.blank@-HD1080"

TAG_PUMP = "R101_FeedPump_Run"
TAG_VALVE = "R101_InletValve_Open"
TAG_AGITATOR = "R101_Agitator_Run"
TAG_MODE = "R101_Mode_Code"
TAG_SETPOINT = "R101_Setpoint_Pct"
TAG_LEVEL = "R101_Level_Pct"
TAG_TEMP = "R101_Temp_C"
ALL_TAGS = [TAG_PUMP, TAG_VALVE, TAG_AGITATOR, TAG_MODE, TAG_SETPOINT, TAG_LEVEL, TAG_TEMP]

STATE1 = {"pump": 0, "valve": 0, "agitator": 0, "mode": 0,
          "setpoint": 50, "level": 18.0, "temp": 28.5}
STATE2 = {"pump": 1, "valve": 1, "agitator": 1, "mode": 1,
          "setpoint": 85, "level": 84.0, "temp": 86.5}

CICODE_CONTENT = """REAL FUNCTION ReactorLevelError(REAL fLevelPct, REAL fSetpointPct)
    REAL fError;
    fError = fLevelPct - fSetpointPct;
    IF fError < 0.0 THEN
        fError = -fError;
    END
    RETURN fError;
END

REAL FUNCTION ReactorTempBand(REAL fTempC)
    REAL fBand;
    fBand = 0.0;
    IF fTempC >= 50.0 THEN
        fBand = 1.0;
    END
    IF fTempC >= 80.0 THEN
        fBand = 2.0;
    END
    RETURN fBand;
END
"""

CITECT_IMAGE_NAMES = {
    "citectide.exe", "ctdraw32.exe", "ctcmp32.exe", "citect32.exe",
    "citect.exe", "runtimemanager.exe",
    "se.scada.runtimemanager.backendhost.exe",
}
RUNTIME_IMAGE_NAMES = {
    "citect32.exe", "runtimemanager.exe",
    "se.scada.runtimemanager.backendhost.exe",
}


def log(msg):
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def fail(msg):
    raise RuntimeError(msg)


def compact(value, cap=1200):
    text = json.dumps(value, default=str)
    return text if len(text) <= cap else text[:cap] + "...<cut>"


# ----------------------------------------------------------------------
# OS process helpers (stdlib only)
# ----------------------------------------------------------------------
def _tasklist_images():
    out = subprocess.run(["tasklist", "/FO", "CSV", "/NH"],
                         capture_output=True, text=True, timeout=60).stdout
    found = {}
    for line in out.splitlines():
        parts = [p.strip().strip('"') for p in line.split('","')]
        if len(parts) >= 2:
            name = parts[0].strip('"').lower()
            try:
                pid = int(parts[1].strip('"'))
            except ValueError:
                continue
            found[pid] = name
    return found


def citect_processes():
    return {pid: name for pid, name in _tasklist_images().items()
            if name in CITECT_IMAGE_NAMES}


def snapshot_runtime_pids():
    return sorted(pid for pid, name in _tasklist_images().items()
                  if name in RUNTIME_IMAGE_NAMES)


def _kill_pid(pid):
    subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"],
                   capture_output=True, timeout=60)


def _window_text(user32, hwnd):
    n = user32.GetWindowTextLengthW(hwnd)
    buf = ctypes.create_unicode_buffer(n + 1)
    user32.GetWindowTextW(hwnd, buf, n + 1)
    return buf.value


def _window_class(user32, hwnd):
    buf = ctypes.create_unicode_buffer(256)
    user32.GetClassNameW(hwnd, buf, 256)
    return buf.value


def _owner_pid(user32, hwnd):
    pid = ctypes.c_ulong(0)
    user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value


def dismiss_blocking_dialogs():
    """BM_CLICK OK/Yes on dialogs owned by our Citect PIDs (Builder
    cold-start modals). Returns the number of clicks."""
    pids = set(citect_processes())
    if not pids:
        return 0
    user32 = ctypes.windll.user32
    BM_CLICK = 0x00F5
    clicked = []

    def enum_child(hwnd, _lparam):
        if _window_class(user32, hwnd).lower() == "button":
            t = _window_text(user32, hwnd).strip().lstrip("&").strip().lower()
            if t in ("ok", "yes"):
                user32.PostMessageW(hwnd, BM_CLICK, 0, 0)
                clicked.append(t)
        return True

    child_cb = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def enum_top(hwnd, _lparam):
        if _owner_pid(user32, hwnd) in pids and user32.IsWindowVisible(hwnd):
            cls = _window_class(user32, hwnd).lower()
            if "dialog" in cls or cls == "#32770":
                user32.EnumChildWindows(hwnd, child_cb(enum_child), 0)
        return True

    user32.EnumWindows(ctypes.WINFUNCTYPE(
        ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)(enum_top), 0)
    return len(clicked)


def dismiss_until_quiet(max_s=20, quiet_s=3):
    total = 0
    quiet_for = 0.0
    deadline = time.time() + max_s
    while time.time() < deadline:
        n = dismiss_blocking_dialogs()
        if n:
            total += n
            log(f"dismiss_until_quiet: clicked {n} dialog button(s)")
            quiet_for = 0.0
        else:
            quiet_for += 1.0
            if quiet_for >= quiet_s:
                break
        time.sleep(1.0)
    return total


def close_citect_sessions(reason):
    """Gracefully close every Citect process (baseline is zero at start,
    so every Citect PID present belongs to this run)."""
    pids = set(citect_processes())
    if not pids:
        log(f"close_citect_sessions({reason}): no Citect processes running")
        return True
    log(f"close_citect_sessions({reason}): closing PIDs {sorted(pids)}")
    user32 = ctypes.windll.user32
    WM_CLOSE = 0x0010
    targets = set(pids)
    found = []

    def callback(hwnd, _lparam):
        if _owner_pid(user32, hwnd) in targets and user32.IsWindowVisible(hwnd):
            found.append(hwnd)
            user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
        return True

    user32.EnumWindows(ctypes.WINFUNCTYPE(
        ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)(callback), 0)
    log(f"posted WM_CLOSE to {len(found)} window(s)")
    deadline = time.time() + 25
    while time.time() < deadline:
        dismiss_blocking_dialogs()
        if not (set(citect_processes()) & targets):
            break
        time.sleep(1.0)
    compiler_deadline = time.time() + 60
    while time.time() < compiler_deadline:
        names = {n for n in citect_processes().values() if n == "ctcmp32.exe"}
        if not names:
            break
        time.sleep(2.0)
    remaining = citect_processes()
    for pid in sorted(remaining):
        log(f"force-killing straggler PID {pid} ({remaining[pid]})")
        _kill_pid(pid)
    deadline = time.time() + 30
    while time.time() < deadline and citect_processes():
        time.sleep(1.0)
    left = citect_processes()
    log(f"close_citect_sessions({reason}): remaining={left or 'none'}")
    return not left


def dismiss_runtime_demo_modal(owned_pids):
    """Click OK on our OWN tracked Runtime's keyless Demo Mode modal
    ("No protection key found / Press OK to run in Demo Mode?"), the
    ticket #48 lane. Only windows owned by owned_pids are touched."""
    owned = set(owned_pids)
    if not owned:
        return False
    user32 = ctypes.windll.user32
    dialog = {"hwnd": None, "title": "", "texts": ""}

    def enum_child(hwnd, _lparam):
        text = _window_text(user32, hwnd).strip()
        if text:
            dialog["texts"] += text + " | "
        return True

    child_cb = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def enum_top(hwnd, _lparam):
        if dialog["hwnd"] is not None or not user32.IsWindowVisible(hwnd):
            return True
        if _owner_pid(user32, hwnd) not in owned:
            return True
        saved = dialog["texts"]
        dialog["texts"] = ""
        user32.EnumChildWindows(hwnd, child_cb(enum_child), 0)
        joined = dialog["texts"]
        title = _window_text(user32, hwnd) or ""
        low = joined.lower()
        if ("protection key" in low or "demo mode" in low
                or (title.strip().lower() == "error" and "protection" in low)):
            dialog["hwnd"] = hwnd
            dialog["title"] = title
            dialog["texts"] = joined
        else:
            dialog["texts"] = saved
        return True

    user32.EnumWindows(ctypes.WINFUNCTYPE(
        ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)(enum_top), 0)
    if dialog["hwnd"] is None:
        return False
    log(f"runtime demo-mode modal found on owned pid(s): title={dialog['title']!r} "
        f"texts=[{dialog['texts'].strip()}] | clicking OK")

    ok_button = {"hwnd": None}

    def find_ok(hwnd, _lparam):
        if ok_button["hwnd"] is not None:
            return True
        if _window_class(user32, hwnd).lower() != "button":
            return True
        text = (_window_text(user32, hwnd) or "").strip()
        if text.lower() == "ok" or user32.GetDlgCtrlID(hwnd) in (1, 2):
            ok_button["hwnd"] = hwnd
        return True

    user32.EnumChildWindows(dialog["hwnd"], child_cb(find_ok), 0)
    if ok_button["hwnd"] is None:
        log("runtime demo-mode modal has no OK button; leaving untouched")
        return False
    user32.PostMessageW(ok_button["hwnd"], 0x00F5, 0, 0)
    time.sleep(1.0)
    gone = not user32.IsWindow(dialog["hwnd"])
    log(f"runtime demo-mode modal OK clicked; dialog gone={gone}")
    return gone


def teardown_runtime(before_pids):
    """Close/kill ONLY runtime PIDs absent from the before-set."""
    before = set(before_pids)
    user32 = ctypes.windll.user32
    WM_CLOSE = 0x0010
    for sweep in range(1, 5):
        owned = [p for p in snapshot_runtime_pids() if p not in before]
        if not owned:
            log(f"runtime teardown sweep {sweep}: no owned runtime processes remain")
            return True
        log(f"runtime teardown sweep {sweep}: owned pids={owned}")
        targets = set(owned)

        def callback(hwnd, _lparam):
            if _owner_pid(user32, hwnd) in targets and user32.IsWindowVisible(hwnd):
                user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            return True

        user32.EnumWindows(ctypes.WINFUNCTYPE(
            ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)(callback), 0)
        time.sleep(5)
        for pid in [p for p in snapshot_runtime_pids() if p not in before]:
            log(f"runtime teardown: killing owned pid {pid}")
            _kill_pid(pid)
        time.sleep(2)
    remaining = [p for p in snapshot_runtime_pids() if p not in before]
    log(f"runtime teardown: remaining owned pids={remaining or 'none'}")
    return not remaining


# ----------------------------------------------------------------------
# Minimal Modbus TCP client (driver-private, for scripted state flips)
# ----------------------------------------------------------------------
def _read_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("PLC simulator closed the connection")
        buf.extend(chunk)
    return bytes(buf)


def encode_pair_cdab(value):
    hi, lo = struct.unpack(">HH", struct.pack(">f", float(value)))
    return lo, hi


def decode_pair_cdab(reg_lo, reg_hi):
    return struct.unpack(">f", struct.pack(">HH", reg_hi & 0xFFFF, reg_lo & 0xFFFF))[0]


class ModbusClient:
    def __init__(self):
        self.sock = socket.create_connection((PLC_HOST, PLC_PORT), timeout=10)
        self.txid = 200

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass

    def request(self, pdu):
        self.txid += 1
        self.sock.sendall(struct.pack(">HHHB", self.txid, 0, len(pdu) + 1, PLC_UNIT) + pdu)
        header = _read_exact(self.sock, 7)
        _tx, _proto, length, _unit = struct.unpack(">HHHB", header)
        body = _read_exact(self.sock, length - 1)
        if body and body[0] & 0x80:
            raise ConnectionError(f"Modbus exception fc=0x{body[0]:02x} code={body[1]}")
        return body

    def read_coils(self, addr, qty):
        body = self.request(bytes([0x01]) + struct.pack(">HH", addr, qty))
        return [bool(body[2 + (i // 8)] >> (i % 8) & 1) for i in range(qty)]

    def read_regs(self, addr, qty):
        body = self.request(bytes([0x03]) + struct.pack(">HH", addr, qty))
        return [struct.unpack(">H", body[2 + 2 * i:4 + 2 * i])[0] for i in range(qty)]

    def read_float_cdab(self, reg):
        lo, hi = self.read_regs(reg, 2)
        return decode_pair_cdab(lo, hi)

    def write_coil(self, addr, on):
        self.request(bytes([0x05]) + struct.pack(">HH", addr, 0xFF00 if on else 0x0000))

    def write_reg(self, addr, value):
        self.request(bytes([0x06]) + struct.pack(">HH", addr, int(value) & 0xFFFF))

    def write_regs(self, addr, values):
        blob = b"".join(struct.pack(">H", v) for v in values)
        self.request(bytes([0x10]) + struct.pack(">HHB", addr, len(values), len(blob)) + blob)

    def read_state(self):
        coils = self.read_coils(0, 3)
        return {
            "pump": int(coils[0]), "valve": int(coils[1]), "agitator": int(coils[2]),
            "mode": self.read_regs(0, 1)[0],
            "setpoint": self.read_regs(2, 1)[0],
            "level": round(self.read_float_cdab(10), 3),
            "temp": round(self.read_float_cdab(12), 3),
        }

    def write_state(self, st):
        self.write_coil(0, bool(st["pump"]))
        self.write_coil(1, bool(st["valve"]))
        self.write_coil(2, bool(st["agitator"]))
        self.write_reg(0, st["mode"])
        self.write_reg(2, st["setpoint"])
        self.write_regs(10, list(encode_pair_cdab(st["level"])))
        self.write_regs(12, list(encode_pair_cdab(st["temp"])))


# ----------------------------------------------------------------------
# PNG decoding + pixel diff (stdlib only)
# ----------------------------------------------------------------------
def decode_png_rgb(data):
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        fail(f"not a PNG (magic={data[:8].hex()})")
    pos = 8
    idat = bytearray()
    width = height = bit_depth = color_type = None
    palette = None
    trns = None
    while pos + 8 <= len(data):
        length = struct.unpack(">I", data[pos:pos + 4])[0]
        ctype = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + length]
        if ctype == b"IHDR":
            width, height, bit_depth, color_type, _comp, _filt, interlace = \
                struct.unpack(">IIBBBBB", chunk[:13])
            if interlace != 0 or bit_depth != 8:
                fail(f"unsupported PNG interlace={interlace} bit_depth={bit_depth}")
        elif ctype == b"PLTE":
            palette = chunk
        elif ctype == b"tRNS":
            trns = chunk
        elif ctype == b"IDAT":
            idat.extend(chunk)
        elif ctype == b"IEND":
            break
        pos += 12 + length
    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}.get(color_type)
    if channels is None or width is None:
        fail(f"unsupported PNG color_type={color_type}")
    raw = zlib.decompress(bytes(idat))
    stride = width * channels
    out = bytearray(height * stride)
    prev = bytearray(stride)
    p = 0
    for y in range(height):
        filt = raw[p]
        p += 1
        line = bytearray(raw[p:p + stride])
        p += stride
        if filt == 1:  # Sub
            for i in range(channels, stride):
                line[i] = (line[i] + line[i - channels]) & 0xFF
        elif filt == 2:  # Up
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif filt == 3:  # Average
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                line[i] = (line[i] + ((a + prev[i]) >> 1)) & 0xFF
        elif filt == 4:  # Paeth
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                b = prev[i]
                c = prev[i - channels] if i >= channels else 0
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                pred = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                line[i] = (line[i] + pred) & 0xFF
        elif filt != 0:
            fail(f"unsupported PNG filter {filt}")
        out[y * stride:(y + 1) * stride] = line
        prev = line
    # Normalise to RGB triplets.
    if color_type == 6:
        rgb = bytearray(width * height * 3)
        for i in range(width * height):
            rgb[i * 3:i * 3 + 3] = out[i * 4:i * 4 + 3]
        return width, height, bytes(rgb)
    if color_type == 2:
        return width, height, bytes(out)
    if color_type == 0:
        rgb = bytearray(width * height * 3)
        for i in range(width * height):
            rgb[i * 3:i * 3 + 3] = out[i:i + 1] * 3
        return width, height, bytes(rgb)
    if color_type == 3 and palette:
        rgb = bytearray(width * height * 3)
        for i in range(width * height):
            idx = out[i]
            rgb[i * 3:i * 3 + 3] = palette[idx * 3:idx * 3 + 3]
        return width, height, bytes(rgb)
    if color_type == 4:
        rgb = bytearray(width * height * 3)
        for i in range(width * height):
            g = out[i * 2]
            rgb[i * 3:i * 3 + 3] = bytes((g, g, g))
        return width, height, bytes(rgb)
    fail(f"cannot normalise PNG color_type={color_type} to RGB")


def pixel_diff(path_a, path_b):
    wa, ha, ra = decode_png_rgb(path_a.read_bytes())
    wb, hb, rb = decode_png_rgb(path_b.read_bytes())
    if (wa, ha) != (wb, hb):
        fail(f"screenshot dims differ: {wa}x{ha} vs {wb}x{hb}")
    total = wa * ha
    changed = 0
    for i in range(total):
        o = i * 3
        if ra[o] != rb[o] or ra[o + 1] != rb[o + 1] or ra[o + 2] != rb[o + 2]:
            changed += 1
    return {"changed_pixels": changed, "total_pixels": total,
            "pct": round(100.0 * changed / total, 4) if total else 0.0,
            "width": wa, "height": ha}


# ----------------------------------------------------------------------
# MCP stdio client + Builder wrapper (same proven shape as CoolingLoopV3)
# ----------------------------------------------------------------------
class McpClient:
    """Tiny stdio MCP client: reader thread pushes stdout lines to a queue."""

    def __init__(self, exe, err_path):
        self._err = open(err_path, "wb")
        self.proc = subprocess.Popen(
            [str(exe)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=self._err)
        self._wire = queue.Queue()
        self._next_id = 0
        self.skipped_frames = 0
        threading.Thread(target=self._pump_lines, daemon=True).start()

    def _pump_lines(self):
        for raw in self.proc.stdout:
            self._wire.put(raw.decode("utf-8", errors="replace").rstrip("\r\n"))
        self._wire.put(None)

    def _send(self, payload):
        self.proc.stdin.write((json.dumps(payload) + "\n").encode("utf-8"))
        self.proc.stdin.flush()

    def request(self, method, params, timeout):
        self._next_id += 1
        wanted = self._next_id
        self._send({"jsonrpc": "2.0", "id": wanted, "method": method, "params": params})
        deadline = time.monotonic() + timeout
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(f"{method} id={wanted} exceeded {timeout}s")
            try:
                line = self._wire.get(timeout=min(remaining, 2.0))
            except queue.Empty:
                continue
            if line is None:
                raise RuntimeError(f"server stdout closed during {method} id={wanted}")
            if not line.strip():
                continue
            try:
                frame = json.loads(line)
            except json.JSONDecodeError:
                log(f"[stdout non-json] {line[:160]}")
                continue
            if frame.get("id") == wanted:
                return frame
            self.skipped_frames += 1

    def initialize(self):
        reply = self.request("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "ReactorAnimV31Driver", "version": "1.0"},
        }, timeout=120)
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return reply

    def stop(self):
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
        except Exception:
            pass
        try:
            code = self.proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            code = self.proc.wait(timeout=10)
            log("[server] had to be killed after stdin close")
        self._err.close()
        return code


class Builder:
    def __init__(self, server):
        self.server = server
        self.records = []
        self.report = {"steps": self.records}

    def call(self, step, tool, arguments, timeout=600, expect_ok=True):
        frame = self.server.request(
            "tools/call", {"name": tool, "arguments": arguments}, timeout=timeout)
        raw_result = frame.get("result") or {}
        if "error" in frame:
            envelope = {"ok": False, "error": {
                "code": "jsonrpc_error", "message": str(frame["error"]),
                "details": frame["error"]}}
        else:
            text = ""
            for block in raw_result.get("content") or []:
                if block.get("type") == "text":
                    text = block.get("text") or ""
                    break
            try:
                envelope = json.loads(text) if text else {
                    "ok": False, "error": {"code": "empty", "message": "no text block"}}
            except json.JSONDecodeError as exc:
                envelope = {"ok": False, "error": {
                    "code": "envelope_parse_failed", "message": str(exc),
                    "details": text[:400]}}
        entry = {"step": step, "tool": tool, "ok": envelope.get("ok")}
        if not envelope.get("ok"):
            err = envelope.get("error") or {}
            entry["code"] = err.get("code")
            entry["message"] = err.get("message")
            entry["details"] = err.get("details")
        entry["warnings"] = envelope.get("warnings")
        self.records.append(entry)
        if expect_ok and not envelope.get("ok"):
            err = envelope.get("error") or {}
            fail(f"{step} ({tool}) FAILED {err.get('code')}: {err.get('message')} "
                 f"details={compact(err.get('details'), 1800)}")
        return envelope, raw_result

    def data(self, step, tool, arguments, timeout=600):
        env, _ = self.call(step, tool, arguments, timeout=timeout)
        return env.get("data") or {}

    def note(self, step, **fields):
        for entry in reversed(self.records):
            if entry["step"] == step:
                entry.update(fields)
                return


def num(value, default=0.0):
    try:
        return float(value)
    except (TypeError, ValueError):
        return default


def png_dimensions(data):
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        return None
    return struct.unpack(">II", data[16:24])


def extract_image_bytes(raw_result):
    block = next((b for b in (raw_result.get("content") or [])
                  if b.get("type") == "image"), None)
    if block is None:
        return None
    payload = block.get("data") or ""
    if "�" in payload:
        fail("U+FFFD corruption in image data; refusing to use it")
    return base64.b64decode(payload, validate=True)


def applied_an(applied, pos):
    item = applied[pos] if pos < len(applied) else None
    if not isinstance(item, dict):
        return None
    idx = item.get("index", item.get("operation_index"))
    an = item.get("an", item.get("animation_number"))
    if idx is not None and an is not None:
        for other in applied:
            if isinstance(other, dict) and \
                    other.get("index", other.get("operation_index")) == idx:
                return int(other.get("an", other.get("animation_number")))
    if an is not None:
        return int(an)
    return None


def by_an(objects, an):
    for o in objects:
        if isinstance(o, dict) and o.get("an") == an:
            return o
    return None


def state_by_index(states, index):
    for s in states or []:
        if not isinstance(s, dict):
            continue
        row_index = s.get("index", s.get("state_index"))
        if row_index is not None and int(row_index) == index:
            return s
    return None


def color_hex(token):
    if isinstance(token, str):
        return token
    if isinstance(token, dict):
        return token.get("color")
    return None


# ----------------------------------------------------------------------
# Symbol pair ranking (V31 gate algorithm, per-category keywords)
# ----------------------------------------------------------------------
def _stem(name):
    s = (name or "").strip().lower()
    for suffix in ("_off", "-off", "_on", "-on", "_grey", "_gray", "_green",
                   "_red", "_closed", "_open", "_stop", "_run", "off", "on"):
        if s.endswith(suffix):
            return s[:-len(suffix)].strip("_-")
    return s


def rank_symbol_pairs(pool, off_tokens, on_tokens, prefer=None):
    by_library = {}
    for e in pool:
        lib = e.get("library")
        if lib:
            by_library.setdefault(lib.lower(), []).append(e)

    def contains(name, tokens):
        low = (name or "").lower()
        return any(t in low for t in tokens)

    scored = []
    for lib_key, group in by_library.items():
        offs = [e for e in group if contains(e.get("name"), off_tokens)]
        ons = [e for e in group if contains(e.get("name"), on_tokens)]
        for off in offs:
            for on in ons:
                if (off.get("name") or "").lower() == (on.get("name") or "").lower():
                    continue
                score = 10
                if _stem(off.get("name")) == _stem(on.get("name")):
                    score += 5
                scored.append((score, (off.get("library"), off.get("name"),
                                       on.get("library"), on.get("name"))))
        for i in range(len(group)):
            for j in range(i + 1, len(group)):
                a, b = group[i].get("name"), group[j].get("name")
                if a and b and a.lower() != b.lower():
                    scored.append((1, (group[i].get("library"), a,
                                       group[j].get("library"), b)))
    scored.sort(key=lambda s: -s[0])
    pairs = []
    seen = set()
    for _score, pair in scored:
        if pair not in seen:
            seen.add(pair)
            pairs.append(pair)
    if prefer is not None:
        pref = (prefer[0], prefer[1], prefer[2], prefer[3])
        rest = [p for p in pairs if p != pref]
        pairs = [pref] + rest
    return pairs


# ----------------------------------------------------------------------
# Main flow
# ----------------------------------------------------------------------
def main():
    if not SERVER_EXE.exists():
        fail(f"SERVER EXE MISSING: {SERVER_EXE} (run: dotnet build CitechMcp.sln -p:Platform=x86)")
    if not Path(STUDIO_EXE).exists():
        fail(f"STUDIO EXE MISSING: {STUDIO_EXE}")
    if not PLC_SCRIPT.exists():
        fail(f"PLC SCRIPT MISSING: {PLC_SCRIPT}")

    pre = citect_processes()
    log(f"pre-flight Citect processes: {pre or 'none'}")
    if pre:
        fail(f"Citect processes already running {pre}; close Citect "
             f"Studio/Builder/Runtime first")

    # PLC simulator self-test (ephemeral port; never touches :1510 use).
    st = subprocess.run([sys.executable, str(PLC_SCRIPT), "--self-test"],
                        capture_output=True, text=True, timeout=120)
    log(f"[plc self-test] exit={st.returncode} tail={st.stdout.strip().splitlines()[-1] if st.stdout.strip() else '(empty)'}")
    if st.returncode != 0 or "SELF-TEST PASS" not in st.stdout:
        fail(f"plc_simulator --self-test failed:\n{st.stdout}\n{st.stderr}")

    watcher_stop = threading.Event()
    report = {}
    builder = None
    server = None
    sim_proc = None
    sim_log = None
    exit_code = 0
    try:
        def _dialog_watcher():
            while not watcher_stop.is_set():
                try:
                    dismiss_blocking_dialogs()
                except Exception:
                    pass
                watcher_stop.wait(0.5)

        threading.Thread(target=_dialog_watcher, daemon=True).start()
        log("background Builder dialog watcher started")

        # ---- MCP handshake ---------------------------------------------
        server = McpClient(SERVER_EXE, SERVER_STDERR_PATH)
        builder = Builder(server)
        report = builder.report
        report.update({"project_name": PROJECT, "page_name": PAGE})
        hello = server.initialize()
        info = (hello.get("result") or {}).get("serverInfo")
        log(f"[init] {compact(info)} protocol={(hello.get('result') or {}).get('protocolVersion')}")

        tools_frame = server.request("tools/list", {}, timeout=180)
        tools = (tools_frame.get("result") or {}).get("tools") or []
        log(f"[tools/list] count={len(tools)}")
        if len(tools) != 55:
            fail(f"expected 55 MCP tools from tools/list, got {len(tools)}")
        report["tool_count"] = len(tools)

        diag = builder.data("diagnose_environment", "diagnose_environment", {}, timeout=180)
        builder.note("diagnose_environment",
                     studio_running=diag.get("studio_running"),
                     studio_lockout_active=diag.get("studio_lockout_active"),
                     citect_version=diag.get("citect_version"),
                     user_root=diag.get("user_root"))
        log(f"[diagnose] version={diag.get('citect_version')} "
            f"studio={diag.get('studio_running')} lockout={diag.get('studio_lockout_active')}")
        for flag in ("studio_running", "studio_lockout_active",
                     "runtime_running", "runtime_lockout_active",
                     "graphics_builder_running"):
            if diag.get(flag):
                fail(f"diagnose_environment reports {flag}=true: {compact(diag)}")

        # ---- Starter styles + project ----------------------------------
        styles = builder.data("list_starter_styles", "list_starter_styles", {}, timeout=300)
        style_names = [str(s.get("style")) for s in (styles.get("styles") or [])
                       if isinstance(s, dict)]
        builder.note("list_starter_styles", styles=style_names,
                     total_starters=styles.get("total_starters"))
        log(f"[list_starter_styles] {style_names}")
        if not any(s.lower() == "situational_awareness" for s in style_names):
            fail(f"situational_awareness starter style not installed: {style_names}")

        projects_data = builder.data("list_projects", "list_projects", {}, timeout=300)
        rows = projects_data.get("projects") or []
        names = [str(r.get("name")) for r in rows if isinstance(r, dict) and r.get("name")]
        builder.note("list_projects", project_count=projects_data.get("project_count"),
                     projects=names)
        log(f"[list_projects] count={projects_data.get('project_count')}")

        project_dir = Path(r"D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User") / PROJECT
        if any(n.lower() == PROJECT.lower() for n in names):
            log(f"[create_project] {PROJECT} already registered; keeping existing project")
            builder.records.append({"step": "create_project(skipped-existing)",
                                    "tool": "create_project", "ok": True,
                                    "warnings": None})
            report["project_created"] = False
        else:
            created = builder.data("create_project", "create_project", {
                "project_name": PROJECT, "starter_style": "situational_awareness",
            }, timeout=900)
            builder.note("create_project", summary=compact(created))
            report["project_created"] = True
            log(f"[create_project] {compact(created)}")
        report["project_dir_exists"] = project_dir.is_dir()
        report["registered_in_master"] = any(
            n.lower() == PROJECT.lower() for n in names) or bool(report.get("project_created"))
        log(f"[project] dir={project_dir} exists={report['project_dir_exists']} "
            f"registered={report['registered_in_master']}")
        if not report["project_dir_exists"]:
            fail(f"project directory missing after create: {project_dir}")

        # ---- Topology + IO device --------------------------------------
        topo = builder.data("provision_standalone_topology",
                            "provision_standalone_topology", {
                                "project_name": PROJECT, "cluster_name": CLUSTER,
                                "computer_name": COMPUTER, "dns_name": "localhost",
                            }, timeout=600)
        builder.note("provision_standalone_topology", summary=compact(topo))
        log(f"[topology] {compact(topo)}")

        io_res = builder.data("provision_io_device", "provision_io_device", {
            "project_name": PROJECT, "preset": "modbus_tcp",
            "io_device_name": IO_DEVICE, "computer_name": COMPUTER,
            "board_name": BOARD, "port_name": PORT_NAME,
            "port_overrides": {"OPTIONS": f"-I{PLC_HOST} -P{PLC_PORT} -T"},
            "unit_overrides": {"ADDR": str(PLC_UNIT)},
        }, timeout=600)
        builder.note("provision_io_device", summary=compact(io_res))
        log(f"[io_device] {compact(io_res)}")

        # ---- Equipment + tags ------------------------------------------
        eq = builder.data("bulk_upsert_equipment", "bulk_upsert_equipment", {
            "project_name": PROJECT,
            "equipment": [
                {"name": EQUIPMENT_ROOT, "cluster": CLUSTER,
                 "comment": "ReactorAnimV31 plant root"},
                {"name": EQUIPMENT_LEAF, "cluster": CLUSTER,
                 "comment": "Reactor R-101 animated V3.1 showcase on live Modbus TCP PLC"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_equipment", summary=compact(eq))
        log(f"[equipment] {compact(eq)}")

        tag_rows = [
            {"name": TAG_PUMP, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00001", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "FeedPumpRun",
             "comment": "Feed pump run, simulator coil 0 (00001)"},
            {"name": TAG_VALVE, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00002", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "InletValveOpen",
             "comment": "Inlet valve open, simulator coil 1 (00002)"},
            {"name": TAG_AGITATOR, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00003", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "AgitatorRun",
             "comment": "Agitator run, simulator coil 2 (00003)"},
            {"name": TAG_MODE, "type": "INT", "io_device": IO_DEVICE,
             "address": "40001", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "ModeCode",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Reactor mode code 0=IDLE 1=ACTIVE at 40001"},
            {"name": TAG_SETPOINT, "type": "INT", "io_device": IO_DEVICE,
             "address": "40003", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "SetpointPct",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Level setpoint percent 0..100 at 40003 (slider writable; 1:1 scaling so the slider handle tracks the value)"},
            {"name": TAG_LEVEL, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40011", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "LevelPct", "eng_units": "%",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Reactor level percent float32 CDAB at 40011"},
            {"name": TAG_TEMP, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40013", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "TempC", "eng_units": "degC",
             "raw_zero": "0", "raw_full": "120", "eng_zero": "0", "eng_full": "120",
             "comment": "Reactor temperature degC float32 CDAB at 40013"},
        ]
        tags_res = builder.data("bulk_upsert_variable_tags", "bulk_upsert_variable_tags", {
            "project_name": PROJECT, "tags": tag_rows,
        }, timeout=600)
        builder.note("bulk_upsert_variable_tags", summary=compact(tags_res))
        log(f"[tags] {compact(tags_res)}")

        # ---- Alarms (category 75, ack_on_color omitted) ----------------
        # SA projects reject a category carrying ack_on_color at compile
        # time, so the field is omitted entirely (proven CoolingLoopV3 /
        # ticket #48 landing shape).
        cat = builder.data("upsert_alarm_categories", "upsert_alarm_categories", {
            "project_name": PROJECT,
            "categories": [{"name": "75", "comment": "ReactorAnimV31 process alarms"}],
        }, timeout=600)
        builder.note("upsert_alarm_categories", summary=compact(cat))
        log(f"[alarm category 75] {compact(cat)}")

        alarms_res = builder.data("bulk_upsert_alarms", "bulk_upsert_alarms", {
            "project_name": PROJECT,
            "alarms": [
                {"name": "Alm_FeedPumpOff", "type": "digital",
                 "display_name": "Feed Pump Off", "cluster": CLUSTER, "category": "75",
                 "equipment": EQUIPMENT_LEAF,
                 "description": "Feed pump stopped (R101_FeedPump_Run off)",
                 "var_a": TAG_PUMP,
                 "comment": "Digital alarm on feed pump coil"},
                {"name": "Alm_TempHigh", "type": "analog",
                 "display_name": "Reactor Temp High", "cluster": CLUSTER, "category": "75",
                 "equipment": EQUIPMENT_LEAF, "var": TAG_TEMP,
                 "high": "80", "high_high": "100",
                 "comment": "Analog high reactor temperature alarm"},
                {"name": "Alm_LevelOverSetpoint", "type": "advanced",
                 "display_name": "Level Over Setpoint", "cluster": CLUSTER, "category": "75",
                 "equipment": EQUIPMENT_LEAF,
                 "description": "Reactor level more than 20% above setpoint",
                 "expr": "R101_Level_Pct > R101_Setpoint_Pct + 20",
                 "comment": "Advanced level-over-setpoint alarm"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_alarms", summary=compact(alarms_res))
        log(f"[alarms] {compact(alarms_res)}")

        trends_res = builder.data("bulk_upsert_trends", "bulk_upsert_trends", {
            "project_name": PROJECT,
            "trends": [
                {"name": "Tr_R101_Level", "cluster": CLUSTER, "expr": TAG_LEVEL,
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "%", "eng_zero": "0", "eng_full": "100",
                 "equipment": EQUIPMENT_LEAF, "comment": "Reactor level trend"},
                {"name": "Tr_R101_Temp", "cluster": CLUSTER, "expr": TAG_TEMP,
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "degC", "eng_zero": "0", "eng_full": "120",
                 "equipment": EQUIPMENT_LEAF, "comment": "Reactor temperature trend"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_trends", summary=compact(trends_res))
        log(f"[trends] {compact(trends_res)}")

        cicode_res = builder.data("write_cicode_file", "write_cicode_file", {
            "project_name": PROJECT, "filename": "ReactorLogic.ci",
            "content": CICODE_CONTENT, "overwrite": True,
        }, timeout=600)
        builder.note("write_cicode_file", summary=compact(cicode_res))
        log(f"[cicode] {compact(cicode_res)}")

        # ---- Graphics library discovery --------------------------------
        def search(step, args):
            env, _ = builder.call(step, "search_graphics_library", args, timeout=600)
            if not env.get("ok"):
                err = env.get("error") or {}
                fail(f"{step} FAILED {err.get('code')}: {err.get('message')}")
            return env.get("data") or {}

        tmpl_data = search("search_graphics_library(template)", {
            "project_name": PROJECT, "query": "blank", "kind": "template", "limit": 50})
        tmpl_entries = tmpl_data.get("entries") or []
        chosen_tmpl = next((e for e in tmpl_entries
                            if str(e.get("name")).lower() == "blank@-hd1080"
                            and str(e.get("library")).lower() == "situational_awareness"),
                           None)
        if chosen_tmpl is None:
            chosen_tmpl = next((e for e in tmpl_entries
                                if str(e.get("name")).lower() == "blank@-hd1080"), None)
        if chosen_tmpl is None:
            fail(f"SA blank@-HD1080 template not found; first entries: "
                 f"{compact(tmpl_entries[:5])}")
        template_ref = f"{chosen_tmpl.get('library')}.{chosen_tmpl.get('name')}"
        builder.note("search_graphics_library(template)",
                     total_count=tmpl_data.get("total_count"), chosen=template_ref,
                     source_project=chosen_tmpl.get("source_project"))
        log(f"[search template] chose {template_ref} "
            f"(source={chosen_tmpl.get('source_project')})")

        pools = {}
        pool_seen = set()
        for pool_name, query in (("pump", "pump"), ("valve", "valve"),
                                 ("motor", "motor"), ("fan", "fan")):
            data = search(f"search_graphics_library({query})", {
                "project_name": PROJECT, "query": query, "kind": "symbol", "limit": 500})
            entries = data.get("entries") or []
            log(f"[search {query}] total_count={data.get('total_count')} entries={len(entries)}")
            uniq = []
            for e in entries:
                key = (str(e.get("library")).lower(), str(e.get("name")).lower())
                if key not in pool_seen:
                    pool_seen.add(key)
                    uniq.append(e)
            pools[pool_name] = (pools.get(pool_name) or []) + uniq
        agitator_pool = pools.get("motor", []) + pools.get("fan", [])

        off_tokens = ["off", "stop", "closed", "grey", "gray", "red"]
        on_tokens = ["_on", "-on", "run", "open", "green"]
        pump_pairs = rank_symbol_pairs(
            pools.get("pump", []), off_tokens, on_tokens,
            prefer=("pumps_base_large", "left_grey", "pumps_base_large", "left_green"))
        valve_pairs = rank_symbol_pairs(pools.get("valve", []), off_tokens, on_tokens)
        agitator_pairs = rank_symbol_pairs(agitator_pool, off_tokens, on_tokens)
        for label, pairs in (("pump", pump_pairs), ("valve", valve_pairs),
                             ("agitator", agitator_pairs)):
            log(f"[pairs {label}] candidates={len(pairs)} top: "
                f"{compact([(p[1] + '@' + p[0], p[3] + '@' + p[2]) for p in pairs[:4]], 800)}")
        if not pump_pairs or not valve_pairs or not agitator_pairs:
            fail(f"symbol pair ranking empty: pump={len(pump_pairs)} "
                 f"valve={len(valve_pairs)} agitator={len(agitator_pairs)}")
        report["symbol_pairs_top"] = {
            "pump": [list(p) for p in pump_pairs[:3]],
            "valve": [list(p) for p in valve_pairs[:3]],
            "agitator": [list(p) for p in agitator_pairs[:3]],
        }

        # ---- Pack, then Studio-first graphics session ------------------
        packed = builder.data("pack_project", "pack_project",
                              {"project_name": PROJECT}, timeout=900)
        builder.note("pack_project", removed_records=packed.get("removed_records"),
                     indexes_rebuilt=packed.get("indexes_rebuilt"))
        log(f"[pack #1] removed_records={packed.get('removed_records')} "
            f"rebuilt={packed.get('indexes_rebuilt')}")

        def launch_studio_first(label):
            before = set(citect_processes())
            proc = subprocess.Popen([STUDIO_EXE], cwd=str(Path(STUDIO_EXE).parent))
            log(f"[{label}] CitectIDE.exe launched PID={proc.pid} (raw path, no -i)")
            deadline = time.time() + 90
            while time.time() < deadline:
                now = citect_processes()
                if any(n == "ctdraw32.exe" for n in now.values()):
                    break
                if proc.poll() is not None and not (set(now) - before):
                    break
                time.sleep(1.0)
            log(f"[{label}] Citect processes after launch: {citect_processes()}")
            dismiss_until_quiet(max_s=15)
            time.sleep(2)
            return proc

        def call_gfx(step, tool, arguments, timeout=900):
            """Graphics call with modal-dialog dismissal + mismatch retry
            (proven CoolingLoopV3 lane)."""
            for attempt in range(1, 5):
                env, raw = builder.call(f"{step}(attempt{attempt})", tool, arguments,
                                        timeout=timeout, expect_ok=False)
                if env.get("ok"):
                    return env, raw
                err = env.get("error") or {}
                code = err.get("code", "")
                msg = str(err.get("message") or "")
                log(f"[{step} attempt{attempt}] [{code}] {msg[:250]}")
                if code == "builder_project_mismatch" and attempt < 4:
                    log(f"[{step}] closing mismatched session; bridge will "
                        f"self-launch to {PROJECT}")
                    close_citect_sessions(f"{step} mismatch recovery")
                    time.sleep(3)
                    continue
                if code == "builder_modal_dialog" and attempt < 4:
                    dismiss_until_quiet(max_s=20)
                    time.sleep(2)
                    continue
                if "timed out" in msg.lower() and attempt < 4:
                    dismiss_until_quiet(max_s=15)
                    time.sleep(2)
                    continue
                if code == "internal_error" and attempt < 4:
                    log(f"[{step}] retrying after internal_error (stale COM reset)")
                    dismiss_until_quiet(max_s=15)
                    time.sleep(5)
                    continue
                fail(f"{step} FAILED after attempts: {code}: {msg} "
                     f"details={compact(err.get('details'), 1500)}")
            fail(f"{step}: unreachable retry state")

        studio_proc = launch_studio_first("studio-first #1")

        create_env_holder = []

        def create_page_once():
            env, _ = builder.call(
                "create_graphics_page", "create_graphics_page", {
                    "project_name": PROJECT, "page_name": PAGE,
                    "template_name": template_ref, "overwrite": True,
                }, timeout=900, expect_ok=False)
            create_env_holder.append(env)
            return env

        page_created = False
        for attempt in range(1, 5):
            env = create_page_once()
            if env.get("ok"):
                page_created = True
                builder.note("create_graphics_page",
                             summary=compact(env.get("data") or {}))
                break
            err = env.get("error") or {}
            code = err.get("code", "")
            msg = str(err.get("message") or "")
            log(f"[create_graphics_page attempt{attempt}] [{code}] {msg[:250]}")
            if code == "builder_project_mismatch" and attempt < 4:
                log("[create] closing mismatched Studio session; bridge "
                    "self-launch will ProjectSelect ReactorAnimV31")
                close_citect_sessions("create mismatch recovery")
                studio_proc = None
                time.sleep(3)
                continue
            if code == "builder_modal_dialog" and attempt < 4:
                dismiss_until_quiet(max_s=25)
                time.sleep(2)
                continue
            if code == "internal_error" and attempt < 4:
                log("[create] retrying after internal_error (stale COM reset)")
                dismiss_until_quiet(max_s=15)
                time.sleep(5)
                continue
            if "timed out" in msg.lower() and attempt < 4:
                dismiss_until_quiet(max_s=15)
                pages_data = builder.data(
                    "list_graphics_pages(check)", "list_graphics_pages",
                    {"project_name": PROJECT, "limit": 500}, timeout=300)
                found = [p for p in (pages_data.get("pages") or [])
                         if str(p.get("name", "")).lower() == PAGE.lower()
                         and (p.get("has_file") or p.get("has_pages_row"))]
                if found:
                    log(f"[create] page persisted despite timeout (attempt {attempt})")
                    page_created = True
                    break
                time.sleep(2)
                continue
            fail(f"create_graphics_page FAILED [{code}]: {msg} "
                 f"details={compact(err.get('details'), 1500)}")
        if not page_created:
            fail("create_graphics_page never succeeded")
        log(f"[create_graphics_page] ok {compact((create_env_holder[-1].get('data') or {}))}")

        # Inspect the fresh template page to pick a clean content band.
        insp_env, _ = call_gfx("inspect_graphics_page(template)", "inspect_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE}, timeout=900)
        insp0 = insp_env.get("data") or {}
        objs0 = insp0.get("objects") or []
        template_ans = {o.get("an") for o in objs0 if isinstance(o, dict)}
        log(f"[inspect template] {len(objs0)} objects")
        for o in objs0[:40]:
            log(f"  template an={o.get('an')} type={o.get('object_type')} "
                f"x={o.get('x')} y={o.get('y')} w={o.get('width')} h={o.get('height')}")

        top_band_bottom = 150.0
        for o in objs0:
            oy, oh = num(o.get("y")), num(o.get("height"))
            if oy < 250 and oy + oh > top_band_bottom:
                top_band_bottom = oy + oh
        content_top = int(min(320, max(170, top_band_bottom + 20)))
        bottom_limit = 1060
        for o in objs0:
            oy = num(o.get("y"))
            if oy >= 900:
                bottom_limit = min(bottom_limit, int(oy))
        log(f"[layout] content_top={content_top} bottom_limit={bottom_limit}")

        T = content_top
        vessel_top = T + 590
        vessel_h = int(min(280, bottom_limit - 10 - vessel_top))
        if vessel_h < 160:
            fail(f"layout overflow: vessel height {vessel_h} too small "
                 f"(content_top={content_top} bottom_limit={bottom_limit})")
        log(f"[layout] T={T} vessel_top={vessel_top} vessel_h={vessel_h} "
            f"vessel_bottom={vessel_top + vessel_h}")

        # ---- Place the 3 Symbol Sets (per-set pair retries) -------------
        def place_symbol_set(label, tag, pairs, x, y):
            for attempt, pair in enumerate(pairs[:6], start=1):
                op = {"kind": "place_symbol_set", "x": x, "y": y,
                      "mode": "on_off", "expressions": [tag],
                      "symbols": [
                          {"state_index": 0, "library_name": pair[0],
                           "symbol_name": pair[1]},
                          {"state_index": 1, "library_name": pair[2],
                           "symbol_name": pair[3]}]}
                env, _ = builder.call(
                    f"place_symbol_set({label} attempt{attempt})",
                    "mutate_graphics_page",
                    {"project_name": PROJECT, "page_name": PAGE, "operations": [op]},
                    timeout=900, expect_ok=False)
                if env.get("ok"):
                    applied = (env.get("data") or {}).get("applied") or []
                    an = applied_an(applied, 0)
                    if an is None:
                        fail(f"place_symbol_set({label}) applied without AN: {compact(applied)}")
                    log(f"[symbolset {label}] attempt{attempt} OK off={pair[1]}@{pair[0]} "
                        f"on={pair[3]}@{pair[2]} AN={an}")
                    return an, pair
                err = env.get("error") or {}
                log(f"[symbolset {label} attempt{attempt}] FAILED "
                    f"[{err.get('code')}] {str(err.get('message'))[:250]}; trying next pair")
                dismiss_until_quiet(max_s=10, quiet_s=2)
                time.sleep(2)
            fail(f"place_symbol_set({label}): no pair could be placed "
                 f"(tried {min(6, len(pairs))})")

        # DrawSymbolSet anchors at the symbol BOTTOM (live-proven run 1:
        # requested y=422 placed bottoms at ~428 with tops 346..368), so
        # request y=T+345 to sit the glyphs below the T+210 labels.
        an_pump, pair_pump = place_symbol_set("pump", TAG_PUMP, pump_pairs, 150, T + 345)
        an_valve, pair_valve = place_symbol_set("valve", TAG_VALVE, valve_pairs, 750, T + 345)
        an_agitator, pair_agitator = place_symbol_set(
            "agitator", TAG_AGITATOR, agitator_pairs, 1350, T + 345)
        chosen_pairs = {"pump": pair_pump, "valve": pair_valve, "agitator": pair_agitator}
        report["symbol_sets"] = {
            k: {"off": f"{v[1]}@{v[0]}", "on": f"{v[3]}@{v[2]}"}
            for k, v in chosen_pairs.items()}

        # ---- Place primitives (header, banner, vessel, controls) -------
        ops = []
        op_index = {}

        def add_op(key, op):
            op_index[key] = len(ops)
            ops.append(op)

        add_op("header", {"kind": "place_primitive", "primitive_type": "rectangle",
                          "x": 60, "y": T, "width": 1800, "height": 56})
        add_op("title", {"kind": "place_primitive", "primitive_type": "text",
                         "x": 80, "y": T + 6, "width": 1700, "height": 44,
                         "text": TITLE_TEXT})
        add_op("banner", {"kind": "place_primitive", "primitive_type": "rectangle",
                          "x": 60, "y": T + 66, "width": 900, "height": 78})
        add_op("statetext", {"kind": "place_primitive", "primitive_type": "text",
                             "x": 980, "y": T + 66, "width": 880, "height": 78,
                             "text": "IDLE - STANDBY"})
        add_op("temp_label", {"kind": "place_primitive", "primitive_type": "text",
                              "x": 60, "y": T + 154, "width": 300, "height": 42,
                              "text": "REACTOR TEMP"})
        add_op("temp_num", {"kind": "place_primitive", "primitive_type": "number_display",
                            "x": 380, "y": T + 154, "width": 220, "height": 42,
                            "text": TAG_TEMP})
        add_op("temp_units", {"kind": "place_primitive", "primitive_type": "text",
                              "x": 620, "y": T + 154, "width": 220, "height": 42,
                              "text": "degC"})
        for key, label, x in (("lbl_pump", "FEED PUMP", 150),
                              ("lbl_valve", "INLET VALVE", 750),
                              ("lbl_agitator", "AGITATOR", 1350)):
            add_op(key, {"kind": "place_primitive", "primitive_type": "text",
                         "x": x, "y": T + 210, "width": 420, "height": 40,
                         "text": label})
        add_op("btn_pump", {"kind": "place_primitive", "primitive_type": "button",
                            "x": 150, "y": T + 472, "width": 380, "height": 58,
                            "text": "TOGGLE PUMP"})
        add_op("btn_valve", {"kind": "place_primitive", "primitive_type": "button",
                             "x": 560, "y": T + 472, "width": 380, "height": 58,
                             "text": "TOGGLE VALVE"})
        add_op("btn_agitator", {"kind": "place_primitive", "primitive_type": "button",
                                "x": 970, "y": T + 472, "width": 380, "height": 58,
                                "text": "TOGGLE AGITATOR"})
        add_op("lbl_level", {"kind": "place_primitive", "primitive_type": "text",
                             "x": 150, "y": T + 545, "width": 420, "height": 40,
                             "text": "REACTOR LEVEL"})
        add_op("vessel", {"kind": "place_primitive", "primitive_type": "rectangle",
                          "x": 150, "y": vessel_top, "width": 220, "height": vessel_h})
        add_op("level_num", {"kind": "place_primitive", "primitive_type": "number_display",
                             "x": 400, "y": vessel_top, "width": 220, "height": 45,
                             "text": TAG_LEVEL})
        add_op("level_units", {"kind": "place_primitive", "primitive_type": "text",
                               "x": 400, "y": vessel_top + 52, "width": 220, "height": 40,
                               "text": "% full"})
        add_op("lbl_move", {"kind": "place_primitive", "primitive_type": "text",
                            "x": 700, "y": T + 545, "width": 420, "height": 40,
                            "text": "LEVEL POINTER"})
        add_op("track", {"kind": "place_primitive", "primitive_type": "rectangle",
                         "x": 700, "y": vessel_top + 10, "width": 340, "height": 34})
        add_op("marker", {"kind": "place_primitive", "primitive_type": "ellipse",
                          "x": 700, "y": vessel_top + 2, "width": 50, "height": 50})
        add_op("mode_label", {"kind": "place_primitive", "primitive_type": "text",
                              "x": 700, "y": vessel_top + 80, "width": 300, "height": 42,
                              "text": "MODE CODE"})
        add_op("mode_num", {"kind": "place_primitive", "primitive_type": "number_display",
                            "x": 1020, "y": vessel_top + 80, "width": 180, "height": 42,
                            "text": TAG_MODE})
        add_op("lbl_slider", {"kind": "place_primitive", "primitive_type": "text",
                              "x": 700, "y": vessel_top + 140, "width": 420, "height": 40,
                              "text": "SETPOINT SLIDER"})
        add_op("rail", {"kind": "place_primitive", "primitive_type": "rectangle",
                        "x": 700, "y": vessel_top + 190, "width": 340, "height": 34})
        add_op("handle", {"kind": "place_primitive", "primitive_type": "rectangle",
                          "x": 700, "y": vessel_top + 182, "width": 50, "height": 50})
        add_op("sp_num", {"kind": "place_primitive", "primitive_type": "number_display",
                          "x": 1060, "y": vessel_top + 182, "width": 220, "height": 50,
                          "text": TAG_SETPOINT})

        batch_env, _ = call_gfx("mutate_graphics_page(placements)",
                                "mutate_graphics_page", {
                                    "project_name": PROJECT, "page_name": PAGE,
                                    "operations": ops}, timeout=900)
        data1 = batch_env.get("data") or {}
        applied = data1.get("applied") or []
        builder.note("mutate_graphics_page(placements)(attempt1)",
                     applied=applied, saved=data1.get("saved"),
                     result_warnings=data1.get("warnings"))
        log(f"[mutate placements] applied={len(applied)}/{len(ops)} "
            f"saved={data1.get('saved')} warnings={compact(data1.get('warnings'))}")
        if len(applied) != len(ops):
            fail(f"placement count mismatch {len(applied)} vs {len(ops)}: {compact(applied, 2000)}")

        an_by_key = {}
        for key, pos in op_index.items():
            an = applied_an(applied, pos)
            if an is None:
                fail(f"could not map AN for op {key} (pos {pos}); applied={compact(applied, 2000)}")
            an_by_key[key] = an
        an_by_key.update({"sym_pump": an_pump, "sym_valve": an_valve,
                          "sym_agitator": an_agitator})
        log(f"[mutate placements] AN map: {an_by_key}")

        def set_props(step, op_list):
            env, _ = call_gfx(step, "mutate_graphics_page", {
                "project_name": PROJECT, "page_name": PAGE,
                "operations": op_list}, timeout=900)
            log(f"[{step}] ok warnings={compact(env.get('warnings'))}")
            return env

        # Header bar + title TrueColors.
        set_props("mutate(header+title)", [
            {"kind": "set_properties", "an": an_by_key["header"],
             "properties": {"fill_color": "#0F172A"}},
            {"kind": "set_properties", "an": an_by_key["title"],
             "properties": {"text_color": "#38BDF8"}},
        ])

        # Vessel: static TrueColor + dynamic fill level (V31 proven combo).
        set_props("mutate(vessel fill_level)", [
            {"kind": "set_properties", "an": an_by_key["vessel"],
             "properties": {
                 "fill_color": "#06B6D4",
                 "fill_level": {
                     "expression": TAG_LEVEL, "range_enabled": True,
                     "range_min": 0.0, "range_max": 100.0,
                     "offset_min": 0, "offset_max": 100,
                     "direction": "up", "background_color": "#1E293B"}}},
        ])

        # Banner: 3-band threshold fill colour on R101_Temp_C. Limit
        # values are percentages of the 0..100 animation range (Citect
        # Graphics Builder semantics), so 50/80 here are the 50 C / 80 C
        # cutoffs: <50 green, >=50 amber, >=80 red flashing yellow.
        # Plus momentary-run touch down/up and access (V31 proven shape).
        set_props("mutate(banner threshold+touch+access)", [
            {"kind": "set_properties", "an": an_by_key["banner"],
             "properties": {
                 "fill_color_animation": {
                     "mode": "threshold",
                     "expressions": [TAG_TEMP],
                     "range_enabled": True, "range_min": 0.0, "range_max": 100.0,
                     "states": [
                         {"index": 0, "color": "#22C55E",
                          "limit": 50, "operator": "<"},
                         {"index": 1, "color": "#F59E0B",
                          "limit": 50, "operator": ">="},
                         {"index": 2,
                          "color": {"color": "#EF4444", "flash_color": "#FACC15"},
                          "limit": 80, "operator": ">="}]},
                 "touch": {
                     "down": {"expression": f"{TAG_PUMP} = 1",
                              "log_message": "Reactor banner momentary run start"},
                     "up": {"expression": f"{TAG_PUMP} = 0",
                            "log_message": "Reactor banner momentary run stop"}},
                 "access": {
                     "name": "R101StatusBanner",
                     "description": "Reactor temperature threshold status banner",
                     "tooltip": "Reactor temperature status",
                     "disable": {"expression": "R101_Temp_C > 110",
                                 "insufficient_privilege": False, "style": "grayed"}}}},
        ])

        # State text: display states bound to the feed pump coil.
        set_props("mutate(display_states)", [
            {"kind": "set_properties", "an": an_by_key["statetext"],
             "properties": {
                 "text_color": "#0F172A",
                 "display_states": {
                     "mode": "on_off",
                     "expressions": [TAG_PUMP],
                     "states": [
                         {"index": 0, "text": "IDLE - STANDBY"},
                         {"index": 1, "text": "ACTIVE - REACTING"}]}}},
        ])

        # Movement pointer + interactive setpoint slider handle.
        set_props("mutate(movement+slider)", [
            {"kind": "set_properties", "an": an_by_key["marker"],
             "properties": {
                 "movement": {"horizontal": {
                     "expression": TAG_LEVEL, "range_enabled": True,
                     "range_min": 0.0, "range_max": 100.0,
                     "offset_min": 0, "offset_max": 220}}}},
            {"kind": "set_properties", "an": an_by_key["handle"],
             "properties": {
                 "slider": {"horizontal": {
                     "expression": TAG_SETPOINT, "continuous_update": True,
                     "offset_min": 0, "offset_max": 220}}}},
        ])

        # Numeric readouts (CoolingLoopV3 proven lane + slim fallback).
        number_ops = []
        for key, tag, is_real in (("temp_num", TAG_TEMP, True),
                                  ("level_num", TAG_LEVEL, True),
                                  ("mode_num", TAG_MODE, False),
                                  ("sp_num", TAG_SETPOINT, False)):
            props = {"display_value": tag}
            if is_real:
                props["display_value_type"] = "numeric"
            number_ops.append({"kind": "set_properties", "an": an_by_key[key],
                               "properties": props})
        batch_env2, _ = builder.call(
            "mutate_graphics_page(numbers)", "mutate_graphics_page", {
                "project_name": PROJECT, "page_name": PAGE,
                "operations": number_ops}, timeout=900, expect_ok=False)
        if batch_env2.get("ok"):
            log(f"[mutate numbers] ok warnings={compact(batch_env2.get('warnings'))}")
        else:
            err = batch_env2.get("error") or {}
            log(f"[mutate numbers] combined [{err.get('code')}] failed; per-op fallback")
            for i, op in enumerate(number_ops):
                env_i, _ = builder.call(
                    f"mutate_graphics_page(numbers op{i})", "mutate_graphics_page", {
                        "project_name": PROJECT, "page_name": PAGE,
                        "operations": [op]}, timeout=900, expect_ok=False)
                if not env_i.get("ok"):
                    slim = json.loads(json.dumps(op))
                    slim.get("properties", {}).pop("display_value_type", None)
                    env_i, _ = builder.call(
                        f"mutate_graphics_page(numbers op{i} slim)",
                        "mutate_graphics_page", {
                            "project_name": PROJECT, "page_name": PAGE,
                            "operations": [slim]}, timeout=900, expect_ok=False)
                if not env_i.get("ok"):
                    fail(f"number op{i} failed: {compact(env_i, 1500)}")
                log(f"[mutate numbers] op{i} ok")

        # Toggle buttons: multi-action touch down + access metadata.
        button_ops = []
        for key, tag, name, desc, tip in (
                ("btn_pump", TAG_PUMP, "BtnTogglePump",
                 "Toggle reactor feed pump run coil",
                 "Toggle feed pump (R101_FeedPump_Run)"),
                ("btn_valve", TAG_VALVE, "BtnToggleValve",
                 "Toggle reactor inlet valve open coil",
                 "Toggle inlet valve (R101_InletValve_Open)"),
                ("btn_agitator", TAG_AGITATOR, "BtnToggleAgitator",
                 "Toggle reactor agitator run coil",
                 "Toggle agitator (R101_Agitator_Run)")):
            button_ops.append({"kind": "set_properties", "an": an_by_key[key],
                               "properties": {
                                   "touch": {"down": {
                                       "expression": f"{tag} = NOT {tag}",
                                       "log_message": f"Reactor toggle {tag}"}},
                                   "access": {"name": name, "description": desc,
                                              "tooltip": tip}}})
        set_props("mutate(buttons touch+access)", button_ops)

        # ---- Inspect + assert every V3.1 block --------------------------
        insp_env, _ = call_gfx("inspect_graphics_page", "inspect_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE}, timeout=900)
        insp = insp_env.get("data") or {}
        objects = insp.get("objects") or []
        report["graphics_objects"] = objects
        log(f"[inspect] total={len(objects)} objects")
        for o in objects:
            log(f"  obj an={o.get('an')} type={o.get('object_type')} "
                f"x={o.get('x')} y={o.get('y')} w={o.get('width')} h={o.get('height')} "
                f"text={str(o.get('text'))[:50]!r}")

        def require_obj(key):
            obj = by_an(objects, an_by_key[key])
            if obj is None:
                fail(f"inspect: object for {key} (AN {an_by_key[key]}) missing")
            return obj

        def require_block(obj, block, key):
            sub = obj.get(block) if isinstance(obj, dict) else None
            if not isinstance(sub, dict):
                fail(f"inspect {key}: missing {block} block; got {compact(obj, 1200)}")
            return sub

        inspect_summary = {}

        for label, key, tag in (("pump", "sym_pump", TAG_PUMP),
                                ("valve", "sym_valve", TAG_VALVE),
                                ("agitator", "sym_agitator", TAG_AGITATOR)):
            obj = require_obj(key)
            ss = require_block(obj, "symbol_set", key)
            if ss.get("mode") != "on_off":
                fail(f"inspect {key}: symbol_set.mode={ss.get('mode')!r} != on_off")
            exprs = ss.get("expressions") or []
            if not exprs or str(exprs[0]).lower() != tag.lower():
                fail(f"inspect {key}: symbol_set expressions={exprs} != [{tag}]")
            frames = ss.get("symbols") or []
            f0, f1 = state_by_index(frames, 0), state_by_index(frames, 1)
            pair = chosen_pairs[label]
            if f0 is None or f1 is None:
                fail(f"inspect {key}: frames 0/1 must round-trip; got {compact(frames, 1000)}")
            if str(f0.get("symbol_name")).lower() != pair[1].lower() or \
                    str(f1.get("symbol_name")).lower() != pair[3].lower():
                fail(f"inspect {key}: frames {f0.get('symbol_name')}@"
                     f"{f0.get('library_name')} / {f1.get('symbol_name')}@"
                     f"{f1.get('library_name')} != chosen {pair[1]}@{pair[0]} / {pair[3]}@{pair[2]}")
            inspect_summary[f"symbol_set_{label}"] = {
                "mode": ss.get("mode"), "expression": exprs[0],
                "frame0": f"{f0.get('symbol_name')}@{f0.get('library_name')}",
                "frame1": f"{f1.get('symbol_name')}@{f1.get('library_name')}"}
            log(f"[inspect symbol_set {label}] on_off {tag} "
                f"{f0.get('symbol_name')}@{f0.get('library_name')} -> "
                f"{f1.get('symbol_name')}@{f1.get('library_name')} OK")

        vessel_obj = require_obj("vessel")
        fl = require_block(vessel_obj, "fill_level", "vessel")
        if fl.get("expression") != TAG_LEVEL or fl.get("direction") != "up" \
                or num(fl.get("range_max")) != 100.0 \
                or color_hex(fl.get("background_color")) != "#1E293B":
            fail(f"inspect vessel fill_level mismatch: {compact(fl, 1000)}")
        if str(vessel_obj.get("fill_color_hex") or "").upper() != "#06B6D4":
            fail(f"inspect vessel fill_color_hex={vessel_obj.get('fill_color_hex')!r} != #06B6D4")
        inspect_summary["vessel"] = {"fill_level": fl, "fill_color_hex": vessel_obj.get("fill_color_hex")}
        log("[inspect vessel] fill_level up 0..100 bg #1E293B + fill #06B6D4 OK")

        banner_obj = require_obj("banner")
        fa = require_block(banner_obj, "fill_color_animation", "banner")
        if fa.get("mode") != "threshold":
            fail(f"inspect banner: fill_color_animation.mode={fa.get('mode')!r} != threshold")
        fa_states = fa.get("states") or []
        fa2 = state_by_index(fa_states, 2)
        if fa2 is None:
            fail(f"inspect banner: threshold state 2 (>=80 red) must round-trip; states={compact(fa_states, 1200)}")
        if color_hex(fa2.get("color")) != "#EF4444" or int(num(fa2.get("limit"))) != 80 \
                or fa2.get("operator") != ">=":
            fail(f"inspect banner state2 mismatch: {compact(fa2, 800)}")
        flash = fa2.get("color", {}).get("flash_color") if isinstance(fa2.get("color"), dict) else None
        fa0, fa1 = state_by_index(fa_states, 0), state_by_index(fa_states, 1)
        inspect_summary["banner_threshold"] = {
            "state0": fa0, "state1": fa1, "state2": fa2, "flash_color": flash}
        log(f"[inspect banner] threshold state2 #EF4444 >=80 OK (flash={flash}); "
            f"state0={color_hex(fa0.get('color')) if fa0 else '(absent per ADR-0020 §6 tolerance)'} "
            f"state1={color_hex(fa1.get('color')) if fa1 else '(absent)'}")
        touch = require_block(banner_obj, "touch", "banner")
        down = touch.get("down") or {}
        up = touch.get("up") or {}
        if down.get("expression") != f"{TAG_PUMP} = 1" or up.get("expression") != f"{TAG_PUMP} = 0":
            fail(f"inspect banner touch mismatch: {compact(touch, 1000)}")
        access = require_block(banner_obj, "access", "banner")
        if access.get("name") != "R101StatusBanner" \
                or "temperature" not in str(access.get("tooltip") or "").lower() \
                or (access.get("disable") or {}).get("expression") != "R101_Temp_C > 110" \
                or (access.get("disable") or {}).get("style") != "grayed":
            fail(f"inspect banner access mismatch: {compact(access, 1000)}")
        inspect_summary["banner_touch_access"] = {"touch": touch, "access": access}
        log("[inspect banner] touch down/up + access name/tooltip/disable OK")

        state_obj = require_obj("statetext")
        ds = require_block(state_obj, "display_states", "statetext")
        if ds.get("mode") != "on_off":
            fail(f"inspect statetext: display_states.mode={ds.get('mode')!r} != on_off")
        ds0 = state_by_index(ds.get("states") or [], 0)
        ds1 = state_by_index(ds.get("states") or [], 1)
        if not ds0 or ds0.get("text") != "IDLE - STANDBY" \
                or not ds1 or ds1.get("text") != "ACTIVE - REACTING":
            fail(f"inspect statetext display_states mismatch: {compact(ds, 1000)}")
        if str(state_obj.get("text_color_hex") or "").upper() != "#0F172A":
            fail(f"inspect statetext text_color_hex={state_obj.get('text_color_hex')!r} != #0F172A")
        inspect_summary["display_states"] = ds
        log("[inspect statetext] display_states IDLE - STANDBY / ACTIVE - REACTING OK")

        marker_obj = require_obj("marker")
        mv = require_block(marker_obj, "movement", "marker")
        mvh = mv.get("horizontal") or {}
        if mvh.get("expression") != TAG_LEVEL or int(num(mvh.get("offset_max"))) != 220 \
                or num(mvh.get("range_max")) != 100.0:
            fail(f"inspect marker movement.horizontal mismatch: {compact(mvh, 800)}")
        inspect_summary["movement"] = mvh
        log("[inspect marker] movement.horizontal Level 0..100 -> 0..220px OK")

        handle_obj = require_obj("handle")
        sl = require_block(handle_obj, "slider", "handle")
        slh = sl.get("horizontal") or {}
        if slh.get("expression") != TAG_SETPOINT or int(num(slh.get("offset_max"))) != 220:
            fail(f"inspect handle slider.horizontal mismatch: {compact(slh, 800)}")
        inspect_summary["slider"] = slh
        log("[inspect handle] slider.horizontal Setpoint offsets 0..220 OK")

        title_obj = require_obj("title")
        if str(title_obj.get("text_color_hex") or "").upper() != "#38BDF8":
            fail(f"inspect title text_color_hex={title_obj.get('text_color_hex')!r} != #38BDF8")
        header_obj = require_obj("header")
        if str(header_obj.get("fill_color_hex") or "").upper() != "#0F172A":
            fail(f"inspect header fill_color_hex={header_obj.get('fill_color_hex')!r} != #0F172A")
        inspect_summary["header_title"] = {
            "header_fill": header_obj.get("fill_color_hex"),
            "title_text_color": title_obj.get("text_color_hex")}
        log("[inspect header/title] TrueColor #0F172A bar + #38BDF8 title OK")

        for key, tag, name in (("btn_pump", TAG_PUMP, "BtnTogglePump"),
                               ("btn_valve", TAG_VALVE, "BtnToggleValve"),
                               ("btn_agitator", TAG_AGITATOR, "BtnToggleAgitator")):
            btn = require_obj(key)
            bt = require_block(btn, "touch", key)
            bdown = (bt.get("down") or {}).get("expression") or ""
            if bdown != f"{tag} = NOT {tag}":
                fail(f"inspect {key}: touch.down={bdown!r} != '{tag} = NOT {tag}'")
            ba = require_block(btn, "access", key)
            if ba.get("name") != name or not str(ba.get("tooltip") or ""):
                fail(f"inspect {key}: access mismatch: {compact(ba, 800)}")
            inspect_summary[f"button_{key}"] = {"touch": bt, "access": ba}
            log(f"[inspect {key}] touch.down toggle + access {name} OK")

        # Zero-overlap assert over placed objects. Whitelisted intentional
        # layering: header bar behind title text, movement marker on its
        # track, slider handle on its rail.
        placed = [o for o in objects if isinstance(o, dict) and o.get("an") not in template_ans]
        boxes = []
        for o in placed:
            w, h = num(o.get("width")), num(o.get("height"))
            if w > 0 and h > 0:
                boxes.append((o.get("an"), num(o.get("x")), num(o.get("y")),
                              num(o.get("x")) + w, num(o.get("y")) + h))
        whitelist = {
            frozenset((an_by_key["header"], an_by_key["title"])),
            frozenset((an_by_key["track"], an_by_key["marker"])),
            frozenset((an_by_key["rail"], an_by_key["handle"])),
        }
        hits = []
        for i in range(len(boxes)):
            for j in range(i + 1, len(boxes)):
                a, b = boxes[i], boxes[j]
                if a[1] < b[3] and b[1] < a[3] and a[2] < b[4] and b[2] < a[4]:
                    if frozenset((a[0], b[0])) not in whitelist:
                        hits.append((a[0], b[0]))
        inspect_summary["placed_count"] = len(placed)
        inspect_summary["non_whitelisted_overlaps"] = hits
        log(f"[inspect overlaps] placed={len(placed)} boxes={len(boxes)} "
            f"non-whitelisted overlaps={hits}")
        if hits:
            fail(f"placed objects overlap outside the whitelisted layering pairs: {hits}")
        report["inspect_summary"] = inspect_summary

        # ---- Builder preview -------------------------------------------
        prev_env, prev_raw = call_gfx("preview_graphics_page", "preview_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE, "mode": "full"}, timeout=900)
        prev_data = prev_env.get("data") or {}
        preview_info = {
            "capture_source": prev_data.get("capture_source"),
            "mime_type": prev_data.get("mime_type"),
            "width": prev_data.get("width"), "height": prev_data.get("height"),
        }
        builder.note("preview_graphics_page", **preview_info)
        decoded = extract_image_bytes(prev_raw)
        if decoded is None:
            fail("preview returned no image block")
        BUILDER_PREVIEW_PNG.write_bytes(decoded)
        dims = png_dimensions(decoded)
        preview_info.update({"status": "saved", "bytes": len(decoded),
                             "png_dims": list(dims) if dims else None,
                             "path": str(BUILDER_PREVIEW_PNG)})
        report["builder_preview"] = preview_info
        builder.records[-1].update(preview_info)
        log(f"[preview] saved {BUILDER_PREVIEW_PNG} bytes={len(decoded)} png_dims={dims}")
        if dims is None:
            fail(f"preview image is not a PNG (magic={decoded[:8].hex()})")

        # ---- Close, startup params, pack, compile -----------------------
        if not close_citect_sessions("before startup params"):
            fail("Citect processes still running before bulk_upsert_parameters")

        params_env, _ = builder.call("bulk_upsert_parameters", "bulk_upsert_parameters", {
            "project_name": PROJECT,
            "parameters": [
                {"section": "Page", "name": "Startup", "value": PAGE,
                 "comment": "ReactorAnimV31 startup page"},
                {"section": "MultiMonitors", "name": "StartupPageScreen1", "value": PAGE,
                 "comment": "ReactorAnimV31 SA screen-1 startup page"},
            ]}, timeout=600, expect_ok=False)
        warnings = params_env.get("warnings") or []
        builder.note("bulk_upsert_parameters", summary=compact(params_env.get("data") or {}),
                     warnings=warnings)
        log(f"[params] ok={params_env.get('ok')} warnings={warnings}")
        if not params_env.get("ok"):
            fail(f"bulk_upsert_parameters FAILED: {compact(params_env, 1500)}")
        bad = [w for w in warnings if "startup_page_not_found" in str(w).lower()]
        if bad:
            fail(f"startup_page_not_found warnings present: {bad}")

        packed2 = builder.data("pack_project(pack#2)", "pack_project",
                               {"project_name": PROJECT}, timeout=900)
        log(f"[pack #2] removed_records={packed2.get('removed_records')}")

        studio_proc = launch_studio_first("studio-first #2")

        compile_data = None
        for attempt in range(1, 5):
            env_c, _ = builder.call(
                f"compile_project(attempt{attempt})", "compile_project", {
                    "project_name": PROJECT, "pack_first": False},
                timeout=1200, expect_ok=False)
            if env_c.get("ok"):
                compile_data = env_c.get("data") or {}
                builder.note(f"compile_project(attempt{attempt})",
                             success=compile_data.get("success"),
                             diagnostic_count=compile_data.get("diagnostic_count"),
                             diagnostics=compile_data.get("diagnostics"))
                break
            err = env_c.get("error") or {}
            code = err.get("code", "")
            msg = str(err.get("message") or "")
            log(f"[compile attempt{attempt}] [{code}] {msg[:250]}")
            if code == "builder_project_mismatch" and attempt < 4:
                close_citect_sessions("compile mismatch recovery")
                studio_proc = None
                time.sleep(3)
                continue
            if code == "builder_modal_dialog" and attempt < 4:
                dismiss_until_quiet(max_s=20)
                time.sleep(2)
                continue
            if code == "internal_error" and attempt < 4:
                log("[compile] retrying after internal_error (stale COM reset)")
                dismiss_until_quiet(max_s=15)
                time.sleep(5)
                continue
            fail(f"compile_project FAILED [{code}]: {msg} "
                 f"details={compact(err.get('details'), 1500)}")
        if compile_data is None:
            fail("compile_project never returned data")
        diagnostics = compile_data.get("diagnostics") or []
        blocking = [d for d in diagnostics
                    if str(d.get("severity", "")).upper() in ("ERROR", "FATAL")]
        report["compile"] = {
            "success": compile_data.get("success"),
            "diagnostic_count": compile_data.get("diagnostic_count"),
            "blocking": blocking,
        }
        log(f"[compile] success={compile_data.get('success')} "
            f"diagnostics={compile_data.get('diagnostic_count')} blocking={blocking}")
        for d in diagnostics:
            log(f"  DIAG {compact(d, 800)}")
        if not compile_data.get("success"):
            fail(f"compile success != true: {compact(compile_data, 2000)}")
        if blocking:
            fail(f"compile has ERROR/FATAL diagnostics: {compact(blocking, 1500)}")
        if int(compile_data.get("diagnostic_count") or len(diagnostics)) != 0:
            fail(f"compile diagnostics != 0: {compact(diagnostics, 1500)}")

        # ---- Close + configure computer setup (real citect.ini) ---------
        if not close_citect_sessions("before configure_computer_setup"):
            fail("Citect processes still running before configure_computer_setup")

        cfg = builder.data("configure_computer_setup", "configure_computer_setup", {
            "project_name": PROJECT, "dry_run": False}, timeout=600)
        builder.note("configure_computer_setup",
                     ini_path=cfg.get("ini_path"),
                     change_count=cfg.get("change_count"),
                     backups=cfg.get("backups"),
                     operation_id=cfg.get("operation_id"),
                     startup_page_from_param=cfg.get("startup_page_from_param"))
        report["configure"] = {
            "ini_path": cfg.get("ini_path"),
            "change_count": cfg.get("change_count"),
            "backups": cfg.get("backups"),
            "operation_id": cfg.get("operation_id"),
            "startup_page_from_param": cfg.get("startup_page_from_param"),
            "changes": cfg.get("changes"),
        }
        log(f"[configure] ini_path={cfg.get('ini_path')} "
            f"change_count={cfg.get('change_count')} backups={compact(cfg.get('backups'))} "
            f"startup_page_from_param={cfg.get('startup_page_from_param')}")
        if cfg.get("startup_page_from_param") != PAGE:
            fail(f"configure startup_page_from_param != {PAGE}: "
                 f"{cfg.get('startup_page_from_param')!r}")

        # ---- Live Runtime two-screenshot proof --------------------------
        runtime_info = {}
        sim_log = open(PLC_LOG_PATH, "wb")
        sim_proc = subprocess.Popen(
            [sys.executable, str(PLC_SCRIPT), "--mode", "scripted",
             "--scenario", "idle"],
            stdout=sim_log, stderr=subprocess.STDOUT, cwd=str(HERE))
        log(f"scripted plc_simulator started, PID {sim_proc.pid} on {PLC_HOST}:{PLC_PORT}")
        deadline = time.time() + 20
        while time.time() < deadline:
            if sim_proc.poll() is not None:
                fail(f"scripted plc_simulator exited early code={sim_proc.returncode}")
            try:
                with socket.create_connection((PLC_HOST, PLC_PORT), timeout=2):
                    break
            except OSError:
                time.sleep(0.5)
        else:
            fail(f"scripted plc_simulator did not listen on {PLC_HOST}:{PLC_PORT} within 20s")

        mb = ModbusClient()
        try:
            direct1 = mb.read_state()
            log(f"[runtime] direct Modbus State1 (idle seed): {direct1}")
            for k in ("pump", "valve", "agitator", "mode", "setpoint"):
                if direct1[k] != STATE1[k]:
                    fail(f"scripted State1 direct-read mismatch {k}: {direct1[k]} != {STATE1[k]}")
            if abs(direct1["level"] - STATE1["level"]) > 0.01 \
                    or abs(direct1["temp"] - STATE1["temp"]) > 0.01:
                fail(f"scripted State1 floats mismatch: {direct1}")
            runtime_info["direct_state1"] = direct1
        finally:
            mb.close()

        def try_read_tags():
            env, _ = builder.call("runtime_read_tags", "runtime_read_tags", {
                "project_name": PROJECT, "tag_names": ALL_TAGS},
                timeout=180, expect_ok=False)
            if not env.get("ok"):
                return None
            values = {}
            for entry in (env.get("data") or {}).get("tags") or []:
                if isinstance(entry, dict) and entry.get("ok"):
                    values[entry.get("name")] = entry.get("value")
            return values

        def tag_num(values, tag):
            if not values or tag not in values or values[tag] is None:
                return None
            try:
                return float(str(values[tag]).strip())
            except (TypeError, ValueError):
                return None

        def state_matches(values, st):
            for tag, key in ((TAG_PUMP, "pump"), (TAG_VALVE, "valve"),
                             (TAG_AGITATOR, "agitator"), (TAG_MODE, "mode"),
                             (TAG_SETPOINT, "setpoint")):
                v = tag_num(values, tag)
                if v is None or int(round(v)) != int(st[key]):
                    return False
            lv, tv = tag_num(values, TAG_LEVEL), tag_num(values, TAG_TEMP)
            return (lv is not None and abs(lv - st["level"]) <= 0.75
                    and tv is not None and abs(tv - st["temp"]) <= 0.75)

        def capture_screenshot(label):
            deadline_s = time.time() + 90
            last_error = "(none)"
            while time.time() < deadline_s:
                shot = None
                for args in ({"project_name": PROJECT}, {}):
                    env, raw = builder.call(
                        f"runtime_capture_screenshot({label})",
                        "runtime_capture_screenshot", args,
                        timeout=300, expect_ok=False)
                    if env.get("ok"):
                        shot = extract_image_bytes(raw)
                        if shot:
                            break
                    err = env.get("error") or {}
                    last_error = f"{err.get('code')}: {err.get('message')}"
                if shot and len(shot) > 24 and shot[:8] == b"\x89PNG\r\n\x1a\n":
                    dims_s = png_dimensions(shot)
                    if dims_s and dims_s[0] > 200 and dims_s[1] > 110:
                        log(f"[screenshot {label}] dims={dims_s} bytes={len(shot)}")
                        return shot
                    last_error = f"modal-sized capture {dims_s}; retrying"
                time.sleep(3)
            fail(f"screenshot [{label}] never succeeded within 90s. Last: {last_error}")

        runtime_before = snapshot_runtime_pids()
        log(f"[runtime] runtime pids before start: {runtime_before or 'none'}")
        start_env, _ = builder.call("runtime_start", "runtime_start", {
            "project_name": PROJECT}, timeout=300, expect_ok=False)
        if start_env.get("ok"):
            runtime_info["runtime_start"] = {"ok": True, "data": start_env.get("data")}
            log(f"[runtime] runtime_start ok (first try): {compact(start_env.get('data'))}")
        else:
            err = start_env.get("error") or {}
            runtime_info["runtime_start"] = {
                "ok": False, "code": err.get("code"),
                "message": err.get("message"), "details": err.get("details")}
            log(f"[runtime] runtime_start returned ok=False (expected keyless "
                f"CtAPI probe timeout behind demo modal): {compact(runtime_info['runtime_start'], 1200)}")

        modal_done = False
        served = {"state1": None, "state2": None}
        try:
            def poll_until(label, st, timeout_s=180):
                deadline_p = time.time() + timeout_s
                last_desc = "(none yet)"
                nonlocal modal_done
                while time.time() < deadline_p:
                    owned_now = [p for p in snapshot_runtime_pids()
                                 if p not in runtime_before]
                    if owned_now and not modal_done:
                        modal_done = dismiss_runtime_demo_modal(owned_now)
                    values = try_read_tags()
                    if values is None:
                        desc = "(read_tags not ok yet)"
                    else:
                        desc = " ".join(f"{t}={values.get(t, '(absent)')}" for t in ALL_TAGS)
                    if desc != last_desc:
                        log(f"[runtime {label} poll] {desc}")
                        last_desc = desc
                    if state_matches(values, st):
                        log(f"[runtime {label}] SERVED: {desc}")
                        return values
                    time.sleep(2)
                fail(f"Runtime never served {label} within {timeout_s}s. Last: {last_desc}")

            served["state1"] = poll_until("State1-IDLE", STATE1)
            shot1 = capture_screenshot("State1")
            SHOT1_PNG.write_bytes(shot1)
            runtime_info["screenshot1"] = {"path": str(SHOT1_PNG), "bytes": len(shot1),
                                           "dims": list(png_dimensions(shot1) or [])}
            log(f"[screenshot1] saved {SHOT1_PNG}")

            mb = ModbusClient()
            try:
                mb.write_state(STATE2)
                direct2 = mb.read_state()
                log(f"[runtime] direct Modbus State2 after FC05/FC06/FC16 writes: {direct2}")
                runtime_info["direct_state2"] = direct2
            finally:
                mb.close()

            served["state2"] = poll_until("State2-ACTIVE", STATE2)
            time.sleep(1.5)
            shot2 = capture_screenshot("State2")
            SHOT2_PNG.write_bytes(shot2)
            runtime_info["screenshot2"] = {"path": str(SHOT2_PNG), "bytes": len(shot2),
                                           "dims": list(png_dimensions(shot2) or [])}
            log(f"[screenshot2] saved {SHOT2_PNG}")

            diff = pixel_diff(SHOT1_PNG, SHOT2_PNG)
            runtime_info["pixel_diff"] = diff
            log(f"[pixel-diff] State1 vs State2: changed={diff['changed_pixels']} "
                f"of {diff['total_pixels']} ({diff['pct']}%) dims={diff['width']}x{diff['height']}")
            if not (diff["changed_pixels"] > 1000 and diff["pct"] > 1.0):
                fail(f"animated runtime proof too weak: {diff}")
        finally:
            stop_env, _ = builder.call("runtime_stop", "runtime_stop", {
                "project_name": PROJECT}, timeout=300, expect_ok=False)
            runtime_info["runtime_stop_ok"] = bool(stop_env.get("ok"))
            log(f"[runtime] runtime_stop ok={stop_env.get('ok')} "
                f"{'' if stop_env.get('ok') else compact(stop_env.get('error'), 800)}")
            teardown_runtime(runtime_before)
            runtime_after = snapshot_runtime_pids()
            runtime_info["runtime_pids_after"] = runtime_after
            log(f"[runtime] runtime pids after teardown: {runtime_after or 'none'}")
            if set(runtime_after) != set(runtime_before):
                log(f"[runtime] WARNING: after-set {runtime_after} != before-set {runtime_before}")

        runtime_info["ctapi_state1"] = served["state1"]
        runtime_info["ctapi_state2"] = served["state2"]
        report["runtime"] = runtime_info

        # Stop the scripted simulator cleanly; port 1510 must be free.
        if sim_proc is not None and sim_proc.poll() is None:
            sim_proc.terminate()
            try:
                sim_proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                sim_proc.kill()
                sim_proc.wait(timeout=10)
            log(f"[teardown] scripted plc_simulator stopped (was PID {sim_proc.pid})")
        sim_proc = None
        time.sleep(1.0)
        probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        probe.settimeout(2)
        try:
            still_open = probe.connect_ex((PLC_HOST, PLC_PORT)) == 0
        finally:
            probe.close()
        report["port_1510_free_after"] = not still_open
        log(f"[teardown] port 1510 free after simulator stop: {not still_open}")
        if still_open:
            fail("port 1510 still accepting connections after simulator stop")

        # Final registration confirmation via MCP.
        final_projects = builder.data("list_projects(final)", "list_projects", {},
                                      timeout=300)
        final_names = [str(r.get("name")) for r in (final_projects.get("projects") or [])
                       if isinstance(r, dict) and r.get("name")]
        report["registered_in_master_final"] = any(
            n.lower() == PROJECT.lower() for n in final_names)
        log(f"[final list_projects] {PROJECT} registered="
            f"{report['registered_in_master_final']} dir_exists={project_dir.is_dir()}")
        if not report["registered_in_master_final"]:
            fail(f"{PROJECT} missing from MASTER.DBF registration at end")

    except Exception as exc:  # noqa: BLE001 - driver must report, not hide
        log(f"DRIVER FAILURE: {exc}")
        if builder is not None:
            builder.report["driver_failure"] = str(exc)
        exit_code = 1
    finally:
        watcher_stop.set()
        # Clean machine: close every Citect session we caused (zero
        # Citect processes remain), stop our PLC simulator, stop the
        # MCP server. Never touch the :1504 pump simulator (PID 9904).
        try:
            still = citect_processes()
            if still:
                log(f"[teardown] Citect processes remain {still}; closing")
                close_citect_sessions("final teardown")
        except Exception as exc:  # noqa: BLE001
            log(f"[teardown] close problem: {exc}")
        try:
            if sim_proc is not None and sim_proc.poll() is None:
                sim_proc.terminate()
                try:
                    sim_proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    sim_proc.kill()
                    sim_proc.wait(timeout=10)
                log(f"[teardown] plc_simulator stopped (was PID {sim_proc.pid})")
            if sim_log is not None:
                sim_log.close()
        except Exception as exc:  # noqa: BLE001
            log(f"[teardown] plc stop problem: {exc}")
        if server is not None:
            try:
                code = server.stop()
            except Exception as exc:  # noqa: BLE001
                code = f"stop-problem: {exc}"
                log(f"[server] stop problem: {exc}")
            if builder is not None:
                builder.report["server_exit_code"] = code
                builder.report["skipped_frames"] = server.skipped_frames
                builder.report["exit_code"] = exit_code
                builder.report["citect_processes_final"] = citect_processes()
                builder.report["runtime_pids_final"] = snapshot_runtime_pids()
                RESULT_PATH.write_text(
                    json.dumps(builder.report, indent=2, default=str),
                    encoding="utf-8")
                log(f"[server] exit={code} skipped_frames={server.skipped_frames}")
                log(f"[result] wrote {RESULT_PATH}")
        else:
            RESULT_PATH.write_text(json.dumps(
                {"steps": [], "driver_failure": "server never started",
                 "exit_code": exit_code}, indent=2, default=str), encoding="utf-8")
            log(f"[result] wrote {RESULT_PATH} (server never started)")
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
