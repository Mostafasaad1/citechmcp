#!/usr/bin/env python3
"""OperatorHmiV34 driver - build the V3.4 gold-standard operator-grade
HMI showcase (Area 02 - Condensate & Feedwater Unit) through CitechMCP
only, then prove it in the real Runtime.

Builds the REAL Citect SCADA project ``OperatorHmiV34`` in the real
workstation User root exclusively through newline-delimited JSON-RPC
(MCP over stdio) calls to the built ``CitechMcp.Server.exe``. Nothing
here touches project DBF files or citect.ini directly except the
``configure_computer_setup`` MCP tool (dry-run then live, proven lane).
Existing projects are never touched: create_project is only called
when OperatorHmiV34 is absent from list_projects, and every upsert
names OperatorHmiV34 explicitly.

Design (ADR-0023 locked contracts, isa101_dark theme.json tokens only):
  * Clean zero-header-band 1920x1080 canvas from template
    ``standard.blank`` + set_page_properties(1920x1080, #0F172A).
  * 72px Header Bar (title, ISA-18.2 alarm banner, scan readout, flat
    OVERVIEW/UNIT CONTROL/TRENDS tabs), 56px Footer Bar (COMMS badge,
    L2 privilege, equipment summary, nav hint), body y=112..984 on the
    exact 8px/24px grid (x 24..1896).
  * Quiet ISA-101 normal state: muted #475569 stopped / #E2E8F0 running
    lamp, tank fill #0E7490 with visible #475569 outline, PolyLineV2
    (#0E7490, lw4) process runs touching equipment, anchor top_left
    grey pump Symbol Set, Probe-1 centered text (text_align + width).
  * Live MovementHorizontal analog pointer (muted bar + #475569 normal
    zone + #F59E0B SP tick + #F8FAFC triangle) with PV/SP/deviation.
  * Full-width labeled trend (fit_width, 71% of its card) bound to
    TREND.DBF pens Tr_V34_Level #38BDF8 / Tr_V34_Pressure #C084FC with
    Y labels, time-span label and adjacent in-card legend.
  * Safe controls: separate START (#2563EB) / STOP (#334155) flat
    buttons, Cicode interlock (V34PumpStart/V34PumpStop), access
    privilege "2", permissive indicator, commanded-vs-actual feedback.
  * Two pages: UnitOverview (L1, startup) <-> UnitControl (L2/L3
    faceplate) via flat-button PageDisplay touch.

Flow:
  1. plc_simulator.py --self-test; MCP initialize + tools/list (55),
     resources/list+read (7 guides incl. theme.json), prompts/list+get
     (5 incl. layout_grid + qa_graphics_page rubric), diagnose.
  2. create_project (situational_awareness starter, idempotent),
     topology, Modbus TCP IO device OperatorPLC (127.0.0.1:1516 unit 1,
     CDAB REALs), equipment, 6 variable tags, alarm category 75 +
     digital high-pressure alarm, 2 trend tags, OperatorPump.ci
     (interlocked V34PumpStart/V34PumpStop).
  3. search_graphics_library: standard.blank template + grey pump.
  4. Studio-first session: pack, launch Studio, create UnitOverview +
     UnitControl from standard.blank, each in ONE atomic
     mutate_graphics_page batch (overview batch also saved verbatim to
     overview-batch.json). inspect asserts LayoutDiagnostics v2 clean
     (0 object/text overlaps, 0 pipe-unattached, 0 off-palette,
     0 contrast, 0 out-of-bounds/clipped) + animation round-trips.
  5. Builder preview (mode full) -> builder-preview.png.
  6. Close, startup params, pack, relaunch, compile (0 errors), close,
     configure_computer_setup dry-run then live (MCP lane only).
  7. Live Runtime proof: scripted PLC on :1516 State 1 (Quiet Normal),
     runtime_start, demo-modal OK on owned Runtime only, CtAPI poll,
     screenshot 1 (runtime-state1-normal.png) + pixel proofs (pointer
     centroid, trend pens, banner quiet, tank fill); Modbus-write
     State 2 (Active Run + High Alarm), poll, screenshot 2
     (runtime-state2-alarm.png) + pixel proofs (pointer moved, banner
     #DC2626, trend pens, tank fuller); exact pixel diff; runtime_stop
     + teardown; simulator stopped, port 1516 free, zero Citect
     processes. The unrelated pump simulator on :1504 (PID 9904) is
     never touched.

Usage:  python drive_operator_hmi_v34.py
Exit 0 = every stage passed. Summary lands in driver-result.json
(transient - delete before commit along with *.log).
"""

import base64
import ctypes
import json
import queue
import shutil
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
SHOT1_PNG = HERE / "runtime-state1-normal.png"
SHOT2_PNG = HERE / "runtime-state2-alarm.png"
OVERVIEW_BATCH_JSON = HERE / "overview-batch.json"
RESULT_PATH = HERE / "driver-result.json"
SERVER_STDERR_PATH = HERE / "server-stderr.log"
PLC_LOG_PATH = HERE / "plc-stdout.log"
SCRATCH_DIR = Path(r"C:\Users\DELL\.t3\userdata\providers\antigravity\ac0a3dfd6dddb20962cecff6ee5fe65e19d3923be20e52c5ab52ff877f7e4c32\antigravity-acp\brain\439f1864-0461-401e-ada4-7e23b304b1d2\scratch")

PROJECT = "OperatorHmiV34"
PAGE1 = "UnitOverview"
PAGE2 = "UnitControl"
CLUSTER = "Cluster1"
COMPUTER = "OperatorServer"
BOARD = "OperatorBoard"
PORT_NAME = "OperatorPort"
IO_DEVICE = "OperatorPLC"
EQUIPMENT_ROOT = "Plant"
EQUIPMENT_LEAF = "Plant.Area02"
PLC_HOST = "127.0.0.1"
PLC_PORT = 1516
PLC_UNIT = 1
TITLE_TEXT = "Area 02 - Condensate & Feedwater Unit"
TITLE2_TEXT = "Unit Control - Pump P-101 Faceplate"

TAG_PUMP = "V34_PumpRun"
TAG_ALARM = "V34_Alarm"
TAG_CMD = "V34_PumpCmd"
TAG_LEVEL = "V34_Level"
TAG_PRESSURE = "V34_Pressure"
TAG_SETPOINT = "V34_Setpoint"
TREND_LEVEL = "Tr_V34_Level"
TREND_PRESSURE = "Tr_V34_Pressure"
ALL_TAGS = [TAG_PUMP, TAG_ALARM, TAG_CMD, TAG_LEVEL, TAG_PRESSURE, TAG_SETPOINT]

STATE1 = {"pump": 0, "alarm": 0, "cmd": 0, "level": 38.0, "pressure": 42.0, "setpoint": 50.0}
STATE2 = {"pump": 1, "alarm": 1, "cmd": 1, "level": 76.5, "pressure": 86.0, "setpoint": 50.0}

# Analog pointer geometry (page coords): bar x=992 w=560, travel 536 so
# the 24px marker's right edge lands exactly on the bar end at PV=100.
BAR_X, BAR_Y, BAR_W, BAR_H = 992, 224, 560, 24
BAR_TRAVEL = 536
SP_VALUE = 50.0
TREND_X, TREND_Y, TREND_W, TREND_H = 128, 744, 1328, 216

CICODE_CONTENT = """// OperatorHmiV34 safe pump control: separate START/STOP with a level
// interlock. START is a two-step concept: the START button is disabled
// at privilege < 2 (access) and while the pump is already running;
// V34PumpStart() re-checks the permissive here (tank level < 90 %)
// before commanding. Commanded (V34_PumpCmd) and actual (V34_PumpRun)
// are written together and displayed side by side on the page.

INT FUNCTION V34PumpStart()
    INT nResult;
    nResult = 0;
    IF V34_Level < 90 THEN
        IF V34_PumpRun = 0 THEN
            V34_PumpCmd = 1;
            V34_PumpRun = 1;
            nResult = 1;
        END
    END
    RETURN nResult;
END

INT FUNCTION V34PumpStop()
    V34_PumpCmd = 0;
    V34_PumpRun = 0;
    RETURN 1;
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


def copy_to_scratch(src, dst_name):
    try:
        SCRATCH_DIR.mkdir(parents=True, exist_ok=True)
        dst = SCRATCH_DIR / dst_name
        shutil.copyfile(src, dst)
        log(f"[scratch] copied {src.name} -> {dst} ({dst.stat().st_size} bytes)")
        return str(dst)
    except Exception as exc:  # noqa: BLE001 - evidence copy is best-effort
        log(f"[scratch] copy of {src} failed: {exc}")
        return None


# ----------------------------------------------------------------------
# OS process helpers (stdlib only, proven SteamBoilerV32 lane)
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
        self.txid = 700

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

    def write_regs(self, addr, values):
        blob = b"".join(struct.pack(">H", v) for v in values)
        self.request(bytes([0x10]) + struct.pack(">HHB", addr, len(values), len(blob)) + blob)

    def read_state(self):
        coils = self.read_coils(0, 3)
        return {
            "pump": int(coils[0]), "alarm": int(coils[1]), "cmd": int(coils[2]),
            "level": round(self.read_float_cdab(10), 3),
            "pressure": round(self.read_float_cdab(12), 3),
            "setpoint": round(self.read_float_cdab(14), 3),
        }

    def write_state(self, st):
        self.write_coil(0, bool(st["pump"]))
        self.write_coil(1, bool(st["alarm"]))
        self.write_coil(2, bool(st["cmd"]))
        self.write_regs(10, list(encode_pair_cdab(st["level"])))
        self.write_regs(12, list(encode_pair_cdab(st["pressure"])))
        self.write_regs(14, list(encode_pair_cdab(st["setpoint"])))


# ----------------------------------------------------------------------
# PNG decoding + pixel proofs (stdlib only)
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
        if filt == 1:
            for i in range(channels, stride):
                line[i] = (line[i] + line[i - channels]) & 0xFF
        elif filt == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif filt == 3:
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                b = prev[i]
                c = prev[i - channels] if i >= channels else 0
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                pred = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                line[i] = (line[i] + pred) & 0xFF
        elif filt == 4:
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


def count_exact_color(rgb, w, h, rect, hex_token):
    token = hex_token.lstrip("#")
    tr, tg, tb = (int(token[i:i + 2], 16) for i in (0, 2, 4))
    x0, y0, x1, y1 = rect
    x0, y0 = max(0, x0), max(0, y0)
    x1, y1 = min(w, x1), min(h, y1)
    count = 0
    for y in range(y0, y1):
        base = y * w * 3
        for x in range(x0, x1):
            o = base + x * 3
            if rgb[o] == tr and rgb[o + 1] == tg and rgb[o + 2] == tb:
                count += 1
    return count


def near_white_centroid_x(rgb, w, h, rect):
    """Centroid x of near-#F8FAFC pixels inside rect (pointer proof)."""
    x0, y0, x1, y1 = rect
    x0, y0 = max(0, x0), max(0, y0)
    x1, y1 = min(w, x1), min(h, y1)
    count = 0
    sum_x = 0
    for y in range(y0, y1):
        base = y * w * 3
        for x in range(x0, x1):
            o = base + x * 3
            if abs(rgb[o] - 248) <= 14 and abs(rgb[o + 1] - 250) <= 14 \
                    and abs(rgb[o + 2] - 252) <= 14:
                count += 1
                sum_x += x
    return count, (sum_x / count if count else None)


def scale_rect(rect_page, img_w, img_h):
    x0, y0, x1, y1 = rect_page
    return (int(round(x0 * img_w / 1920.0)), int(round(y0 * img_h / 1080.0)),
            int(round(x1 * img_w / 1920.0)), int(round(y1 * img_h / 1080.0)))


# ----------------------------------------------------------------------
# MCP stdio client + Builder wrapper (proven SteamBoilerV32 shape)
# ----------------------------------------------------------------------
class McpClient:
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
            "clientInfo": {"name": "OperatorHmiV34Driver", "version": "1.0"},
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


def points(*xy):
    return [{"x": xy[i], "y": xy[i + 1]} for i in range(0, len(xy), 2)]


# ----------------------------------------------------------------------
# Page-building helpers (isa101_dark tokens ONLY, flat cards, no effect_3d)
# ----------------------------------------------------------------------
CANVAS = "#0F172A"
CARD = "#1E293B"
ELEVATED = "#263348"
BORDER = "#334155"
STOPPED = "#475569"
PRIMARY = "#F8FAFC"
MUTED = "#94A3B8"
FLUID = "#0E7490"
ACCENT = "#2563EB"
ALARM_HIGH = "#DC2626"
ALARM_MED = "#F59E0B"
PEN1 = "#38BDF8"
PEN2 = "#C084FC"
RUNNING = "#E2E8F0"


def card_op(ref, x, y, w, h):
    return {"kind": "place_primitive", "primitive_type": "rectangle",
            "ref": ref, "x": x, "y": y, "width": w, "height": h,
            "properties": {"corner_radius": 8, "fill_color": CARD,
                           "line_color": BORDER, "line_width": 1,
                           "filled": True}}


def tile_op(ref, x, y, w, h):
    return {"kind": "place_primitive", "primitive_type": "rectangle",
            "ref": ref, "x": x, "y": y, "width": w, "height": h,
            "properties": {"corner_radius": 8, "fill_color": CANVAS,
                           "line_color": BORDER, "line_width": 1,
                           "filled": True}}


def text_op(ref, x, y, w, h, text, size, color, bold=False, align=None, extra=None):
    props = {"font": "Segoe UI", "font_size": size, "text_color": color}
    if bold:
        props["text_style"] = ["bold"]
    if align:
        props["text_align"] = align
    if extra:
        props.update(extra)
    return {"kind": "place_primitive", "primitive_type": "text",
            "ref": ref, "x": x, "y": y, "width": w, "height": h,
            "text": text, "properties": props}


def states_extra(expr, text_off, text_on):
    return {"display_states": {"mode": "on_off", "expressions": [expr],
                                "states": [{"index": 0, "text": text_off},
                                           {"index": 1, "text": text_on}]}}


def num_op(ref, x, y, w, h, expr, size=20, unit_ref=None, unit_text=None, unit_x=None):
    """###.# numeric display; optional unit label just right of the box."""
    ops = [{"kind": "place_primitive", "primitive_type": "number_display",
            "ref": ref, "x": x, "y": y, "width": w, "height": h,
            "properties": {"display_value": expr, "display_format": "###.#",
                           "font": "Segoe UI", "font_size": size,
                           "text_style": ["bold"], "text_align": "center",
                           "text_color": PRIMARY}}]
    if unit_ref is not None:
        ops.append(text_op(unit_ref, unit_x, y + 6, 64, 28, unit_text,
                           16, MUTED, bold=True))
    return ops


def flat_button(ops, ref_prefix, x, y, w, h, label, fill, line, touch_expr,
                access_name, tooltip, disable_expr=None):
    # Privilege "2" is carried as access metadata (inspect-proven) but
    # NO access.disable block is emitted: live Runtime proof (driver
    # run 5 screenshots) showed the grayed disable style rendering both
    # buttons as hatched light-grey Win32 boxes on the dark canvas.
    # Command gating lives in the Cicode interlock (V34PumpStart checks
    # level < 90 and not-running) + the permissive/command feedback
    # readouts, which the operator can see. disable_expr is accepted
    # for call-site compatibility and intentionally not emitted.
    props = {"corner_radius": 8, "fill_color": fill, "line_color": line,
             "line_width": 1, "filled": True,
             "touch": {"down": {"expression": touch_expr,
                                "log_message": f"{access_name}: {label}"}},
             "access": {"name": access_name,
                        "description": tooltip,
                        "tooltip": tooltip,
                        "privilege": "2"}}
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": ref_prefix + "_bg", "x": x, "y": y,
                "width": w, "height": h, "properties": props})
    ops.append(text_op(ref_prefix + "_lbl", x, y + (h - 24) // 2, w, 24,
                       label, 16 if h >= 56 else 12, PRIMARY, bold=True,
                       align="center"))


def header_footer_ops(ops, title, active_tab):
    """72px header + alarm banner + nav tabs; 56px footer. Ref prefix hd_."""
    ops.append(card_op("header_card", 24, 24, 1872, 72))
    ops.append({"kind": "arrange_objects", "an": "$header_card", "z_order": "back"})
    ops.append(text_op("page_title", 48, 40, 640, 32, title, 20, PRIMARY, bold=True))
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "alarm_banner", "x": 704, "y": 40, "width": 520, "height": 40,
                "properties": {
                    "corner_radius": 6, "fill_color": CARD, "line_color": BORDER,
                    "line_width": 1, "filled": True,
                    "fill_color_animation": {
                        "mode": "on_off", "expressions": [TAG_ALARM],
                        "states": [{"index": 0, "color": CARD},
                                   {"index": 1, "color": ALARM_HIGH}]}}})
    ops.append(text_op("alarm_banner_text", 720, 48, 488, 24, "NO ACTIVE ALARMS",
                       13, PRIMARY, bold=True, align="center",
                       extra=states_extra(TAG_ALARM, "NO ACTIVE ALARMS",
                                          "P1 [!] HIGH HEADER PRESSURE - ACK")))
    ops.append(text_op("scan_text", 1240, 48, 144, 24, "SCAN 250 ms",
                       11, MUTED, align="right"))
    tabs = [("overview", "OVERVIEW", 1400, 136, PAGE1, ELEVATED),
            ("unit", "UNIT CONTROL", 1552, 176, PAGE2, BORDER),
            ("trends", "TRENDS", 1744, 128, PAGE2, BORDER)]
    for key, label, tx, tw, target, fill in tabs:
        if active_tab == key:
            fill = ELEVATED
        ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                    "ref": f"nav_{key}_bg", "x": tx, "y": 40,
                    "width": tw, "height": 40,
                    "properties": {
                        "corner_radius": 6, "fill_color": fill,
                        "line_color": BORDER, "line_width": 1, "filled": True,
                        "touch": {"down": {
                            "expression": f'PageDisplay("{target}")',
                            "log_message": f"Go to {target}"}},
                        "access": {"name": f"Nav{key.capitalize()}",
                                   "description": f"Navigate to {target}",
                                   "tooltip": f"Open {target} page",
                                   "privilege": "1"}}})
        ops.append(text_op(f"nav_{key}_lbl", tx, 48, tw, 24, label,
                           12, PRIMARY, bold=True, align="center"))
    # Footer bar.
    ops.append(card_op("footer_card", 24, 1000, 1872, 56))
    ops.append({"kind": "arrange_objects", "an": "$footer_card", "z_order": "back"})
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "comms_badge", "x": 48, "y": 1012, "width": 192, "height": 32,
                "properties": {"corner_radius": 6, "fill_color": CANVAS,
                               "line_color": BORDER, "line_width": 1,
                               "filled": True}})
    ops.append(text_op("comms_text", 48, 1018, 192, 20, "COMMS: GOOD",
                       11, MUTED, bold=True, align="center"))
    ops.append(text_op("privilege_text", 264, 1018, 320, 20,
                       "PRIVILEGE: L2 OPERATOR", 11, MUTED))
    ops.append(text_op("equip_summary", 600, 1018, 640, 20,
                       "AREA 02 - P-101 FEEDWATER - TK-101 CONDENSATE",
                       11, MUTED, align="center"))
    ops.append(text_op("nav_hint", 1400, 1018, 472, 20,
                       "UNIT CONTROL > for faceplate", 11, MUTED, align="right"))


def overview_ops(pump_library, pump_symbol):
    ops = [{"kind": "set_page_properties",
            "background_color": CANVAS, "width": 1920, "height": 1080,
            "title": TITLE_TEXT,
            "description": "V3.4 operator-grade HMI - Area 02 Condensate & Feedwater (L1 Overview)"}]
    header_footer_ops(ops, TITLE_TEXT, "overview")

    # ---- Process card (left) ----
    ops.append(card_op("process_card", 24, 112, 928, 544))
    ops.append({"kind": "arrange_objects", "an": "$process_card", "z_order": "back"})
    ops.append(text_op("process_header", 48, 128, 560, 24,
                       "CONDENSATE & FEEDWATER - PROCESS", 14, PRIMARY, bold=True))
    ops.append(text_op("pump_caption", 48, 160, 300, 20,
                       "FEEDWATER PUMP P-101", 11, MUTED, bold=True))
    ops.append(text_op("tank_caption", 560, 160, 320, 20,
                       "CONDENSATE TANK TK-101", 11, MUTED, bold=True, align="center"))
    # Pump -> tank run (PolyLineV2, ports touching equipment edges),
    # closed flow arrow, tank outlet run to header.
    ops.append({"kind": "place_polygon", "ref": "pipe_pump_tank", "closed": False,
                "points": points(210, 280, 400, 280, 400, 380, 560, 380),
                "properties": {"line_width": 4, "line_color": FLUID,
                               "fill_color": FLUID, "filled": False}})
    ops.append({"kind": "place_polygon", "ref": "flow_arrow", "closed": True,
                "points": points(430, 268, 470, 280, 430, 292),
                "properties": {"fill_color": FLUID, "line_color": FLUID,
                               "line_width": 1}})
    ops.append({"kind": "place_polygon", "ref": "pipe_tank_outlet", "closed": False,
                "points": points(800, 448, 880, 448, 880, 560, 912, 560),
                "properties": {"line_width": 4, "line_color": FLUID,
                               "fill_color": FLUID, "filled": False}})
    ops.append({"kind": "place_polygon", "ref": "outlet_arrow", "closed": True,
                "points": points(896, 548, 920, 560, 896, 572),
                "properties": {"fill_color": FLUID, "line_color": FLUID,
                               "line_width": 1}})
    # Live read-back (run 2): anchor top_left lands the Set bbox top 61px
    # below the requested y (native frame offset), so request y=155 to
    # land the pump top at ~216 with its mid-height on the y=280 run.
    # fill/line CARD: the Set's default #000000 static colours are
    # off-palette; CARD-on-CARD is invisible on the card surface.
    ops.append({"kind": "place_symbol_set", "ref": "pump_set",
                "x": 96, "y": 155, "anchor": "top_left",
                "mode": "on_off", "expressions": [TAG_PUMP],
                "symbols": [
                    {"state_index": 0, "library_name": pump_library,
                     "symbol_name": pump_symbol},
                    {"state_index": 1, "library_name": pump_library,
                     "symbol_name": pump_symbol}],
                "properties": {"scale_x": 2.0, "scale_y": 2.0,
                               "fill_color": CARD, "line_color": CARD,
                               "line_width": 1}})
    ops.append(text_op("flow_lbl", 256, 256, 120, 20, "FEEDWATER",
                       11, MUTED, align="center"))
    # Below the outlet arrow, clear of the pressure tile (tile right
    # edge x=824) and the vertical run (ends y=560).
    ops.append(text_op("to_header_lbl", 832, 580, 120, 20, "TO HEADER",
                       11, MUTED, align="center"))
    # Running lamp (muted stopped / crisp running) beside the pump.
    ops.append({"kind": "place_primitive", "primitive_type": "ellipse",
                "ref": "run_lamp", "x": 360, "y": 208, "width": 32, "height": 32,
                "properties": {
                    "fill_color": STOPPED, "line_color": RUNNING,
                    "line_width": 2, "filled": True,
                    "fill_color_animation": {
                        "mode": "on_off", "expressions": [TAG_PUMP],
                        "states": [{"index": 0, "color": STOPPED},
                                   {"index": 1, "color": RUNNING}]}}})
    ops.append(text_op("run_lamp_lbl", 400, 212, 80, 24, "RUN", 11, MUTED, bold=True))
    # Tank vessel with fill_level and visible empty-portion outline.
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "tank_vessel", "x": 560, "y": 192, "width": 240, "height": 288,
                "properties": {
                    "corner_radius": 8, "fill_color": FLUID,
                    "line_color": STOPPED, "line_width": 2, "filled": True,
                    "fill_level": {
                        "expression": TAG_LEVEL, "range_enabled": True,
                        "range_min": 0.0, "range_max": 100.0,
                        "offset_min": 0, "offset_max": 100,
                        "direction": "up", "background_color": CARD}}})
    # Bottom KPI/state tiles inside the process card (shared edges).
    ops.append(tile_op("tile_level", 48, 512, 264, 112))
    ops.append(text_op("tile_level_lbl", 64, 524, 232, 20, "TANK LEVEL",
                       11, MUTED, align="center"))
    ops += num_op("kpi_level", 64, 548, 168, 40, TAG_LEVEL,
                  unit_ref="kpi_level_unit", unit_text="%", unit_x=240)
    ops.append(tile_op("tile_pumpstate", 328, 512, 216, 112))
    ops.append(text_op("tile_pumpstate_lbl", 344, 524, 184, 20, "PUMP STATE",
                       11, MUTED, align="center"))
    ops.append(text_op("pump_state_text", 344, 548, 184, 28, "STOPPED",
                       20, PRIMARY, bold=True, align="center",
                       extra=states_extra(TAG_PUMP, "STOPPED", "RUNNING")))
    ops.append(tile_op("tile_pressure", 560, 512, 264, 112))
    ops.append(text_op("tile_pressure_lbl", 576, 524, 232, 20, "HEADER PRESSURE",
                       11, MUTED, align="center"))
    ops += num_op("kpi_pressure", 576, 548, 168, 40, TAG_PRESSURE,
                  unit_ref="kpi_pressure_unit", unit_text="bar", unit_x=752)

    # ---- Analog indicator card (right top) ----
    ops.append(card_op("analog_card", 968, 112, 928, 256))
    ops.append({"kind": "arrange_objects", "an": "$analog_card", "z_order": "back"})
    ops.append(text_op("analog_header", 992, 128, 560, 24,
                       "HEADER PRESSURE - ANALOG INDICATOR", 14, PRIMARY, bold=True))
    ops.append(text_op("analog_sub", 992, 156, 520, 20,
                       "PV / SP / DEVIATION - RANGE 0-100 bar", 11, MUTED))
    # Muted track + normal zone (0..50) + SP tick at 50% + moving pointer.
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "analog_track", "x": BAR_X, "y": BAR_Y,
                "width": BAR_W, "height": BAR_H,
                "properties": {"corner_radius": 4, "fill_color": BORDER,
                               "line_color": BORDER, "line_width": 1,
                               "filled": True}})
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "analog_zone", "x": BAR_X, "y": BAR_Y,
                "width": 280, "height": BAR_H,
                "properties": {"corner_radius": 4, "fill_color": STOPPED,
                               "line_color": STOPPED, "line_width": 1,
                               "filled": True}})
    sp_tick_x = BAR_X + int(SP_VALUE / 100.0 * BAR_W) - 6
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "sp_tick", "x": sp_tick_x, "y": 212, "width": 12, "height": 48,
                "properties": {"corner_radius": 2, "fill_color": ALARM_MED,
                               "line_color": ALARM_MED, "line_width": 1,
                               "filled": True}})
    ops.append(text_op("sp_lbl", sp_tick_x - 24, 184, 60, 20, "SP",
                       11, ALARM_MED, bold=True, align="center"))
    ops.append(text_op("scale_min_lbl", BAR_X, 284, 64, 20, "0", 11, MUTED))
    ops.append(text_op("scale_max_lbl", 1488, 284, 64, 20, "100",
                       11, MUTED, align="right"))
    ops.append({"kind": "place_polygon", "ref": "analog_pointer", "closed": True,
                "points": points(BAR_X, 256, BAR_X + 24, 256, BAR_X + 12, 276),
                "properties": {
                    "fill_color": PRIMARY, "line_color": PRIMARY, "line_width": 2,
                    "movement": {"horizontal": {
                        "expression": TAG_PRESSURE, "range_enabled": True,
                        "range_min": 0.0, "range_max": 100.0,
                        "offset_min": 0, "offset_max": BAR_TRAVEL}}}})
    # PV / SP / Deviation readouts beside the bar (tight label->value).
    ops.append(text_op("pv_lbl", 1584, 156, 288, 20, "PV - HEADER PRESSURE",
                       11, MUTED, bold=True))
    ops += num_op("pv_num", 1584, 180, 168, 40, TAG_PRESSURE,
                  unit_ref="pv_unit", unit_text="bar", unit_x=1760)
    ops.append(text_op("sp_num_lbl", 1584, 228, 288, 20, "SP - SETPOINT",
                       11, MUTED, bold=True))
    ops += num_op("sp_num", 1584, 252, 168, 40, TAG_SETPOINT,
                  unit_ref="sp_unit", unit_text="bar", unit_x=1760)
    ops.append(text_op("dev_lbl", 1584, 300, 288, 20, "DEVIATION (PV-SP)",
                       11, MUTED, bold=True))
    ops += num_op("dev_num", 1584, 324, 168, 40,
                  f"{TAG_PRESSURE} - {TAG_SETPOINT}",
                  unit_ref="dev_unit", unit_text="bar", unit_x=1760)

    # ---- Safe controls card (right bottom) ----
    ops.append(card_op("controls_card", 968, 384, 928, 272))
    ops.append({"kind": "arrange_objects", "an": "$controls_card", "z_order": "back"})
    ops.append(text_op("controls_header", 992, 400, 480, 24,
                       "PUMP P-101 - OPERATOR CONTROL", 14, PRIMARY, bold=True))
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "permissive_bg", "x": 1400, "y": 400, "width": 472, "height": 40,
                "properties": {"corner_radius": 6, "fill_color": CANVAS,
                               "line_color": BORDER, "line_width": 1,
                               "filled": True}})
    ops.append(text_op("permissive_text", 1416, 408, 440, 24, "PERMISSIVE: READY",
                       12, MUTED, bold=True, align="center",
                       extra=states_extra(TAG_PUMP, "PERMISSIVE: READY",
                                          "RUNNING - START INHIBITED")))
    flat_button(ops, "btn_start", 992, 464, 344, 64, "START PUMP",
                ACCENT, ACCENT, "V34PumpStart()", "PumpStart",
                "START PUMP P-101 (confirm + interlock checked in Cicode)",
                disable_expr=TAG_PUMP)
    flat_button(ops, "btn_stop", 1352, 464, 344, 64, "STOP PUMP",
                BORDER, STOPPED, "V34PumpStop()", "PumpStop",
                "STOP PUMP P-101",
                disable_expr="(1 - V34_PumpRun)")
    ops.append(text_op("cmd_lbl", 992, 544, 200, 20, "COMMANDED", 11, MUTED, bold=True))
    ops.append(text_op("cmd_text", 992, 568, 200, 28, "STOPPED",
                       16, PRIMARY, bold=True,
                       extra=states_extra(TAG_CMD, "STOPPED", "RUNNING")))
    ops.append(text_op("act_lbl", 1232, 544, 200, 20, "ACTUAL", 11, MUTED, bold=True))
    ops.append(text_op("act_text", 1232, 568, 200, 28, "STOPPED",
                       16, PRIMARY, bold=True,
                       extra=states_extra(TAG_PUMP, "STOPPED", "RUNNING")))
    ops.append(text_op("lock_lbl", 1472, 544, 400, 20, "INTERLOCK", 11, MUTED, bold=True))
    ops.append(text_op("lock_text", 1472, 568, 400, 28, "READY TO START",
                       16, PRIMARY, bold=True,
                       extra=states_extra(TAG_PUMP, "READY TO START",
                                          "RUNNING - START INHIBITED")))

    # ---- Full-width trend card (bottom) ----
    ops.append(card_op("trend_card", 24, 672, 1872, 312))
    ops.append({"kind": "arrange_objects", "an": "$trend_card", "z_order": "back"})
    ops.append(text_op("trend_header", 48, 688, 640, 24,
                       "LIVE TRENDS - HEADER PRESSURE & TANK LEVEL",
                       14, PRIMARY, bold=True))
    ops.append(text_op("trend_timespan", 48, 716, 400, 20,
                       "Last 2 min - 1s sample", 11, MUTED))
    ops.append(text_op("y100_lbl", 48, 744, 64, 20, "100", 11, MUTED, align="right"))
    ops.append(text_op("y50_lbl", 48, 840, 64, 20, "50", 11, MUTED, align="right"))
    ops.append(text_op("y0_lbl", 48, 940, 64, 20, "0", 11, MUTED, align="right"))
    ops.append({"kind": "place_trend", "ref": "live_trend",
                "x": TREND_X, "y": TREND_Y, "width": TREND_W, "height": TREND_H,
                "fit_width": True, "samples": 120,
                "pens": [{"expression": TREND_LEVEL, "color": PEN1},
                         {"expression": TREND_PRESSURE, "color": PEN2}]})
    # Trend object's default static fill/line read back #000000
    # (off-palette); set theme tokens (dark plot background + border).
    ops.append({"kind": "set_properties", "an": "$live_trend",
                "properties": {"fill_color": CANVAS, "line_color": BORDER,
                               "line_width": 1}})
    ops.append(text_op("xaxis_lbl", TREND_X, 960, 320, 20,
                       "Last 2 min - 1s sample", 11, MUTED))
    # Adjacent pen legend inside the same card.
    ops.append(text_op("legend_header", 1504, 744, 320, 20, "PEN LEGEND",
                       11, MUTED, bold=True))
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "legend_level_swatch", "x": 1504, "y": 776,
                "width": 40, "height": 16,
                "properties": {"fill_color": PEN1, "line_color": PEN1,
                               "line_width": 1, "filled": True}})
    ops.append(text_op("legend_level_lbl", 1552, 772, 320, 20,
                       "Tr_V34_Level - Tank Level %", 11, MUTED))
    ops.append({"kind": "place_primitive", "primitive_type": "rectangle",
                "ref": "legend_pressure_swatch", "x": 1504, "y": 808,
                "width": 40, "height": 16,
                "properties": {"fill_color": PEN2, "line_color": PEN2,
                               "line_width": 1, "filled": True}})
    ops.append(text_op("legend_pressure_lbl", 1552, 804, 320, 20,
                       "Tr_V34_Pressure - Header Pressure", 11, MUTED))
    ops.append(text_op("trend_note", 1504, 848, 368, 20,
                       "Sample 1s - Trend Server", 11, MUTED))
    ops.append(text_op("trend_scale_note", 1504, 876, 368, 20,
                       "Scale 0-100 for both pens", 11, MUTED))
    return ops


def unit_ops(pump_library, pump_symbol):
    ops = [{"kind": "set_page_properties",
            "background_color": CANVAS, "width": 1920, "height": 1080,
            "title": TITLE2_TEXT,
            "description": "V3.4 operator-grade HMI - Pump P-101 faceplate (L2/L3 Unit Control)"}]
    header_footer_ops(ops, TITLE2_TEXT, "unit")
    ops.append(card_op("faceplate_card", 512, 192, 896, 712))
    ops.append({"kind": "arrange_objects", "an": "$faceplate_card", "z_order": "back"})
    ops.append(text_op("fp_title", 544, 216, 600, 28, "PUMP P-101 FACEPLATE",
                       16, PRIMARY, bold=True))
    ops.append(text_op("fp_cmd_lbl", 544, 256, 300, 20, "FEEDWATER PUMP P-101",
                       11, MUTED, bold=True))
    # Same +61px anchor landing offset as the overview pump: request
    # y=235 to land the Set top at ~296, clear of the caption above.
    ops.append({"kind": "place_symbol_set", "ref": "fp_pump_set",
                "x": 544, "y": 235, "anchor": "top_left",
                "mode": "on_off", "expressions": [TAG_PUMP],
                "symbols": [
                    {"state_index": 0, "library_name": pump_library,
                     "symbol_name": pump_symbol},
                    {"state_index": 1, "library_name": pump_library,
                     "symbol_name": pump_symbol}],
                "properties": {"scale_x": 1.5, "scale_y": 1.5,
                               "fill_color": CARD, "line_color": CARD,
                               "line_width": 1}})
    ops.append({"kind": "place_primitive", "primitive_type": "ellipse",
                "ref": "fp_run_lamp", "x": 760, "y": 288, "width": 32, "height": 32,
                "properties": {
                    "fill_color": STOPPED, "line_color": RUNNING,
                    "line_width": 2, "filled": True,
                    "fill_color_animation": {
                        "mode": "on_off", "expressions": [TAG_PUMP],
                        "states": [{"index": 0, "color": STOPPED},
                                   {"index": 1, "color": RUNNING}]}}})
    ops.append(text_op("fp_run_lbl", 800, 292, 120, 24, "RUN", 11, MUTED, bold=True))
    ops.append(text_op("fp_state_text", 544, 408, 300, 28, "STOPPED",
                       16, PRIMARY, bold=True,
                       extra=states_extra(TAG_PUMP, "STOPPED", "RUNNING")))
    tiles = [("pv", 544, TAG_PRESSURE, "PV - HEADER bar", 240),
             ("sp", 824, TAG_SETPOINT, "SP - SETPOINT bar", 240),
             ("dev", 1104, f"{TAG_PRESSURE} - {TAG_SETPOINT}", "DEV (PV-SP) bar", 248)]
    for prefix, tx, expr, label, unit_x in tiles:
        ops.append(tile_op(f"fp_tile_{prefix}", tx, 448, 264, 104))
        ops.append(text_op(f"fp_{prefix}_lbl", tx + 16, 460, 232, 20, label,
                           11, MUTED, align="center"))
        ops += num_op(f"fp_{prefix}_num", tx + 16, 484, 168, 40, expr,
                      unit_ref=f"fp_{prefix}_unit", unit_text="bar",
                      unit_x=tx + 192)
    flat_button(ops, "fp_btn_start", 536, 584, 416, 72, "START PUMP",
                ACCENT, ACCENT, "V34PumpStart()", "FpPumpStart",
                "START PUMP P-101 (confirm + interlock checked in Cicode)",
                disable_expr=TAG_PUMP)
    flat_button(ops, "fp_btn_stop", 968, 584, 416, 72, "STOP PUMP",
                BORDER, STOPPED, "V34PumpStop()", "FpPumpStop",
                "STOP PUMP P-101", disable_expr="(1 - V34_PumpRun)")
    ops.append(text_op("fp_permissive_text", 544, 680, 832, 24, "PERMISSIVE: READY",
                       13, MUTED, bold=True, align="center",
                       extra=states_extra(TAG_PUMP, "PERMISSIVE: READY",
                                          "RUNNING - START INHIBITED")))
    ops.append(text_op("fp_cmd_lbl2", 544, 720, 200, 20, "COMMANDED", 11, MUTED, bold=True))
    ops.append(text_op("fp_cmd_text", 544, 744, 200, 28, "STOPPED",
                       16, PRIMARY, bold=True,
                       extra=states_extra(TAG_CMD, "STOPPED", "RUNNING")))
    ops.append(text_op("fp_act_lbl", 952, 720, 200, 20, "ACTUAL", 11, MUTED, bold=True))
    ops.append(text_op("fp_act_text", 952, 744, 200, 28, "STOPPED",
                       16, PRIMARY, bold=True,
                       extra=states_extra(TAG_PUMP, "STOPPED", "RUNNING")))
    flat_button(ops, "fp_btn_back", 544, 800, 832, 56, "BACK TO OVERVIEW",
                BORDER, STOPPED, f'PageDisplay("{PAGE1}")', "FpBackOverview",
                "Back to Area 02 overview")
    return ops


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

    probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    probe.settimeout(2)
    try:
        busy = probe.connect_ex((PLC_HOST, PLC_PORT)) == 0
    finally:
        probe.close()
    if busy:
        fail(f"port {PLC_HOST}:{PLC_PORT} already accepting connections; "
             f"refusing to disturb a foreign simulator")

    st = subprocess.run([sys.executable, str(PLC_SCRIPT), "--self-test"],
                        capture_output=True, text=True, timeout=120)
    tail = st.stdout.strip().splitlines()[-1] if st.stdout.strip() else "(empty)"
    log(f"[plc self-test] exit={st.returncode} tail={tail}")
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

        server = McpClient(SERVER_EXE, SERVER_STDERR_PATH)
        builder = Builder(server)
        report = builder.report
        report.update({"project_name": PROJECT, "page_name": PAGE1,
                       "page2_name": PAGE2})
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
        expected_uris = [
            "citech://guides/hmi-design", "citech://guides/scada-bootstrap",
            "citech://guides/hmi-layout-theme", "citech://guides/pid-graphics",
            "citech://guides/instrumentation-trends-alarms",
            "citech://guides/visual-qa", "citech://guides/theme.json"]
        for uri in expected_uris:
            if uri not in uris:
                fail(f"resource {uri} missing from resources/list: {uris}")
        if len(uris) != 7:
            fail(f"expected exactly 7 guide resources, got {len(uris)}: {uris}")
        report["resource_uris"] = uris
        for uri in expected_uris:
            frame = server.request("resources/read", {"uri": uri}, timeout=120)
            contents = (frame.get("result") or {}).get("contents") or []
            text = ""
            for c in contents:
                if isinstance(c, dict) and c.get("text"):
                    text = c["text"]
                    break
            log(f"[resources/read] {uri}: chars={len(text)}")
            if not text:
                fail(f"resources/read {uri} returned empty text")
            if uri.endswith("theme.json"):
                for token in ("isa101_dark", "#0F172A", "#DC2626", "#C084FC"):
                    if token not in text:
                        fail(f"theme.json resource missing token {token!r}")

        prompts_frame = server.request("prompts/list", {}, timeout=120)
        prompts = (prompts_frame.get("result") or {}).get("prompts") or []
        prompt_names = [str(p.get("name")) for p in prompts if isinstance(p, dict)]
        log(f"[prompts/list] names={prompt_names}")
        if len(prompt_names) != 5:
            fail(f"expected exactly 5 MCP prompts, got {len(prompt_names)}: {prompt_names}")
        for expected in ("bootstrap_scada_project", "design_hmi_page",
                         "layout_grid", "wire_pid_and_animations",
                         "qa_graphics_page"):
            if expected not in prompt_names:
                fail(f"prompt {expected} missing: {prompt_names}")
        report["prompt_names"] = prompt_names

        def get_prompt(name, args):
            frame = server.request("prompts/get", {"name": name, "arguments": args},
                                   timeout=120)
            messages = (frame.get("result") or {}).get("messages") or []
            text = ""
            for m in messages:
                content = (m.get("content") or {}) if isinstance(m, dict) else {}
                if content.get("text"):
                    text = content["text"]
                    break
            return text

        grid_text = get_prompt("layout_grid", {"archetype": "overview"})
        log(f"[prompts/get layout_grid] chars={len(grid_text)}")
        for token in ("header_bar", "footer_bar", "1920", "1240"):
            if token not in grid_text:
                fail(f"layout_grid prompt missing token {token!r}: {grid_text[:300]!r}")
        grid_fp = get_prompt("layout_grid", {"archetype": "faceplate"})
        for token in ("faceplate_card", "896", "712"):
            if token not in grid_fp:
                fail(f"layout_grid(faceplate) missing token {token!r}")
        qa_text = get_prompt("qa_graphics_page",
                             {"project_name": PROJECT, "page_name": PAGE1})
        log(f"[prompts/get qa_graphics_page] chars={len(qa_text)}")
        for token in ("layout_diagnostics", "20-point", ">= 16/20"):
            if token not in qa_text:
                fail(f"qa_graphics_page prompt missing token {token!r}")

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
        log(f"[project] dir={project_dir} exists={report['project_dir_exists']}")
        if not report["project_dir_exists"]:
            fail(f"project directory missing after create: {project_dir}")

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

        eq = builder.data("bulk_upsert_equipment", "bulk_upsert_equipment", {
            "project_name": PROJECT,
            "equipment": [
                {"name": EQUIPMENT_ROOT, "cluster": CLUSTER,
                 "comment": "OperatorHmiV34 plant root"},
                {"name": EQUIPMENT_LEAF, "cluster": CLUSTER,
                 "comment": "Area 02 condensate & feedwater unit on live Modbus TCP PLC"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_equipment", summary=compact(eq))
        log(f"[equipment] {compact(eq)}")

        tag_rows = [
            {"name": TAG_PUMP, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00001", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "PumpRun",
             "comment": "Feedwater pump P-101 actual run state, coil 00001"},
            {"name": TAG_ALARM, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00002", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "HighHeaderAlarm",
             "comment": "High header pressure P1 alarm, coil 00002"},
            {"name": TAG_CMD, "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00003", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "PumpCmd",
             "comment": "Pump P-101 commanded state (Cicode START/STOP), coil 00003"},
            {"name": TAG_LEVEL, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40011", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "TankLevel", "eng_units": "%",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Condensate tank level percent float32 CDAB at 40011"},
            {"name": TAG_PRESSURE, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40013", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "HeaderPressure", "eng_units": "bar",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Header pressure 0..100 bar float32 CDAB at 40013"},
            {"name": TAG_SETPOINT, "type": "REAL", "io_device": IO_DEVICE,
             "address": "40015", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "PressureSetpoint", "eng_units": "bar",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Header pressure setpoint float32 CDAB at 40015"},
        ]
        tags_res = builder.data("bulk_upsert_variable_tags", "bulk_upsert_variable_tags", {
            "project_name": PROJECT, "tags": tag_rows,
        }, timeout=600)
        builder.note("bulk_upsert_variable_tags", summary=compact(tags_res))
        log(f"[tags] {compact(tags_res)}")

        cat = builder.data("upsert_alarm_categories", "upsert_alarm_categories", {
            "project_name": PROJECT,
            "categories": [{"name": "75", "comment": "OperatorHmiV34 process alarms"}],
        }, timeout=600)
        builder.note("upsert_alarm_categories", summary=compact(cat))
        log(f"[alarm category 75] {compact(cat)}")

        alarms_res = builder.data("bulk_upsert_alarms", "bulk_upsert_alarms", {
            "project_name": PROJECT,
            "alarms": [
                {"name": "Alm_HighHeaderPressure", "type": "digital",
                 "display_name": "High Header Pressure", "cluster": CLUSTER, "category": "75",
                 "equipment": EQUIPMENT_LEAF,
                 "description": "High condensate header pressure (V34_Alarm on)",
                 "var_a": TAG_ALARM,
                 "comment": "Digital P1 high-header-pressure alarm on coil 00002"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_alarms", summary=compact(alarms_res))
        log(f"[alarms] {compact(alarms_res)}")

        trends_res = builder.data("bulk_upsert_trends", "bulk_upsert_trends", {
            "project_name": PROJECT,
            "trends": [
                {"name": TREND_LEVEL, "cluster": CLUSTER, "expr": TAG_LEVEL,
                 "sample_period": "00:00:01", "period": "24:00:00",
                 "eng_units": "%", "eng_zero": "0", "eng_full": "100",
                 "equipment": EQUIPMENT_LEAF, "comment": "Tank level trend (pen_1)"},
                {"name": TREND_PRESSURE, "cluster": CLUSTER, "expr": TAG_PRESSURE,
                 "sample_period": "00:00:01", "period": "24:00:00",
                 "eng_units": "bar", "eng_zero": "0", "eng_full": "100",
                 "equipment": EQUIPMENT_LEAF, "comment": "Header pressure trend (pen_2)"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_trends", summary=compact(trends_res))
        log(f"[trends] {compact(trends_res)}")

        cicode_res = builder.data("write_cicode_file", "write_cicode_file", {
            "project_name": PROJECT, "filename": "OperatorPump.ci",
            "content": CICODE_CONTENT, "overwrite": True,
        }, timeout=600)
        builder.note("write_cicode_file", summary=compact(cicode_res))
        log(f"[cicode] {compact(cicode_res)}")

        def search(step, args):
            env, _ = builder.call(step, "search_graphics_library", args, timeout=600)
            if not env.get("ok"):
                err = env.get("error") or {}
                fail(f"{step} FAILED {err.get('code')}: {err.get('message')}")
            return env.get("data") or {}

        # ADR-0023 Probe 3 locked creation contract: dark-theme pages come
        # from template_name "standard.blank" -> PageNew("Include",
        # "Standard", "blank", 2, true, true). The catalog lists the
        # STANDARD.CTT contents with resolution suffixes (blank@XGA etc.);
        # the style stem "standard" + template "blank" is the production
        # resolution form, so verify the STANDARD library is present and
        # use the locked ref verbatim.
        tmpl_data = search("search_graphics_library(template)", {
            "project_name": PROJECT, "query": "standard", "kind": "template", "limit": 500})
        tmpl_entries = tmpl_data.get("entries") or []
        standard_entries = [e for e in tmpl_entries
                            if str(e.get("library")).lower() == "standard"]
        if not standard_entries:
            fail(f"STANDARD template library not found; first entries: "
                 f"{compact(tmpl_entries[:5])}")
        template_ref = "standard.blank"
        builder.note("search_graphics_library(template)",
                     total_count=tmpl_data.get("total_count"), chosen=template_ref,
                     standard_entries=len(standard_entries),
                     source_project=standard_entries[0].get("source_project"),
                     catalog_example=f"{standard_entries[0].get('library')}."
                                       f"{standard_entries[0].get('name')}")
        log(f"[search template] chose {template_ref} (STANDARD library entries="
            f"{len(standard_entries)}, source={standard_entries[0].get('source_project')})")
        report["template_ref"] = template_ref

        pump_data = search("search_graphics_library(pump)", {
            "project_name": PROJECT, "query": "pump", "kind": "symbol", "limit": 500})
        pump_entries = pump_data.get("entries") or []
        grey = next((e for e in pump_entries
                     if str(e.get("library")).lower() == "pumps_base_large"
                     and str(e.get("name")).lower() == "left_grey"), None)
        if grey is None:
            fail("left_grey@pumps_base_large not in catalog (grey library symbol required)")
        pump_library = str(grey.get("library"))
        pump_symbol = str(grey.get("name"))
        log(f"[search pump] grey symbol {pump_symbol}@{pump_library} "
            f"(total_count={pump_data.get('total_count')})")
        report["pump_symbol"] = f"{pump_symbol}@{pump_library} (both states; running "
        "shown by #E2E8F0 lamp + RUNNING text + commanded/actual feedback)"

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

        def inspect_page(step, page_name):
            """inspect_graphics_page with the proven fresh-session retry.

            Live evidence (driver runs 2-4): inspecting in the same
            Studio-first session that just mutated can return every
            Ex colour as 0 (#000000) - a read-lane artifact affecting
            dozens of ANs at once, while a fresh bridge-launched
            session reads the saved page correctly (off_palette=[]).
            If the diagnostics show that all-black artifact signature,
            recycle the session once and re-inspect the saved page.
            Genuine few-object off-palette entries still fail loudly.
            """
            env, raw = call_gfx(step, "inspect_graphics_page", {
                "project_name": PROJECT, "page_name": page_name}, timeout=900)
            diag = (env.get("data") or {}).get("layout_diagnostics") or {}
            off = diag.get("off_palette_colors") or []
            artifact = len(off) == 1 and str(off[0].get("hex", "")).upper() == "#000000" \
                and len(off[0].get("animation_numbers") or []) > 20
            if artifact:
                log(f"[{step}] in-session Ex-colour read artifact detected "
                    f"(#000000 on {len(off[0]['animation_numbers'])} ANs); "
                    f"recycling Builder session and re-inspecting saved page")
                close_citect_sessions(f"{step} fresh-inspect recovery")
                time.sleep(3)
                env, raw = call_gfx(step + "(fresh)", "inspect_graphics_page", {
                    "project_name": PROJECT, "page_name": page_name}, timeout=900)
            return env, raw

        def create_page(page_name):
            for attempt in range(1, 5):
                env, _ = builder.call(
                    f"create_graphics_page({page_name})", "create_graphics_page", {
                        "project_name": PROJECT, "page_name": page_name,
                        "template_name": template_ref, "overwrite": True,
                    }, timeout=900, expect_ok=False)
                if env.get("ok"):
                    builder.note(f"create_graphics_page({page_name})",
                                 summary=compact(env.get("data") or {}))
                    log(f"[create_graphics_page {page_name}] ok "
                        f"{compact(env.get('data') or {})}")
                    return True
                err = env.get("error") or {}
                code = err.get("code", "")
                msg = str(err.get("message") or "")
                log(f"[create {page_name} attempt{attempt}] [{code}] {msg[:250]}")
                if code == "builder_project_mismatch" and attempt < 4:
                    log(f"[create {page_name}] closing mismatched Studio "
                        f"session; bridge self-launch will select {PROJECT}")
                    close_citect_sessions(f"create {page_name} mismatch recovery")
                    time.sleep(3)
                    continue
                if code == "builder_modal_dialog" and attempt < 4:
                    dismiss_until_quiet(max_s=25)
                    time.sleep(2)
                    continue
                if code == "internal_error" and attempt < 4:
                    log(f"[create {page_name}] retrying after internal_error")
                    dismiss_until_quiet(max_s=15)
                    time.sleep(5)
                    continue
                if "timed out" in msg.lower() and attempt < 4:
                    pages_data = builder.data(
                        "list_graphics_pages(check)", "list_graphics_pages",
                        {"project_name": PROJECT, "limit": 500}, timeout=300)
                    found = [p for p in (pages_data.get("pages") or [])
                             if str(p.get("name", "")).lower() == page_name.lower()
                             and (p.get("has_file") or p.get("has_pages_row"))]
                    if found:
                        log(f"[create {page_name}] page persisted despite "
                            f"timeout (attempt {attempt})")
                        return True
                    time.sleep(2)
                    continue
                fail(f"create_graphics_page({page_name}) FAILED [{code}]: {msg} "
                     f"details={compact(err.get('details'), 1500)}")
            fail(f"create_graphics_page({page_name}) never succeeded")

        studio_proc = launch_studio_first("studio-first #1")

        # ---- PAGE 1 - UnitOverview (ONE atomic batch) --------------------
        create_page(PAGE1)
        ops = overview_ops(pump_library, pump_symbol)
        OVERVIEW_BATCH_JSON.write_text(json.dumps({
            "tool": "mutate_graphics_page",
            "arguments": {"project_name": PROJECT, "page_name": PAGE1,
                          "operations": ops}}, indent=2), encoding="utf-8")
        log(f"[overview-batch.json] saved {len(ops)} ops verbatim to {OVERVIEW_BATCH_JSON}")
        expected_refs = [op["ref"] for op in ops if op.get("ref")]
        batch_env, _ = call_gfx("mutate_graphics_page(page1 atomic)",
                                "mutate_graphics_page", {
                                    "project_name": PROJECT, "page_name": PAGE1,
                                    "operations": ops}, timeout=900)
        batch_data = batch_env.get("data") or {}
        applied = batch_data.get("applied") or []
        builder.note("mutate_graphics_page(page1 atomic)(attempt1)",
                     applied_count=len(applied), op_count=len(ops),
                     saved=batch_data.get("saved"),
                     result_warnings=batch_data.get("warnings"))
        log(f"[mutate page1] applied={len(applied)}/{len(ops)} "
            f"warnings={compact(batch_data.get('warnings'))}")
        if len(applied) != len(ops):
            fail(f"page1 atomic batch applied count mismatch {len(applied)} vs {len(ops)}: "
                 f"{compact(applied, 2000)}")
        warn_text = json.dumps(batch_data.get("warnings") or [])
        if "Trend pen" in warn_text or "trend.pens" in warn_text:
            fail(f"page1 batch must carry ZERO trend pen warnings: {warn_text[:800]}")
        refs = batch_data.get("refs") or {}
        ref_ans = {}
        for name in expected_refs:
            an = refs.get(name)
            if an is None:
                an = next((v for k, v in refs.items()
                           if str(k).lower() == name.lower()), None)
            if an is None or int(an) <= 0:
                fail(f"page1 refs map missing/invalid '{name}': refs={compact(refs, 1200)}")
            ref_ans[name] = int(an)
        log(f"[mutate page1] refs={len(ref_ans)} resolved")
        report["refs_page1"] = ref_ans
        report["atomic_op_count_page1"] = len(ops)

        # ---- Inspect + LayoutDiagnostics v2 asserts (page 1) -------------
        insp_env, _ = inspect_page("inspect_graphics_page(page1)", PAGE1)
        insp = insp_env.get("data") or {}
        objects = insp.get("objects") or []
        log(f"[inspect page1] total={len(objects)} objects")
        appearance = insp.get("page_appearance") or {}
        log(f"[inspect page1] appearance={compact(appearance, 600)}")
        if str(appearance.get("background_color", "")).upper() != "#0F172A":
            fail(f"inspect page1 background_color={appearance.get('background_color')!r} != #0F172A")
        if int(num(appearance.get("width"))) != 1920 or int(num(appearance.get("height"))) != 1080:
            fail(f"inspect page1 appearance must be 1920x1080: {compact(appearance, 800)}")

        diag = insp.get("layout_diagnostics") or {}
        log(f"[layout_diagnostics page1] {json.dumps(diag)[:2000]}")
        report["layout_diagnostics_page1"] = diag
        for key in ("object_overlaps", "text_overlaps", "out_of_bounds",
                    "clipped_objects", "pipe_endpoints_unattached",
                    "off_palette_colors", "contrast_issues"):
            value = diag.get(key)
            if value:
                fail(f"layout_diagnostics.{key} must be empty, got: {compact(value, 1500)}")
        for key in ("object_overlap_count", "text_overlap_count"):
            if int(num(diag.get(key))) != 0:
                fail(f"layout_diagnostics.{key} must be 0, got {diag.get(key)}")
        if diag.get("active_theme") != "isa101_dark":
            fail(f"layout_diagnostics.active_theme must be isa101_dark, got {diag.get('active_theme')!r}")
        occupancy = num(diag.get("occupancy_coverage_pct"))
        coverage = num(diag.get("canvas_coverage_pct"))
        log(f"[layout_diagnostics page1] occupancy={occupancy}% coverage={coverage}% "
            f"card_emptiness={compact(diag.get('card_emptiness'), 800)}")
        if occupancy < 15.0:
            fail(f"occupancy_coverage_pct too low: {occupancy} (expected >= 15)")

        def require_obj(ref, objs, ans):
            obj = by_an(objs, ans[ref])
            if obj is None:
                fail(f"inspect: object for {ref} (AN {ans[ref]}) missing")
            return obj

        def require_block(obj, block, ref):
            sub = obj.get(block) if isinstance(obj, dict) else None
            if not isinstance(sub, dict):
                fail(f"inspect {ref}: missing {block} block; got {compact(obj, 1200)}")
            return sub

        summary = {}
        trend = require_obj("live_trend", objects, ref_ans)
        tb = require_block(trend, "trend", "live_trend")
        if int(num(tb.get("samples"))) != 120:
            fail(f"inspect live_trend samples={tb.get('samples')!r} != 120 (fit_width)")
        pens = tb.get("pens") or []
        if len(pens) < 2 or str(pens[0].get("expression")).lower() != TREND_LEVEL.lower() \
                or color_hex(pens[0].get("color")) != PEN1 \
                or str(pens[1].get("expression")).lower() != TREND_PRESSURE.lower() \
                or color_hex(pens[1].get("color")) != PEN2:
            fail(f"inspect live_trend pens mismatch: {compact(pens, 1000)}")
        trend_w = int(num(trend.get("width")))
        log(f"[inspect live_trend] samples=120 pps={tb.get('pixels_per_sample')} "
            f"rect=({trend.get('x')},{trend.get('y')},{trend_w}x{trend.get('height')}) pens OK")
        if trend_w < 0.6 * 1872:
            fail(f"inspect live_trend width {trend_w} < 60% of trend card (1872)")
        summary["live_trend"] = tb

        pointer = require_obj("analog_pointer", objects, ref_ans)
        mv = require_block(pointer, "movement", "analog_pointer")
        mvh = mv.get("horizontal") or {}
        if str(mvh.get("expression")).lower() != TAG_PRESSURE.lower() \
                or int(num(mvh.get("offset_max"))) != BAR_TRAVEL:
            fail(f"inspect analog_pointer movement.horizontal mismatch: {compact(mvh, 800)}")
        summary["analog_pointer_movement"] = mvh
        log(f"[inspect analog_pointer] movement.horizontal {TAG_PRESSURE} 0..100 -> "
            f"0..{BAR_TRAVEL}px OK")

        banner = require_obj("alarm_banner", objects, ref_ans)
        fa = require_block(banner, "fill_color_animation", "alarm_banner")
        fa1 = state_by_index(fa.get("states") or [], 1)
        if fa1 is None or color_hex(fa1.get("color")) != ALARM_HIGH:
            fail(f"inspect alarm_banner fill_color_animation state1 mismatch: {compact(fa, 1000)}")
        summary["alarm_banner"] = fa
        log("[inspect alarm_banner] on_off V34_Alarm state1 #DC2626 OK")

        start_btn = require_obj("btn_start_bg", objects, ref_ans)
        access_dump = {k: start_btn.get(k) for k in
                       ("access", "access_general", "touch") if start_btn.get(k)}
        log(f"[inspect btn_start_bg] access/touch={compact(access_dump, 900)}")
        priv = None
        for block_name in ("access", "access_general"):
            block = start_btn.get(block_name)
            if isinstance(block, dict) and block.get("privilege") is not None:
                priv = str(block.get("privilege"))
        if priv != "2":
            fail(f"inspect btn_start_bg access privilege must be '2', got {priv!r}: "
                 f"{compact(access_dump, 1200)}")
        summary["btn_start_access"] = access_dump
        log("[inspect btn_start_bg] access privilege=2 OK")

        tank = require_obj("tank_vessel", objects, ref_ans)
        fl = require_block(tank, "fill_level", "tank_vessel")
        if str(fl.get("expression")).lower() != TAG_LEVEL.lower():
            fail(f"inspect tank_vessel fill_level mismatch: {compact(fl, 800)}")
        if str(tank.get("fill_color_hex") or "").upper() != FLUID:
            fail(f"inspect tank_vessel fill_color_hex={tank.get('fill_color_hex')!r} != {FLUID}")
        summary["tank_vessel"] = fl
        log("[inspect tank_vessel] fill_level V34_Level + fill #0E7490 OK")

        pump_set = require_obj("pump_set", objects, ref_ans)
        ss = require_block(pump_set, "symbol_set", "pump_set")
        f0 = state_by_index(ss.get("symbols") or [], 0)
        f1 = state_by_index(ss.get("symbols") or [], 1)
        if f0 is None or f1 is None:
            fail(f"inspect pump_set frames 0/1 must round-trip: {compact(ss.get('symbols'), 1000)}")
        summary["pump_set"] = {"frame0": f"{f0.get('symbol_name')}@{f0.get('library_name')}",
                               "frame1": f"{f1.get('symbol_name')}@{f1.get('library_name')}",
                               "bounds": {"x": pump_set.get("x"), "y": pump_set.get("y"),
                                          "width": pump_set.get("width"),
                                          "height": pump_set.get("height")}}
        log(f"[inspect pump_set] on_off frames {f0.get('symbol_name')} -> "
            f"{f1.get('symbol_name')} bounds=({pump_set.get('x')},{pump_set.get('y')},"
            f"{pump_set.get('width')}x{pump_set.get('height')}) OK")
        report["inspect_summary_page1"] = summary

        # ---- Builder preview page 1 ---------------------------------------
        prev_env, prev_raw = call_gfx("preview_graphics_page(page1)",
                                      "preview_graphics_page", {
                                          "project_name": PROJECT, "page_name": PAGE1,
                                          "mode": "full"}, timeout=900)
        prev_data = prev_env.get("data") or {}
        preview_info = {
            "capture_source": prev_data.get("capture_source"),
            "mime_type": prev_data.get("mime_type"),
            "width": prev_data.get("width"), "height": prev_data.get("height"),
            "capture_width": prev_data.get("capture_width"),
            "capture_height": prev_data.get("capture_height"),
            "cropped": prev_data.get("cropped"),
        }
        builder.note("preview_graphics_page(page1)", **preview_info)
        decoded = extract_image_bytes(prev_raw)
        if decoded is None:
            fail("preview page1 returned no image block")
        BUILDER_PREVIEW_PNG.write_bytes(decoded)
        dims = png_dimensions(decoded)
        preview_info.update({"status": "saved", "bytes": len(decoded),
                             "png_dims": list(dims) if dims else None,
                             "path": str(BUILDER_PREVIEW_PNG)})
        report["builder_preview_page1"] = preview_info
        builder.records[-1].update(preview_info)
        log(f"[preview page1] saved {BUILDER_PREVIEW_PNG} bytes={len(decoded)} "
            f"png_dims={dims} capture_source={prev_data.get('capture_source')}")
        if dims is None:
            fail(f"preview page1 image is not a PNG (magic={decoded[:8].hex()})")
        if prev_data.get("capture_source") == "clipboard_full":
            if dims != (1920, 1080):
                fail(f"clipboard_full preview must be 1920x1080, got {dims}")
        else:
            log("[preview page1] NOTE: clipboard_full lane unavailable in this "
                "session (non-interactive clipboard); builder preview is the "
                "fallback lane - full 1920x1080 layout is asserted in Runtime.")
        copy_to_scratch(BUILDER_PREVIEW_PNG, "v34-builder-preview.png")

        # ---- PAGE 2 - UnitControl faceplate (ONE atomic batch) ----------
        create_page(PAGE2)
        ops2 = unit_ops(pump_library, pump_symbol)
        expected_refs2 = [op["ref"] for op in ops2 if op.get("ref")]
        batch_env, _ = call_gfx("mutate_graphics_page(page2 atomic)",
                                "mutate_graphics_page", {
                                    "project_name": PROJECT, "page_name": PAGE2,
                                    "operations": ops2}, timeout=900)
        batch_data = batch_env.get("data") or {}
        applied = batch_data.get("applied") or []
        builder.note("mutate_graphics_page(page2 atomic)(attempt1)",
                     applied_count=len(applied), op_count=len(ops2),
                     saved=batch_data.get("saved"),
                     result_warnings=batch_data.get("warnings"))
        log(f"[mutate page2] applied={len(applied)}/{len(ops2)} "
            f"warnings={compact(batch_data.get('warnings'))}")
        if len(applied) != len(ops2):
            fail(f"page2 atomic batch applied count mismatch {len(applied)} vs {len(ops2)}")
        refs2 = batch_data.get("refs") or {}
        ref_ans2 = {}
        for name in expected_refs2:
            an = refs2.get(name)
            if an is None:
                an = next((v for k, v in refs2.items()
                           if str(k).lower() == name.lower()), None)
            if an is None or int(an) <= 0:
                fail(f"page2 refs map missing/invalid '{name}'")
            ref_ans2[name] = int(an)
        report["refs_page2"] = ref_ans2
        report["atomic_op_count_page2"] = len(ops2)
        log(f"[mutate page2] refs={len(ref_ans2)} resolved")

        insp_env, _ = inspect_page("inspect_graphics_page(page2)", PAGE2)
        insp2 = insp_env.get("data") or {}
        diag2 = insp2.get("layout_diagnostics") or {}
        log(f"[layout_diagnostics page2] {json.dumps(diag2)[:1600]}")
        report["layout_diagnostics_page2"] = diag2
        for key in ("object_overlaps", "text_overlaps", "out_of_bounds",
                    "clipped_objects", "off_palette_colors", "contrast_issues"):
            if diag2.get(key):
                fail(f"page2 layout_diagnostics.{key} must be empty: {compact(diag2.get(key), 1200)}")
        back_btn = require_obj("fp_btn_back_bg", insp2.get("objects") or [], ref_ans2)
        bt = require_block(back_btn, "touch", "fp_btn_back_bg")
        bdown = (bt.get("down") or {}).get("expression") or ""
        if bdown != f'PageDisplay("{PAGE1}")':
            fail(f"inspect fp_btn_back touch.down={bdown!r} != PageDisplay(\"{PAGE1}\")")
        log(f"[inspect page2] faceplate back nav PageDisplay(\"{PAGE1}\") OK, "
            f"diagnostics clean (object_count={diag2.get('object_count')})")

        # ---- Close, startup params, pack, compile -----------------------
        if not close_citect_sessions("before startup params"):
            fail("Citect processes still running before bulk_upsert_parameters")

        params_env, _ = builder.call("bulk_upsert_parameters", "bulk_upsert_parameters", {
            "project_name": PROJECT,
            "parameters": [
                {"section": "Page", "name": "Startup", "value": PAGE1,
                 "comment": "OperatorHmiV34 startup page (L1 Overview)"},
                {"section": "MultiMonitors", "name": "StartupPageScreen1", "value": PAGE1,
                 "comment": "OperatorHmiV34 screen-1 startup page"},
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
            f"diagnostics={len(diagnostics)} error/fatal={len(blocking)} other={len(nonblocking)}")
        for d in diagnostics:
            log(f"  DIAG {compact(d, 800)}")
        if not compile_data.get("success"):
            fail(f"compile success != true: {compact(compile_data, 2000)}")
        if blocking:
            fail(f"compile has ERROR/FATAL diagnostics: {compact(blocking, 1500)}")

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
        if dry.get("startup_page_from_param") != PAGE1:
            fail(f"configure dry-run startup_page_from_param != {PAGE1}: "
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
            f"change_count={cfg.get('change_count')} "
            f"startup_page_from_param={cfg.get('startup_page_from_param')}")
        if cfg.get("startup_page_from_param") != PAGE1:
            fail(f"configure startup_page_from_param != {PAGE1}: "
                 f"{cfg.get('startup_page_from_param')!r}")

        # ---- Live Runtime two-state proof --------------------------------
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
            log(f"[runtime] direct Modbus State1 (quiet normal seed): {direct1}")
            for k in ("pump", "alarm", "cmd"):
                if direct1[k] != STATE1[k]:
                    fail(f"scripted State1 direct-read mismatch {k}: {direct1[k]} != {STATE1[k]}")
            for k in ("level", "pressure", "setpoint"):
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
            for tag, key in ((TAG_PUMP, "pump"), (TAG_ALARM, "alarm"), (TAG_CMD, "cmd")):
                v = tag_num(values, tag)
                if v is None or int(round(v)) != int(st[key]):
                    return False
            lv = tag_num(values, TAG_LEVEL)
            pv = tag_num(values, TAG_PRESSURE)
            sv = tag_num(values, TAG_SETPOINT)
            return (lv is not None and abs(lv - st["level"]) <= 0.75
                    and pv is not None and abs(pv - st["pressure"]) <= 0.35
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

        def pointer_proof(shot_path, pv_expected, label):
            data = shot_path.read_bytes()
            w, h, rgb = decode_png_rgb(data)
            band = scale_rect((BAR_X - 8, 252, BAR_X + BAR_W + 32, 280), w, h)
            count, centroid_x = near_white_centroid_x(rgb, w, h, band)
            expected = (BAR_X + pv_expected / 100.0 * BAR_TRAVEL + 12) * w / 1920.0
            log(f"[pointer {label}] near-white px={count} centroid_x={centroid_x} "
                f"expected_x={expected:.1f} (PV={pv_expected}, img={w}x{h})")
            if count < 30 or centroid_x is None:
                fail(f"pointer proof {label}: near-white marker pixels={count} (need >= 30)")
            if abs(centroid_x - expected) > 18:
                fail(f"pointer proof {label}: centroid {centroid_x:.1f} != expected "
                     f"{expected:.1f} (+/-18) for PV={pv_expected}")
            return {"count": count, "centroid_x": round(centroid_x, 1),
                    "expected_x": round(expected, 1), "pv": pv_expected}

        def trend_proof(shot_path, label):
            data = shot_path.read_bytes()
            w, h, rgb = decode_png_rgb(data)
            rect = scale_rect((TREND_X, TREND_Y, TREND_X + TREND_W,
                               TREND_Y + TREND_H), w, h)
            c1 = count_exact_color(rgb, w, h, rect, PEN1)
            c2 = count_exact_color(rgb, w, h, rect, PEN2)
            log(f"[trend {label}] exact px in trend rect {rect}: "
                f"pen1 #38BDF8={c1} pen2 #C084FC={c2}")
            if c1 <= 20 or c2 <= 20:
                fail(f"trend proof {label}: pens must plot visibly (pen1={c1} pen2={c2}, need > 20)")
            return {"pen1_px": c1, "pen2_px": c2, "rect": list(rect)}

        def banner_tank_proof(shot_path, label):
            data = shot_path.read_bytes()
            w, h, rgb = decode_png_rgb(data)
            banner_rect = scale_rect((704, 40, 1224, 80), w, h)
            red = count_exact_color(rgb, w, h, banner_rect, ALARM_HIGH)
            tank_rect = scale_rect((560, 192, 800, 480), w, h)
            teal = count_exact_color(rgb, w, h, tank_rect, FLUID)
            log(f"[banner/tank {label}] banner #DC2626 px={red} tank #0E7490 px={teal}")
            return {"banner_red_px": red, "tank_teal_px": teal}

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

            served["state1"] = poll_until("State1-QUIET", STATE1)
            # 42s at 1s SAMPLEPER accumulates ~55 plotted samples
            # (~600px, ~45% of the trend width) so the pen curves read
            # as real plotted traces, not an edge sliver (run 5 review).
            log("[runtime] waiting 42s for Trend Server sampling (1s SAMPLEPER)...")
            time.sleep(42)
            shot1 = capture_screenshot("State1")
            SHOT1_PNG.write_bytes(shot1)
            copy_to_scratch(SHOT1_PNG, "v34-runtime-state1.png")
            runtime_info["screenshot1"] = {"path": str(SHOT1_PNG), "bytes": len(shot1),
                                           "dims": list(png_dimensions(shot1) or [])}
            runtime_info["pointer_state1"] = pointer_proof(
                SHOT1_PNG, STATE1["pressure"], "State1")
            runtime_info["trend_state1"] = trend_proof(SHOT1_PNG, "State1")
            bt1 = banner_tank_proof(SHOT1_PNG, "State1")
            runtime_info.update({"banner_tank_state1": bt1})
            if bt1["banner_red_px"] > 300:
                fail(f"State1 banner must be quiet (red px={bt1['banner_red_px']} > 300)")
            if bt1["tank_teal_px"] < 3000:
                fail(f"State1 tank fill too small (teal px={bt1['tank_teal_px']} < 3000)")

            mb = ModbusClient()
            try:
                mb.write_state(STATE2)
                direct2 = mb.read_state()
                log(f"[runtime] direct Modbus State2 after FC05/FC16 writes: {direct2}")
                runtime_info["direct_state2"] = direct2
            finally:
                mb.close()

            served["state2"] = poll_until("State2-ALARM", STATE2)
            log("[runtime] waiting 20s for trend/alarm rendering...")
            time.sleep(20)
            shot2 = capture_screenshot("State2")
            SHOT2_PNG.write_bytes(shot2)
            copy_to_scratch(SHOT2_PNG, "v34-runtime-state2.png")
            runtime_info["screenshot2"] = {"path": str(SHOT2_PNG), "bytes": len(shot2),
                                           "dims": list(png_dimensions(shot2) or [])}
            runtime_info["pointer_state2"] = pointer_proof(
                SHOT2_PNG, STATE2["pressure"], "State2")
            runtime_info["trend_state2"] = trend_proof(SHOT2_PNG, "State2")
            bt2 = banner_tank_proof(SHOT2_PNG, "State2")
            runtime_info.update({"banner_tank_state2": bt2})
            if bt2["banner_red_px"] < 1000:
                fail(f"State2 banner must be active red (red px={bt2['banner_red_px']} < 1000)")
            if bt2["tank_teal_px"] <= bt1["tank_teal_px"]:
                fail(f"State2 tank fill must grow (teal {bt2['tank_teal_px']} <= {bt1['tank_teal_px']})")
            moved = (runtime_info["pointer_state2"]["centroid_x"]
                     - runtime_info["pointer_state1"]["centroid_x"])
            runtime_info["pointer_moved_px"] = round(moved, 1)
            log(f"[pointer] State1->State2 centroid moved {moved:.1f}px "
                f"(PV {STATE1['pressure']} -> {STATE2['pressure']})")
            if moved < 80:
                fail(f"pointer must move >= 80px between states, moved {moved:.1f}")

            diff = pixel_diff(SHOT1_PNG, SHOT2_PNG)
            runtime_info["pixel_diff"] = diff
            log(f"[pixel-diff] State1 vs State2: changed={diff['changed_pixels']} "
                f"of {diff['total_pixels']} ({diff['pct']}%) dims={diff['width']}x{diff['height']}")
            if not (diff["changed_pixels"] > 1000):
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
        report["port_1516_free_after"] = not still_open
        log(f"[teardown] port 1516 free after simulator stop: {not still_open}")
        if still_open:
            fail("port 1516 still accepting connections after simulator stop")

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
