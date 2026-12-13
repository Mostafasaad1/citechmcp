#!/usr/bin/env python3
"""WaterPlantV32 driver - build a live V3.2 modern dark-theme SCADA
showcase (Water Treatment & Booster Pump Station) through CitechMCP
only, then prove it in the real Runtime.

Builds the REAL Citect SCADA project ``WaterPlantV32`` in the real
workstation User root
(``D:\\ProgramData\\AVEVA\\Citect SCADA 2018 R2\\User\\WaterPlantV32``,
NO ``--user-root`` override) exclusively through newline-delimited
JSON-RPC (MCP over stdio) calls to the built ``CitechMcp.Server.exe``
fresh from ``dotnet build CitechMcp.sln -p:Platform=x86`` (HEAD
407df3f). Nothing here touches project DBF files or citect.ini
directly; every creation step is an MCP tool call. Existing projects
(ReactorAnimV31, CoolingLoopV3, ...) are never touched: create_project
is only called when WaterPlantV32 is absent from list_projects, and
all upserts name WaterPlantV32 explicitly.

Flow:
  1. plc_simulator.py --self-test; badge ensure; MCP initialize +
     tools/list (assert 55), resources/list + resources/read
     (citech://guides/hmi-design asserts PGBUTTON.DBF + ###.#),
     diagnose_environment, list_starter_styles (situational_awareness).
  2. create_project WaterPlantV32 (SA starter; idempotent reuse),
     standalone topology (Cluster1 / WaterServer), Modbus TCP IO
     device WaterPLC (MODNET/TCPIP 127.0.0.1:1512 unit 1, CDAB REALs),
     equipment Plant.WaterStation1, the seven water variable tags,
     alarm category 75 + digital turbidity alarm, two trend tags,
     WaterLogic.ci (ToggleBooster / ToggleInletValve).
  3. search_graphics_library: SA blank template + mandated pump pair
     (left_grey/left_green@pumps_base_large) + proven valve pair.
  4. Studio-first session: pack, launch Studio, create_graphics_page
     WaterOverview from the SA template (overwrite), inspect the
     template band, then ONE atomic mutate_graphics_page batch
     (set_page_properties #0F172A, five rounded gradient cards,
     import_image badge, title typography, place_pipe with dynamic
     fill_color_animation - no explicit filled, closed place_polygon
     TrueColor fill - again no explicit filled, scaled pump/valve
     Symbol Sets, clearwell fill_level tank, KPI readouts ###.#,
     live place_trend, SA_Button styled buttons with touch Cicode,
     display_states, flashing turbidity alarm pill, legend group).
     The High #1 auto-fill fix is proved live: pipe/polygon carry
     TrueColor fills WITHOUT ``filled: true`` and inspect must show
     fill_color_hex #06B6D4 / #38BDF8.
  5. inspect_graphics_page round-trip asserts; full Builder preview
     saved to builder-preview.png.
  6. Close Builder, bulk_upsert_parameters (Page,Startup) +
     (MultiMonitors,StartupPageScreen1) (the ADR-0018 lane - there is
     no set_as_startup argument on create_graphics_page), pack,
     relaunch Studio, compile_project (success=true, zero
     ERROR/FATAL diagnostics), close, configure_computer_setup
     dry-run then live against the real citect.ini.
  7. Live Runtime proof: scripted PLC on :1512 at State 1
     (standby/alarm), runtime_start, demo-mode modal OK on our own
     tracked Runtime, CtAPI poll, screenshot 1
     (runtime-state1-standby.png); Modbus-write State 2 (running),
     poll (Booster=1, Level~82.5, Pressure~6.4, Flow~185.0),
     screenshot 2 (runtime-state2-running.png); pixel diff;
     runtime_stop + teardown; stop the simulator. The project stays
     installed and compiled; the unrelated pump simulator on :1504
     (PID 9904) is never touched.

Usage:  python drive_water_v32_mcp.py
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
BADGE_PATH = HERE / "plant_badge.bmp"
BUILDER_PREVIEW_PNG = HERE / "builder-preview.png"
SHOT1_PNG = HERE / "runtime-state1-standby.png"
SHOT2_PNG = HERE / "runtime-state2-running.png"
RESULT_PATH = HERE / "driver-result.json"
SERVER_STDERR_PATH = HERE / "server-stderr.log"
PLC_LOG_PATH = HERE / "plc-stdout.log"

PROJECT = "WaterPlantV32"
PAGE = "WaterOverview"
CLUSTER = "Cluster1"
COMPUTER = "WaterServer"
BOARD = "WaterBoard"
PORT_NAME = "WaterPort"
IO_DEVICE = "WaterPLC"
EQUIPMENT_ROOT = "Plant"
EQUIPMENT_LEAF = "Plant.WaterStation1"
PLC_HOST = "127.0.0.1"
PLC_PORT = 1512
PLC_UNIT = 1
TITLE_TEXT = "Water Treatment & Booster Station"
TEMPLATE_NAME = "situational_awareness.blank@-HD1080"
# Main layout must stay inside the 1536x864 visible viewport.
LAYOUT_RIGHT = 1480
LAYOUT_BOTTOM = 820

TAG_BOOSTER = "WP_BoosterRun"
TAG_VALVE = "WP_InletValveOpen"
TAG_ALARM = "WP_HighTurbidityAlarm"
TAG_LEVEL = "WP_ClearwellLevel"
TAG_PRESSURE = "WP_HeaderPressure"
TAG_FLOW = "WP_FlowRate"
TAG_SETPOINT = "WP_Setpoint"
ALL_TAGS = [TAG_BOOSTER, TAG_VALVE, TAG_ALARM, TAG_LEVEL, TAG_PRESSURE,
            TAG_FLOW, TAG_SETPOINT]

STATE1 = {"booster": 0, "valve": 0, "alarm": 1,
          "level": 24.0, "pressure": 1.2, "flow": 0.0, "setpoint": 75.0}
STATE2 = {"booster": 1, "valve": 1, "alarm": 0,
          "level": 82.5, "pressure": 6.4, "flow": 185.0, "setpoint": 75.0}

CICODE_CONTENT = """INT FUNCTION ToggleBooster()
    INT nNew;
    IF WP_BoosterRun = 0 THEN
        nNew = 1;
    ELSE
        nNew = 0;
    END
    WP_BoosterRun = nNew;
    RETURN nNew;
END

INT FUNCTION ToggleInletValve()
    INT nNew;
    IF WP_InletValveOpen = 0 THEN
        nNew = 1;
    ELSE
        nNew = 0;
    END
    WP_InletValveOpen = nNew;
    RETURN nNew;
END

REAL FUNCTION WaterLevelError(REAL fLevelPct, REAL fSetpointPct)
    REAL fError;
    fError = fLevelPct - fSetpointPct;
    IF fError < 0.0 THEN
        fError = -fError;
    END
    RETURN fError;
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
# Plant badge BMP (24-bit, 96x36, stdlib only): dark-slate pill with a
# cyan border, droplet and wave bars. Generated when missing so
# import_image genuinely exercises a real local asset.
# ----------------------------------------------------------------------
def _hex_rgb(token):
    token = token.lstrip("#")
    return tuple(int(token[i:i + 2], 16) for i in (0, 2, 4))


def ensure_badge(path=BADGE_PATH):
    if path.exists() and 0 < path.stat().st_size <= 32 * 1024:
        log(f"[badge] keeping existing {path} ({path.stat().st_size} bytes)")
        return path
    w, h = 96, 36
    bg = _hex_rgb("#0F172A")
    top = _hex_rgb("#1E293B")
    cyan = _hex_rgb("#06B6D4")
    sky = _hex_rgb("#38BDF8")
    green = _hex_rgb("#22C55E")
    white = _hex_rgb("#F8FAFC")

    def inside_round(x, y, inset, radius=10):
        x0, y0, x1, y1 = inset, inset, w - 1 - inset, h - 1 - inset
        if x < x0 or x > x1 or y < y0 or y > y1:
            return False
        cx = min(max(x, x0 + radius), x1 - radius)
        cy = min(max(y, y0 + radius), y1 - radius)
        return (x - cx) ** 2 + (y - cy) ** 2 <= radius * radius

    def droplet(x, y):
        if (x - 24) ** 2 + (y - 20) ** 2 <= 49:  # round body r=7
            return True
        if 6 <= y <= 20:  # tapering tip up to (24, 6)
            half = (y - 5) * 0.55
            return abs(x - 24) <= half
        return False

    bars = [(40, 11, 88, 14, cyan), (40, 17, 74, 20, sky), (40, 23, 82, 26, green)]
    rows = []
    for y in range(h):  # BMP is bottom-up: write last row first
        row = bytearray()
        for x in range(w):
            if not inside_round(x, y, 1):
                r, g, b = bg
            elif not inside_round(x, y, 3):
                r, g, b = cyan
            else:
                t = y / max(1, h - 1)
                r = int(top[0] + (bg[0] - top[0]) * t)
                g = int(top[1] + (bg[1] - top[1]) * t)
                b = int(top[2] + (bg[2] - top[2]) * t)
                if droplet(x, y):
                    r, g, b = cyan
                if (x - 21) ** 2 + (y - 17) ** 2 <= 4:
                    r, g, b = white
                for (x0, y0, x1, y1, col) in bars:
                    if x0 <= x <= x1 and y0 <= y <= y1:
                        r, g, b = col
            row += bytes((b, g, r))  # BGR order
        while len(row) % 4:
            row.append(0)
        rows.append(bytes(row))
    pitch = len(rows[0])
    image_size = pitch * h
    header = b"BM" + struct.pack("<IHHI", 54 + image_size, 0, 0, 54)
    header += struct.pack("<IiiHHIIiiII", 40, w, h, 1, 24, 0, image_size,
                          2835, 2835, 0, 0)
    path.write_bytes(header + b"".join(reversed(rows)))
    log(f"[badge] generated {path} ({path.stat().st_size} bytes, {w}x{h} 24-bit)")
    return path


# ----------------------------------------------------------------------
# OS process helpers (stdlib only, proven ReactorAnimV31 lane)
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
    ("No protection key found / Press OK to run in Demo Mode?").
    Only windows owned by owned_pids are touched."""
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
            "booster": int(coils[0]), "valve": int(coils[1]), "alarm": int(coils[2]),
            "level": round(self.read_float_cdab(10), 3),
            "pressure": round(self.read_float_cdab(12), 3),
            "flow": round(self.read_float_cdab(14), 3),
            "setpoint": round(self.read_float_cdab(16), 3),
        }

    def write_state(self, st):
        self.write_coil(0, bool(st["booster"]))
        self.write_coil(1, bool(st["valve"]))
        self.write_coil(2, bool(st["alarm"]))
        self.write_regs(10, list(encode_pair_cdab(st["level"])))
        self.write_regs(12, list(encode_pair_cdab(st["pressure"])))
        self.write_regs(14, list(encode_pair_cdab(st["flow"])))
        self.write_regs(16, list(encode_pair_cdab(st["setpoint"])))


# ----------------------------------------------------------------------
# PNG decoding + pixel diff (stdlib only, proven ReactorAnimV31 lane)
# ----------------------------------------------------------------------
def decode_png_rgb(data):
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        fail(f"not a PNG (magic={data[:8].hex()})")
    pos = 8
    idat = bytearray()
    width = height = bit_depth = color_type = None
    palette = None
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
# MCP stdio client + Builder wrapper (proven ReactorAnimV31 shape)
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
            "clientInfo": {"name": "WaterPlantV32Driver", "version": "1.0"},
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


def flash_hex(token):
    if isinstance(token, dict):
        return token.get("flash_color")
    return None


def points(*xy):
    return [{"x": xy[i], "y": xy[i + 1]} for i in range(0, len(xy), 2)]


def card_props():
    return {
        "corner_radius": 10,
        "fill_color": "#1E293B",
        "gradient": {"mode": "top_to_bottom", "color": "#0F172A"},
        "line_width": 2,
        "line_color": "#334155",
        "filled": True,
        "effect_3d": {"style": "raised", "depth": 2},
    }


def text_props(size, color, bold=False, align=None, **extra):
    props = {"font": "Segoe UI", "font_size": size, "text_color": color}
    if bold:
        props["text_style"] = ["bold"]
    if align:
        props["text_align"] = align
    props.update(extra)
    return props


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

    # Port 1512 must be free (never touch the :1504 pump simulator).
    probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    probe.settimeout(2)
    try:
        busy = probe.connect_ex((PLC_HOST, PLC_PORT)) == 0
    finally:
        probe.close()
    if busy:
        fail(f"port {PLC_HOST}:{PLC_PORT} already accepting connections; "
              f"refusing to disturb a foreign simulator")

    ensure_badge()

    # PLC simulator self-test (ephemeral port; never touches :1512 use).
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

        # ---- MCP handshake + protocol/resource gate ----------------------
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

        res_frame = server.request("resources/list", {}, timeout=120)
        resources = (res_frame.get("result") or {}).get("resources") or []
        uris = [str(r.get("uri")) for r in resources if isinstance(r, dict)]
        log(f"[resources/list] uris={uris}")
        if "citech://guides/hmi-design" not in uris:
            fail(f"citech://guides/hmi-design missing from resources/list: {uris}")
        guide_frame = server.request(
            "resources/read", {"uri": "citech://guides/hmi-design"}, timeout=120)
        contents = (guide_frame.get("result") or {}).get("contents") or []
        guide_text = ""
        for c in contents:
            if isinstance(c, dict) and c.get("text"):
                guide_text = c["text"]
                break
        report["guide_chars"] = len(guide_text)
        log(f"[resources/read] guide chars={len(guide_text)}")
        for token in ("PGBUTTON.DBF", "###.#", "#0F172A", "ISA-101"):
            if token not in guide_text:
                fail(f"HMI guide missing token {token!r}; head={guide_text[:200]!r}")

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

        # ---- Starter styles + project (idempotent) -----------------------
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

        # ---- Topology + IO device (MODNET30/CDAB proven lane) ------------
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

        # ---- Equipment + tags --------------------------------------------
        eq = builder.data("bulk_upsert_equipment", "bulk_upsert_equipment", {
            "project_name": PROJECT,
            "equipment": [
                {"name": EQUIPMENT_ROOT, "cluster": CLUSTER,
                 "comment": "WaterPlantV32 plant root"},
                {"name": EQUIPMENT_LEAF, "cluster": CLUSTER,
                 "comment": "Water treatment & booster pump station on live Modbus TCP PLC"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_equipment", summary=compact(eq))
        log(f"[equipment] {compact(eq)}")

        tag_rows = [
            {"name": TAG_BOOSTER, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00001", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "BoosterRun",
             "comment": "Booster pump run, simulator coil 0 (00001)"},
            {"name": TAG_VALVE, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00002", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "InletValveOpen",
             "comment": "Inlet valve open, simulator coil 1 (00002)"},
            {"name": TAG_ALARM, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00003", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "HighTurbidityAlarm",
             "comment": "High turbidity alarm, simulator coil 2 (00003)"},
            {"name": TAG_LEVEL, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40011", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "ClearwellLevel", "eng_units": "%",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Clearwell level percent float32 CDAB at 40011"},
            {"name": TAG_PRESSURE, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40013", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "HeaderPressure", "eng_units": "bar",
             "raw_zero": "0", "raw_full": "10", "eng_zero": "0", "eng_full": "10",
             "comment": "Discharge header pressure bar float32 CDAB at 40013"},
            {"name": TAG_FLOW, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40015", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "FlowRate", "eng_units": "m3/h",
             "raw_zero": "0", "raw_full": "250", "eng_zero": "0", "eng_full": "250",
             "comment": "Flow rate m3/h float32 CDAB at 40015"},
            {"name": TAG_SETPOINT, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40017", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "Setpoint", "eng_units": "%",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Clearwell level setpoint percent float32 CDAB at 40017"},
        ]
        tags_res = builder.data("bulk_upsert_variable_tags", "bulk_upsert_variable_tags", {
            "project_name": PROJECT, "tags": tag_rows,
        }, timeout=600)
        builder.note("bulk_upsert_variable_tags", summary=compact(tags_res))
        log(f"[tags] {compact(tags_res)}")

        # ---- Alarms (category 75, ack_on_color omitted) ------------------
        cat = builder.data("upsert_alarm_categories", "upsert_alarm_categories", {
            "project_name": PROJECT,
            "categories": [{"name": "75", "comment": "WaterPlantV32 process alarms"}],
        }, timeout=600)
        builder.note("upsert_alarm_categories", summary=compact(cat))
        log(f"[alarm category 75] {compact(cat)}")

        alarms_res = builder.data("bulk_upsert_alarms", "bulk_upsert_alarms", {
            "project_name": PROJECT,
            "alarms": [
                {"name": "Alm_HighTurbidity", "type": "digital",
                 "display_name": "High Turbidity", "cluster": CLUSTER, "category": "75",
                 "equipment": EQUIPMENT_LEAF,
                 "description": "High turbidity in clearwell (WP_HighTurbidityAlarm on)",
                 "var_a": TAG_ALARM,
                 "comment": "Digital high-turbidity alarm on simulator coil 2"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_alarms", summary=compact(alarms_res))
        log(f"[alarms] {compact(alarms_res)}")

        trends_res = builder.data("bulk_upsert_trends", "bulk_upsert_trends", {
            "project_name": PROJECT,
            "trends": [
                {"name": "Tr_ClearwellLevel", "cluster": CLUSTER, "expr": TAG_LEVEL,
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "%", "eng_zero": "0", "eng_full": "100",
                 "equipment": EQUIPMENT_LEAF, "comment": "Clearwell level trend"},
                {"name": "Tr_HeaderPressure", "cluster": CLUSTER, "expr": TAG_PRESSURE,
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "bar", "eng_zero": "0", "eng_full": "10",
                 "equipment": EQUIPMENT_LEAF, "comment": "Header pressure trend"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_trends", summary=compact(trends_res))
        log(f"[trends] {compact(trends_res)}")

        cicode_res = builder.data("write_cicode_file", "write_cicode_file", {
            "project_name": PROJECT, "filename": "WaterLogic.ci",
            "content": CICODE_CONTENT, "overwrite": True,
        }, timeout=600)
        builder.note("write_cicode_file", summary=compact(cicode_res))
        log(f"[cicode] {compact(cicode_res)}")

        # ---- Graphics library discovery ----------------------------------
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

        def pool_for(query):
            data = search(f"search_graphics_library({query})", {
                "project_name": PROJECT, "query": query, "kind": "symbol", "limit": 500})
            entries = data.get("entries") or []
            log(f"[search {query}] total_count={data.get('total_count')} entries={len(entries)}")
            return entries

        pump_pool = pool_for("pump")
        valve_pool = pool_for("valve")

        def find_pair(pool, off_lib, off_name, on_lib, on_name):
            off = next((e for e in pool
                        if str(e.get("library")).lower() == off_lib.lower()
                        and str(e.get("name")).lower() == off_name.lower()), None)
            on = next((e for e in pool
                       if str(e.get("library")).lower() == on_lib.lower()
                       and str(e.get("name")).lower() == on_name.lower()), None)
            return off, on

        pump_off, pump_on = find_pair(
            pump_pool, "pumps_base_large", "left_grey",
            "pumps_base_large", "left_green")
        if pump_off is None or pump_on is None:
            fail("mandated pump pair left_grey/left_green@pumps_base_large "
                 f"not in catalog (off found={pump_off is not None}, "
                 f"on found={pump_on is not None})")
        pump_pair = (pump_off.get("library"), pump_off.get("name"),
                     pump_on.get("library"), pump_on.get("name"))
        log(f"[pairs pump] mandated {pump_pair[1]}@{pump_pair[0]} -> "
            f"{pump_pair[3]}@{pump_pair[2]}")

        # Proven live valve pair from ReactorAnimV31 (README verdict).
        valve_off, valve_on = find_pair(
            valve_pool, "valve_butterfly", "up_large_grey",
            "valve_butterfly", "up_large_green")
        if valve_off is None or valve_on is None:
            fail("proven valve pair up_large_grey/up_large_green@valve_butterfly "
                 f"not in catalog (off found={valve_off is not None}, "
                 f"on found={valve_on is not None})")
        valve_pair = (valve_off.get("library"), valve_off.get("name"),
                      valve_on.get("library"), valve_on.get("name"))
        log(f"[pairs valve] proven {valve_pair[1]}@{valve_pair[0]} -> "
            f"{valve_pair[3]}@{valve_pair[2]}")
        report["symbol_pairs"] = {
            "pump": [pump_pair[1] + "@" + pump_pair[0], pump_pair[3] + "@" + pump_pair[2]],
            "valve": [valve_pair[1] + "@" + valve_pair[0], valve_pair[3] + "@" + valve_pair[2]],
        }

        # ---- Pack, then Studio-first graphics session --------------------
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
            (proven CoolingLoopV3/ReactorAnimV31 lane)."""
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
                    "self-launch will ProjectSelect WaterPlantV32")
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
        template_before = ((insp0.get("page_appearance") or {}).get("template"))
        log(f"[inspect template] {len(objs0)} objects template={template_before!r}")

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
        layout_bottom = min(LAYOUT_BOTTOM - 6, bottom_limit - 10)
        layout_right = LAYOUT_RIGHT
        log(f"[layout] content_top={content_top} bottom_limit={bottom_limit} "
            f"layout_bottom={layout_bottom} layout_right={layout_right}")

        T = content_top
        header_h = 62
        main_y = T + header_h + 12
        remaining = layout_bottom - main_y - 12
        main_h = int(remaining * 0.62)
        bottom_h = remaining - main_h
        bottom_y = main_y + main_h + 12
        if bottom_h < 180 or main_h < 280:
            fail(f"layout overflow: T={T} main_h={main_h} bottom_h={bottom_h}")
        log(f"[layout] T={T} header_h={header_h} main_y={main_y} main_h={main_h} "
            f"bottom_y={bottom_y} bottom_h={bottom_h} bottom={bottom_y + bottom_h}")

        pid_x, pid_w = 20, 900
        side_x, side_w = 940, layout_right - 940
        mid_y = main_y + 185
        low_y = main_y + 262
        tank_x, tank_y, tank_w, tank_h = 340, main_y + 78, 150, 205
        kpi_rows = [(TAG_LEVEL, "Clearwell Level %", main_y + 55),
                    (TAG_PRESSURE, "Header Pressure bar", main_y + 145),
                    (TAG_FLOW, "Flow Rate m3/h", main_y + 235)]

        # ---- ONE atomic mutate batch (V3.2 recipe, guide section 5) -----
        # NOTE: pipe + polygon deliberately omit ``filled`` so the High #1
        # auto-fill fix (Pipe/closed PolyLineV2 default filled on TrueColor
        # fill) is proved live by inspect fill_color_hex read-back.
        ops = [
            {"kind": "set_page_properties",
             "background_color": "#0F172A",
             "title": TITLE_TEXT,
             "description": "Water Treatment & Booster Pump Station - live Modbus TCP showcase"},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "header_card", "x": 20, "y": T,
             "width": layout_right - 20, "height": header_h,
             "properties": card_props()},
            {"kind": "arrange_objects", "an": "$header_card", "z_order": "back"},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "pid_card", "x": pid_x, "y": main_y,
             "width": pid_w, "height": main_h,
             "properties": card_props()},
            {"kind": "arrange_objects", "an": "$pid_card", "z_order": "back"},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "kpi_card", "x": side_x, "y": main_y,
             "width": side_w, "height": main_h,
             "properties": card_props()},
            {"kind": "arrange_objects", "an": "$kpi_card", "z_order": "back"},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "trend_card", "x": pid_x, "y": bottom_y,
             "width": pid_w, "height": bottom_h,
             "properties": card_props()},
            {"kind": "arrange_objects", "an": "$trend_card", "z_order": "back"},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "controls_card", "x": side_x, "y": bottom_y,
             "width": side_w, "height": bottom_h,
             "properties": card_props()},
            {"kind": "arrange_objects", "an": "$controls_card", "z_order": "back"},
            # Header: title + imported badge (right end of the header bar).
            {"kind": "import_image", "ref": "plant_badge",
             "file_path": str(BADGE_PATH.resolve()),
             "x": layout_right - 128, "y": T + 13},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "page_title", "x": 40, "y": T + 9,
             "width": 1050, "height": 44, "text": TITLE_TEXT,
             "properties": text_props(22, "#38BDF8", bold=True)},
            # P&ID: header, pipe flow animation, arrow, equipment, labels.
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "pid_header", "x": pid_x + 20, "y": main_y + 12,
             "width": 560, "height": 28, "text": "P&ID Process Flow",
             "properties": text_props(13, "#94A3B8", bold=True)},
            {"kind": "place_pipe", "ref": "process_pipe",
             "points": points(205, mid_y, 410, mid_y, 410, low_y, 885, low_y),
             "properties": {
                 "line_width": 6,
                 "fill_color": "#06B6D4",
                 "fill_color_animation": {
                     "mode": "on_off", "expressions": [TAG_BOOSTER],
                     "states": [{"index": 0, "color": "#475569"},
                                {"index": 1, "color": "#06B6D4"}]},
                 "effect_3d": {"style": "raised", "depth": 2}}},
            {"kind": "place_polygon", "ref": "flow_arrow", "closed": True,
             "points": points(285, mid_y - 18, 345, mid_y, 285, mid_y + 18),
             "properties": {"fill_color": "#38BDF8"}},
            {"kind": "place_symbol_set", "ref": "valve_set",
             "x": 85, "y": main_y + 215,
             "mode": "on_off", "expressions": [TAG_VALVE],
             "symbols": [
                 {"state_index": 0, "library_name": valve_pair[0],
                  "symbol_name": valve_pair[1]},
                 {"state_index": 1, "library_name": valve_pair[2],
                  "symbol_name": valve_pair[3]}],
             "properties": {"scale_x": 1.4, "scale_y": 1.4}},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "clearwell_tank", "x": tank_x, "y": tank_y,
             "width": tank_w, "height": tank_h,
             "properties": {
                 "fill_color": "#06B6D4",
                 "fill_level": {
                     "expression": TAG_LEVEL, "range_enabled": True,
                     "range_min": 0.0, "range_max": 100.0,
                     "offset_min": 0, "offset_max": 100,
                     "direction": "up", "background_color": "#0F172A"}}},
            {"kind": "place_symbol_set", "ref": "pump_set",
             "x": 615, "y": main_y + 215,
             "mode": "on_off", "expressions": [TAG_BOOSTER],
             "symbols": [
                 {"state_index": 0, "library_name": pump_pair[0],
                  "symbol_name": pump_pair[1]},
                 {"state_index": 1, "library_name": pump_pair[2],
                  "symbol_name": pump_pair[3]}],
             "properties": {"scale_x": 1.5, "scale_y": 1.5}},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "lbl_valve", "x": 60, "y": main_y + 285,
             "width": 220, "height": 26, "text": "Inlet Valve",
             "properties": text_props(11, "#94A3B8", align="center")},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "lbl_tank", "x": tank_x - 10, "y": main_y + 288,
             "width": 170, "height": 26, "text": "Clearwell Tank",
             "properties": text_props(11, "#94A3B8", align="center")},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "lbl_pump", "x": 590, "y": main_y + 288,
             "width": 220, "height": 26, "text": "Booster Pump",
             "properties": text_props(11, "#94A3B8", align="center")},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "lbl_discharge", "x": 725, "y": main_y + 268,
             "width": 170, "height": 24, "text": "Discharge Header",
             "properties": text_props(11, "#94A3B8", align="center")},
            # Live KPIs.
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "kpi_header", "x": side_x + 20, "y": main_y + 12,
             "width": 400, "height": 28, "text": "Live KPIs",
             "properties": text_props(13, "#94A3B8", bold=True)},
        ]
        kpi_refs = []
        for idx, (tag, label, row_y) in enumerate(kpi_rows):
            num_ref = f"kpi_num_{idx}"
            lbl_ref = f"kpi_lbl_{idx}"
            kpi_refs.append((num_ref, lbl_ref, tag))
            ops.append({"kind": "place_primitive", "primitive_type": "number_display",
                        "ref": num_ref, "x": side_x + 20, "y": row_y + 24,
                        "width": 300, "height": 52,
                        "properties": {
                            "display_value": tag,
                            "display_format": "###.#",
                            "font": "Segoe UI", "font_size": 20,
                            "text_style": ["bold"], "text_align": "center",
                            "text_color": "#F8FAFC"}})
            ops.append({"kind": "place_primitive", "primitive_type": "text",
                        "ref": lbl_ref, "x": side_x + 20, "y": row_y,
                        "width": 300, "height": 22, "text": label,
                        "properties": text_props(11, "#94A3B8", align="center")})
        ops += [
            # Live trend card.
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "trend_header", "x": pid_x + 20, "y": bottom_y + 12,
             "width": 400, "height": 28, "text": "Live Trend",
             "properties": text_props(13, "#94A3B8", bold=True)},
            {"kind": "place_trend", "ref": "live_trend",
             "x": pid_x + 20, "y": bottom_y + 46,
             "width": pid_w - 40, "height": bottom_h - 58,
             "samples": 120, "pixels_per_sample": 2,
             "pens": [{"expression": TAG_LEVEL, "color": "#06B6D4"},
                      {"expression": TAG_PRESSURE, "color": "#22C55E"}]},
            # Controls card: headers, buttons, status, alarm pill, legend.
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "controls_header", "x": side_x + 20, "y": bottom_y + 12,
             "width": 400, "height": 28, "text": "Controls",
             "properties": text_props(13, "#94A3B8", bold=True)},
            {"kind": "place_primitive", "primitive_type": "button",
             "ref": "btn_booster", "x": side_x + 20, "y": bottom_y + 48,
             "width": 250, "height": 44, "text": "TOGGLE BOOSTER",
             "properties": {
                 "button": {"type": "text", "text": "TOGGLE BOOSTER",
                            "font": "SA_Button",
                            "fill_color_up": "#2563EB",
                            "fill_color_down": "#1D4ED8"},
                 "touch": {"down": {"expression": "ToggleBooster()",
                                     "log_message": "Water booster toggle"}},
                 "access": {"name": "BtnToggleBooster",
                            "description": "Toggle booster pump run coil",
                            "tooltip": "Toggle booster pump (WP_BoosterRun)"}}},
            {"kind": "place_primitive", "primitive_type": "button",
             "ref": "btn_valve", "x": side_x + 20, "y": bottom_y + 100,
             "width": 250, "height": 44, "text": "TOGGLE INLET VALVE",
             "properties": {
                 "button": {"type": "text", "text": "TOGGLE INLET VALVE",
                            "font": "SA_Button",
                            "fill_color_up": "#2563EB",
                            "fill_color_down": "#1D4ED8"},
                 "touch": {"down": {"expression": "ToggleInletValve()",
                                     "log_message": "Water inlet valve toggle"}},
                 "access": {"name": "BtnToggleInletValve",
                            "description": "Toggle inlet valve open coil",
                            "tooltip": "Toggle inlet valve (WP_InletValveOpen)"}}},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "state_text", "x": side_x + 290, "y": bottom_y + 48,
             "width": 220, "height": 44, "text": "STANDBY",
             "properties": text_props(
                 16, "#F8FAFC", bold=True, align="center",
                 display_states={
                     "mode": "on_off", "expressions": [TAG_BOOSTER],
                     "states": [{"index": 0, "text": "STANDBY"},
                                {"index": 1, "text": "RUNNING"}]})},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "alarm_pill", "x": side_x + 290, "y": bottom_y + 100,
             "width": 220, "height": 44,
             "properties": {
                 "fill_color_animation": {
                     "mode": "on_off", "expressions": [TAG_ALARM],
                     "states": [
                         {"index": 0, "color": "#22C55E"},
                         {"index": 1, "color": {"color": "#EF4444",
                                                 "flash_color": "#FACC15"}}]}}},
            {"kind": "set_properties", "an": "$alarm_pill",
             "properties": {
                 "alarm_indicator_style": {
                     "frame_color": "#F59E0B", "border_width": 3,
                     "border_padding": 4, "border_is_inside": False,
                     "flag_enabled": True, "flag_location": "top_right",
                     "equip_hierarchy": "equipment_only", "include": False}}},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "alarm_text", "x": side_x + 300, "y": bottom_y + 110,
             "width": 200, "height": 24, "text": "HIGH TURBIDITY",
             "properties": text_props(12, "#F8FAFC", bold=True, align="center")},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "legend_a", "x": side_x + 20, "y": bottom_y + 156,
             "width": 26, "height": 22,
             "properties": {"fill_color": "#22C55E", "line_width": 1}},
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "ref": "legend_b", "x": side_x + 140, "y": bottom_y + 156,
             "width": 26, "height": 22,
             "properties": {"fill_color": "#64748B", "line_width": 1}},
            {"kind": "place_primitive", "primitive_type": "text",
             "ref": "legend_label", "x": side_x + 175, "y": bottom_y + 154,
             "width": 300, "height": 24, "text": "RUNNING / STOPPED",
             "properties": text_props(10, "#94A3B8")},
            {"kind": "group_objects", "ans": ["$legend_a", "$legend_b"],
             "ref": "legend_group"},
        ]
        expected_refs = [op["ref"] for op in ops if op.get("ref")]
        log(f"[mutate atomic] {len(ops)} ops, refs={expected_refs}")

        batch_env, _ = call_gfx("mutate_graphics_page(atomic)", "mutate_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE,
            "operations": ops}, timeout=900)
        batch_data = batch_env.get("data") or {}
        applied = batch_data.get("applied") or []
        builder.note("mutate_graphics_page(atomic)(attempt1)",
                     applied_count=len(applied), op_count=len(ops),
                     saved=batch_data.get("saved"),
                     result_warnings=batch_data.get("warnings"))
        log(f"[mutate atomic] applied={len(applied)}/{len(ops)} "
            f"saved={batch_data.get('saved')} warnings={compact(batch_data.get('warnings'))}")
        if len(applied) != len(ops):
            fail(f"atomic batch applied count mismatch {len(applied)} vs {len(ops)}: "
                 f"{compact(applied, 2000)}")
        refs = batch_data.get("refs") or {}
        ref_ans = {}
        for name in expected_refs:
            an = refs.get(name)
            if an is None:
                # refs keys may differ in casing; fall back case-insensitive.
                an = next((v for k, v in refs.items()
                           if str(k).lower() == name.lower()), None)
            if an is None or int(an) <= 0:
                fail(f"refs map missing/invalid '{name}': refs={compact(refs, 1200)}")
            ref_ans[name] = int(an)
        log(f"[mutate atomic] refs: {ref_ans}")
        report["refs"] = ref_ans
        report["atomic_op_count"] = len(ops)

        # ---- Inspect + assert the V3.2 design round-trips -----------------
        insp_env, _ = call_gfx("inspect_graphics_page", "inspect_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE}, timeout=900)
        insp = insp_env.get("data") or {}
        objects = insp.get("objects") or []
        report["graphics_objects"] = objects
        log(f"[inspect] total={len(objects)} objects")

        def require_obj(ref):
            obj = by_an(objects, ref_ans[ref])
            if obj is None:
                fail(f"inspect: object for {ref} (AN {ref_ans[ref]}) missing")
            return obj

        def require_block(obj, block, ref):
            sub = obj.get(block) if isinstance(obj, dict) else None
            if not isinstance(sub, dict):
                fail(f"inspect {ref}: missing {block} block; got {compact(obj, 1200)}")
            return sub

        summary = {}
        appearance = insp.get("page_appearance") or {}
        if str(appearance.get("background_color", "")).upper() != "#0F172A":
            fail(f"inspect page_appearance.background_color="
                 f"{appearance.get('background_color')!r} != #0F172A; full={compact(appearance)}")
        if appearance.get("title") != TITLE_TEXT:
            fail(f"inspect page_appearance.title={appearance.get('title')!r} != {TITLE_TEXT!r}")
        template_after = appearance.get("template")
        if not template_after:
            fail(f"inspect page_appearance.template empty after set_page_properties: "
                 f"{compact(appearance)}")
        if template_before and template_after != template_before:
            fail(f"inspect template changed {template_before!r} -> {template_after!r}")
        summary["page_appearance"] = appearance
        log(f"[inspect page] bg #0F172A title ok template={template_after!r} (intact)")

        card = require_obj("header_card")
        if int(num(card.get("corner_radius"))) != 10:
            fail(f"inspect header_card corner_radius={card.get('corner_radius')!r} != 10")
        grad = require_block(card, "gradient", "header_card")
        if grad.get("mode") != "top_to_bottom" or color_hex(grad.get("color")) != "#0F172A":
            fail(f"inspect header_card gradient mismatch: {compact(grad)}")
        eff = require_block(card, "effect_3d", "header_card")
        if eff.get("style") != "raised" or int(num(eff.get("depth"))) != 2:
            fail(f"inspect header_card effect_3d mismatch: {compact(eff)}")
        if str(card.get("line_color_hex") or "").upper() != "#334155":
            fail(f"inspect header_card line_color_hex={card.get('line_color_hex')!r} != #334155")
        summary["header_card"] = {"corner_radius": card.get("corner_radius"),
                                  "gradient": grad, "effect_3d": eff}
        log("[inspect header_card] corner 10 gradient #0F172A effect raised/2 line #334155 OK")

        badge = require_obj("plant_badge")
        summary["plant_badge"] = {"an": badge.get("an"), "class": badge.get("class"),
                                  "type": badge.get("object_type")}
        log(f"[inspect plant_badge] present AN={badge.get('an')} "
            f"class={badge.get('class')!r} type={badge.get('object_type')!r} OK")

        title_obj = require_obj("page_title")
        if title_obj.get("text_font") != "Segoe UI" or int(num(title_obj.get("text_font_size"))) != 22:
            fail(f"inspect page_title font mismatch: {compact(title_obj, 800)}")
        if str(title_obj.get("text_color_hex") or "").upper() != "#38BDF8":
            fail(f"inspect page_title text_color_hex={title_obj.get('text_color_hex')!r} != #38BDF8")
        log("[inspect page_title] Segoe UI 22pt #38BDF8 OK")

        pipe = require_obj("process_pipe")
        if str(pipe.get("class", "")).lower() != "pipe":
            fail(f"inspect process_pipe class={pipe.get('class')!r} != Pipe")
        # HIGH #1 LIVE PROOF: no explicit filled was sent, yet the pipe
        # must round-trip filled=true with a TrueColor fill. With a
        # fill_color_animation attached, the top-level fill_color_hex
        # reports the animation OFF colour (#475569, state 0) - the
        # running colour #06B6D4 is proved on animation state 1 below
        # (both states round-tripped verbatim in the first live run).
        if pipe.get("filled") is not True:
            fail(f"inspect process_pipe filled={pipe.get('filled')!r} != True "
                 f"(High #1 auto-fill NOT proved); obj={compact(pipe, 1200)}")
        if str(pipe.get("fill_color_hex") or "").upper() not in ("#06B6D4", "#475569"):
            fail(f"inspect process_pipe fill_color_hex={pipe.get('fill_color_hex')!r} "
                 f"unexpected (High #1 auto-fill NOT proved); obj={compact(pipe, 1200)}")
        ppts = pipe.get("points") or []
        expected_pipe = points(205, mid_y, 410, mid_y, 410, low_y, 885, low_y)
        if len(ppts) != 4 or any(int(num(p.get("x"))) != e["x"] or int(num(p.get("y"))) != e["y"]
                                 for p, e in zip(ppts, expected_pipe)):
            fail(f"inspect process_pipe points mismatch: {compact(ppts)} != {expected_pipe}")
        pfa = require_block(pipe, "fill_color_animation", "process_pipe")
        pfa1 = state_by_index(pfa.get("states") or [], 1)
        pfa0 = state_by_index(pfa.get("states") or [], 0)
        if pfa.get("mode") != "on_off" or pfa1 is None or color_hex(pfa1.get("color")) != "#06B6D4":
            fail(f"inspect process_pipe fill_color_animation mismatch: {compact(pfa, 1000)}")
        summary["process_pipe"] = {"fill_color_hex": pipe.get("fill_color_hex"),
                                   "fill_color_animation_state1": pfa1,
                                   "state0": pfa0}
        log(f"[inspect process_pipe] class Pipe fill #06B6D4 (auto-fill, no filled sent) "
            f"+ on_off animation state1 #06B6D4 OK; state0={color_hex(pfa0.get('color')) if pfa0 else '(absent per ADR-0020 idx-0 quirk)'}")

        arrow = require_obj("flow_arrow")
        if str(arrow.get("class", "")).lower() != "polylinev2":
            fail(f"inspect flow_arrow class={arrow.get('class')!r} != PolyLineV2")
        if not arrow.get("closed"):
            fail(f"inspect flow_arrow closed != true: {compact(arrow, 800)}")
        # HIGH #1 LIVE PROOF (closed polygon): no explicit filled sent.
        if arrow.get("filled") is not True:
            fail(f"inspect flow_arrow filled={arrow.get('filled')!r} != True "
                 f"(High #1 auto-fill NOT proved); obj={compact(arrow, 1200)}")
        if str(arrow.get("fill_color_hex") or "").upper() != "#38BDF8":
            fail(f"inspect flow_arrow fill_color_hex={arrow.get('fill_color_hex')!r} "
                 f"!= #38BDF8 (High #1 auto-fill NOT proved); obj={compact(arrow, 1200)}")
        summary["flow_arrow"] = {"fill_color_hex": arrow.get("fill_color_hex")}
        log("[inspect flow_arrow] PolyLineV2 closed fill #38BDF8 (auto-fill, no filled sent) OK")

        for ref, tag, pair in (("pump_set", TAG_BOOSTER, pump_pair),
                               ("valve_set", TAG_VALVE, valve_pair)):
            obj = require_obj(ref)
            ss = require_block(obj, "symbol_set", ref)
            if ss.get("mode") != "on_off":
                fail(f"inspect {ref}: symbol_set.mode={ss.get('mode')!r} != on_off")
            exprs = ss.get("expressions") or []
            if not exprs or str(exprs[0]).lower() != tag.lower():
                fail(f"inspect {ref}: expressions={exprs} != [{tag}]")
            f0 = state_by_index(ss.get("symbols") or [], 0)
            f1 = state_by_index(ss.get("symbols") or [], 1)
            if f0 is None or f1 is None:
                fail(f"inspect {ref}: frames 0/1 must round-trip: {compact(ss.get('symbols'), 1000)}")
            if str(f0.get("symbol_name")).lower() != str(pair[1]).lower() \
                    or str(f1.get("symbol_name")).lower() != str(pair[3]).lower():
                fail(f"inspect {ref}: frames {f0.get('symbol_name')} / {f1.get('symbol_name')} "
                     f"!= chosen {pair[1]} / {pair[3]}")
            summary[ref] = {"frame0": f"{f0.get('symbol_name')}@{f0.get('library_name')}",
                            "frame1": f"{f1.get('symbol_name')}@{f1.get('library_name')}",
                            "width": obj.get("width"), "height": obj.get("height")}
            log(f"[inspect {ref}] on_off {tag} {f0.get('symbol_name')} -> "
                f"{f1.get('symbol_name')} scaled {obj.get('width')}x{obj.get('height')} OK")

        tank = require_obj("clearwell_tank")
        fl = require_block(tank, "fill_level", "clearwell_tank")
        if fl.get("expression") != TAG_LEVEL or fl.get("direction") != "up" \
                or num(fl.get("range_max")) != 100.0 \
                or color_hex(fl.get("background_color")) != "#0F172A":
            fail(f"inspect clearwell_tank fill_level mismatch: {compact(fl, 1000)}")
        if str(tank.get("fill_color_hex") or "").upper() != "#06B6D4":
            fail(f"inspect clearwell_tank fill_color_hex={tank.get('fill_color_hex')!r} != #06B6D4")
        summary["clearwell_tank"] = {"fill_level": fl}
        log("[inspect clearwell_tank] fill_level up 0..100 bg #0F172A fill #06B6D4 OK")

        kpi0 = require_obj(kpi_refs[0][0])
        if kpi0.get("display_format") != "###.#":
            fail(f"inspect {kpi_refs[0][0]} display_format={kpi0.get('display_format')!r} != ###.#")
        if int(num(kpi0.get("text_font_size"))) != 20 \
                or str(kpi0.get("text_color_hex") or "").upper() != "#F8FAFC":
            fail(f"inspect {kpi_refs[0][0]} typography mismatch: {compact(kpi0, 800)}")
        if require_block(kpi0, "display_value", kpi_refs[0][0]) is None:
            fail(f"inspect {kpi_refs[0][0]} missing display_value block")
        summary["kpi_level"] = {"display_format": kpi0.get("display_format")}
        log(f"[inspect {kpi_refs[0][0]}] ###.# 20pt bold #F8FAFC display_value OK")

        for ref, tag, call in (("btn_booster", TAG_BOOSTER, "ToggleBooster()"),
                               ("btn_valve", TAG_VALVE, "ToggleInletValve()")):
            btn = require_obj(ref)
            bb = require_block(btn, "button", ref)
            if "TOGGLE" not in str(bb.get("text") or "").upper():
                fail(f"inspect {ref}: button.text={bb.get('text')!r} missing TOGGLE")
            if bb.get("text_font") != "SA_Button":
                fail(f"inspect {ref}: button.text_font={bb.get('text_font')!r} != SA_Button "
                     f"(PGBUTTON logical font rule)")
            bt = require_block(btn, "touch", ref)
            bdown = (bt.get("down") or {}).get("expression") or ""
            if bdown != call:
                fail(f"inspect {ref}: touch.down={bdown!r} != {call!r}")
            ba = require_block(btn, "access", ref)
            if not ba.get("name") or not str(ba.get("tooltip") or ""):
                fail(f"inspect {ref}: access mismatch: {compact(ba, 800)}")
            summary[ref] = {"button": bb, "touch_down": bdown}
            log(f"[inspect {ref}] SA_Button + touch {call} + access OK")

        stext = require_obj("state_text")
        ds = require_block(stext, "display_states", "state_text")
        ds0 = state_by_index(ds.get("states") or [], 0)
        ds1 = state_by_index(ds.get("states") or [], 1)
        if ds.get("mode") != "on_off" or not ds0 or ds0.get("text") != "STANDBY" \
                or not ds1 or ds1.get("text") != "RUNNING":
            fail(f"inspect state_text display_states mismatch: {compact(ds, 1000)}")
        summary["state_text"] = ds
        log("[inspect state_text] display_states STANDBY/RUNNING OK")

        pill = require_obj("alarm_pill")
        pfa2 = require_block(pill, "fill_color_animation", "alarm_pill")
        a1 = state_by_index(pfa2.get("states") or [], 1)
        a0 = state_by_index(pfa2.get("states") or [], 0)
        if pfa2.get("mode") != "on_off" or a1 is None \
                or color_hex(a1.get("color")) != "#EF4444" \
                or flash_hex(a1.get("color")) != "#FACC15":
            fail(f"inspect alarm_pill fill_color_animation state1 mismatch: {compact(pfa2, 1200)}")
        summary["alarm_pill"] = {"state1": a1, "state0": a0,
                                 "has_alarm_indicator": "alarm_indicator" in pill}
        log(f"[inspect alarm_pill] on_off #EF4444 flash #FACC15 when {TAG_ALARM} OK; "
            f"state0={color_hex(a0.get('color')) if a0 else '(absent per ADR-0020 idx-0 quirk)'}")

        trend = require_obj("live_trend")
        if str(trend.get("class", "")).lower() != "trend":
            fail(f"inspect live_trend class={trend.get('class')!r} != Trend")
        tb = require_block(trend, "trend", "live_trend")
        if int(num(tb.get("samples"))) != 120 or int(num(tb.get("pixels_per_sample"))) != 2:
            fail(f"inspect live_trend samples/px mismatch: {compact(tb, 800)}")
        pens = tb.get("pens") or []
        if len(pens) < 2 or str(pens[0].get("expression")).lower() != TAG_LEVEL.lower() \
                or color_hex(pens[0].get("color")) != "#06B6D4" \
                or str(pens[1].get("expression")).lower() != TAG_PRESSURE.lower() \
                or color_hex(pens[1].get("color")) != "#22C55E":
            fail(f"inspect live_trend pens mismatch: {compact(pens, 1000)}")
        summary["live_trend"] = tb
        log("[inspect live_trend] Trend 120 samples px=2 pens Level #06B6D4 / Pressure #22C55E OK")

        grp = require_obj("legend_group")
        if str(grp.get("class", "")).lower() != "group":
            fail(f"inspect legend_group class={grp.get('class')!r} != Group")
        summary["legend_group"] = {"an": grp.get("an"), "class": grp.get("class")}
        log("[inspect legend_group] class Group OK (children absorbed semantics per V3.2 gate)")

        report["inspect_summary"] = summary

        # ---- Builder preview (full-res) -----------------------------------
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
                 "comment": "WaterPlantV32 startup page"},
                {"section": "MultiMonitors", "name": "StartupPageScreen1", "value": PAGE,
                 "comment": "WaterPlantV32 SA screen-1 startup page"},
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
        compile_attempts = []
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
            compile_attempts.append(f"attempt{attempt} [{code}] {msg[:300]}")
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
        nonblocking = [d for d in diagnostics if d not in blocking]
        report["compile"] = {
            "success": compile_data.get("success"),
            "diagnostic_count": compile_data.get("diagnostic_count", len(diagnostics)),
            "error_fatal_count": len(blocking),
            "other_count": len(nonblocking),
            "blocking": blocking,
            "other": nonblocking,
            "attempt_failures": compile_attempts,
        }
        log(f"[compile] success={compile_data.get('success')} "
            f"diagnostics={len(diagnostics)} error/fatal={len(blocking)} "
            f"other={len(nonblocking)}")
        for d in diagnostics:
            log(f"  DIAG {compact(d, 800)}")
        if not compile_data.get("success"):
            fail(f"compile success != true: {compact(compile_data, 2000)}")
        if blocking:
            fail(f"compile has ERROR/FATAL diagnostics: {compact(blocking, 1500)}")

        # ---- Close + configure computer setup (dry-run then live) -------
        if not close_citect_sessions("before configure_computer_setup"):
            fail("Citect processes still running before configure_computer_setup")

        dry = builder.data("configure_computer_setup(dry)",
                           "configure_computer_setup", {
                               "project_name": PROJECT, "dry_run": True}, timeout=600)
        builder.note("configure_computer_setup(dry)",
                     ini_path=dry.get("ini_path"),
                     change_count=dry.get("change_count"),
                     startup_page_from_param=dry.get("startup_page_from_param"))
        log(f"[configure dry] startup={dry.get('startup_page_from_param')!r} "
            f"changes={dry.get('change_count')}")
        if dry.get("startup_page_from_param") != PAGE:
            fail(f"configure dry-run startup_page_from_param != {PAGE}: "
                 f"{dry.get('startup_page_from_param')!r}")

        cfg = builder.data("configure_computer_setup", "configure_computer_setup", {
            "project_name": PROJECT, "dry_run": False}, timeout=600)
        builder.note("configure_computer_setup",
                     ini_path=cfg.get("ini_path"),
                     change_count=cfg.get("change_count"),
                     backups=cfg.get("backups"),
                     operation_id=cfg.get("operation_id"),
                     startup_page_from_param=cfg.get("startup_page_from_param"))
        report["configure"] = {
            "dry_run": {"ini_path": dry.get("ini_path"),
                        "change_count": dry.get("change_count"),
                        "startup_page_from_param": dry.get("startup_page_from_param")},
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
             "--scenario", "standby"],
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
            log(f"[runtime] direct Modbus State1 (standby seed): {direct1}")
            for k in ("booster", "valve", "alarm"):
                if direct1[k] != STATE1[k]:
                    fail(f"scripted State1 direct-read mismatch {k}: {direct1[k]} != {STATE1[k]}")
            for k in ("level", "pressure", "flow", "setpoint"):
                if abs(direct1[k] - STATE1[k]) > 0.01:
                    fail(f"scripted State1 float mismatch {k}: {direct1}")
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
            for tag, key in ((TAG_BOOSTER, "booster"), (TAG_VALVE, "valve"),
                             (TAG_ALARM, "alarm")):
                v = tag_num(values, tag)
                if v is None or int(round(v)) != int(st[key]):
                    return False
            lv = tag_num(values, TAG_LEVEL)
            pv = tag_num(values, TAG_PRESSURE)
            fv = tag_num(values, TAG_FLOW)
            sv = tag_num(values, TAG_SETPOINT)
            return (lv is not None and abs(lv - st["level"]) <= 0.75
                    and pv is not None and abs(pv - st["pressure"]) <= 0.35
                    and fv is not None and abs(fv - st["flow"]) <= 0.75
                    and sv is not None and abs(sv - st["setpoint"]) <= 0.75)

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

            served["state1"] = poll_until("State1-STANDBY", STATE1)
            shot1 = capture_screenshot("State1")
            SHOT1_PNG.write_bytes(shot1)
            runtime_info["screenshot1"] = {"path": str(SHOT1_PNG), "bytes": len(shot1),
                                           "dims": list(png_dimensions(shot1) or [])}
            log(f"[screenshot1] saved {SHOT1_PNG}")

            mb = ModbusClient()
            try:
                mb.write_state(STATE2)
                direct2 = mb.read_state()
                log(f"[runtime] direct Modbus State2 after FC05/FC16 writes: {direct2}")
                runtime_info["direct_state2"] = direct2
            finally:
                mb.close()

            served["state2"] = poll_until("State2-RUNNING", STATE2)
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

        # Stop the scripted simulator cleanly; port 1512 must be free.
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
        report["port_1512_free_after"] = not still_open
        log(f"[teardown] port 1512 free after simulator stop: {not still_open}")
        if still_open:
            fail("port 1512 still accepting connections after simulator stop")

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
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
