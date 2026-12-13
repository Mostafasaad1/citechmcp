#!/usr/bin/env python3
"""CoolingLoopV3 driver — build the whole demo through CitechMCP only.

Builds the REAL Citect SCADA project ``CoolingLoopV3`` in the real
workstation User root
(``D:\\ProgramData\\AVEVA\\Citect SCADA 2018 R2\\User\\CoolingLoopV3``)
exclusively through newline-delimited JSON-RPC (MCP over stdio) calls to
the built ``CitechMcp.Server.exe`` (default real workstation user root —
no ``--user-root`` override). Nothing in this file touches project DBF
files directly: every Citect artifact is produced by an MCP tool call.

Flow:
  1. Start ``plc_simulator.py`` on 127.0.0.1:1508, verify live Modbus TCP.
  2. Launch CitechMcp.Server.exe, initialize, tools/list (assert 55),
     diagnose_environment, list_starter_styles (assert
     situational_awareness).
  3. create_project CoolingLoopV3 (starter_style situational_awareness;
     skipped cleanly if already registered), standalone topology
     (Cluster1 / CoolingServer), Modbus TCP IO device (CoolingPLC at
     127.0.0.1:1508 unit 1), equipment Utility.CoolingLoop1, the six
     live PLC variable tags.
  4. Alarm category 70 (ack_on_color omitted so SA compiles cleanly),
     digital+analog+advanced alarms, two trends, CoolingLogic.ci.
  5. search_graphics_library for the SA blank template and the three
     real industrial symbols (Pump_Hor, valve_2way_e_r, left_pos0).
  6. pack_project, launch real Citect Studio first (raw exe path, no
     -i), create the CoolingOverview page from the SA template, build
     the zero-overlap Situational Awareness screen (3 real symbols,
     live readouts for all 6 tags, Toggle Pump / Toggle Bypass buttons
     with ``= NOT`` touch Cicode), inspect (0 overlaps, 3 Symbols),
     preview (full) saved to preview.png.
  7. Close Studio/Builder cleanly, set (Page, Startup) and
     (MultiMonitors, StartupPageScreen1) params to CoolingOverview
     (assert no startup_page_not_found warnings), pack, relaunch
     Studio-first, compile_project (assert success, 0 ERROR/FATAL,
     0 diagnostics).
  8. Close Studio/Builder cleanly (zero Citect processes), then
     configure_computer_setup against the real workstation citect.ini
     so CoolingLoopV3 becomes the active configured project.
  9. Stop the PLC simulator and the MCP server; verify a clean machine
     (the unrelated pump simulator on :1504 is never touched).

Usage:  python drive_cooling_v3_mcp.py
Exit 0 = every stage passed. Logs go to stdout; a machine-readable
summary is written to driver-result.json next to this script.
"""

import base64
import ctypes
import json
import os
import queue
import socket
import struct
import subprocess
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
SERVER_EXE = REPO / "src" / "CitechMcp.Server" / "bin" / "x86" / "Debug" / "net48" / "CitechMcp.Server.exe"
STUDIO_EXE = r"D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CitectIDE\CitectIDE.exe"
PLC_SCRIPT = HERE / "plc_simulator.py"
PREVIEW_PNG = HERE / "preview.png"
RESULT_PATH = HERE / "driver-result.json"
SERVER_STDERR_PATH = HERE / "server-stderr.log"
PLC_LOG_PATH = HERE / "plc-stdout.log"

PROJECT = "CoolingLoopV3"
PAGE = "CoolingOverview"
CLUSTER = "Cluster1"
COMPUTER = "CoolingServer"
BOARD = "CoolingBoard"
PORT_NAME = "CoolingPort"
IO_DEVICE = "CoolingPLC"
EQUIPMENT_LEAF = "Utility.CoolingLoop1"
PLC_HOST = "127.0.0.1"
PLC_PORT = 1508
PLC_UNIT = 1
TITLE_TEXT = "Cooling Water Loop - Live Modbus TCP (127.0.0.1:1508)"
TEMPLATE_NAME = "situational_awareness.blank@-HD1080"

CICODE_CONTENT = """REAL FUNCTION CoolingTempDiff(REAL fSupplyC, REAL fReturnC)
    REAL fDiff;
    fDiff = fReturnC - fSupplyC;
    IF fDiff < 0.0 THEN
        fDiff = 0.0;
    END
    RETURN fDiff;
END

REAL FUNCTION CoolingFlowHealth(REAL fFlowLpm, REAL fPumpOn)
    REAL fHealth;
    IF fPumpOn > 0.5 THEN
        fHealth = fFlowLpm / 140.0;
    ELSE
        fHealth = 0.0;
    END
    IF fHealth > 1.0 THEN
        fHealth = 1.0;
    END
    RETURN fHealth;
END
"""

# Citect process image names (lowercase). Anything else is never touched
# (in particular the unrelated python pump simulator on :1504).
CITECT_IMAGE_NAMES = {
    "citectide.exe", "ctdraw32.exe", "ctcmp32.exe", "citect32.exe",
    "citect.exe", "runtimemanager.exe",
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
def citect_processes():
    """Return {pid: imagename} for running Citect processes."""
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
            if name in CITECT_IMAGE_NAMES:
                found[pid] = name
    return found


def _kill_pid(pid):
    subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"],
                   capture_output=True, timeout=60)


def dismiss_blocking_dialogs():
    """BM_CLICK OK/Yes buttons on dialogs owned by our Citect PIDs.

    The bridge-launched Builder can pop blocking info dialogs on cold
    start (e.g. "Get Fields Info: Cannot open file"); the MCP watchdog
    then fails calls fast with builder_modal_dialog until a human
    clicks OK. These are dialogs in processes this run caused (the
    baseline at driver start is zero Citect processes), so the driver
    dismisses them itself. Returns the number of clicks.
    """
    pids = set(citect_processes())
    if not pids:
        return 0
    user32 = ctypes.windll.user32
    BM_CLICK = 0x00F5
    clicked = []

    def wtext(hwnd):
        n = user32.GetWindowTextLengthW(hwnd)
        buf = ctypes.create_unicode_buffer(n + 1)
        user32.GetWindowTextW(hwnd, buf, n + 1)
        return buf.value

    def wclass(hwnd):
        buf = ctypes.create_unicode_buffer(256)
        user32.GetClassNameW(hwnd, buf, 256)
        return buf.value

    def owner(hwnd):
        pid = ctypes.c_ulong(0)
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        return pid.value

    child_cb = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def enum_child(hwnd, _lparam):
        if wclass(hwnd).lower() == "button":
            t = wtext(hwnd).strip().lstrip("&").strip().lower()
            if t in ("ok", "yes"):
                user32.PostMessageW(hwnd, BM_CLICK, 0, 0)
                clicked.append(t)
        return True

    top_cb = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def enum_top(hwnd, _lparam):
        if owner(hwnd) in pids and user32.IsWindowVisible(hwnd):
            cls = wclass(hwnd).lower()
            if "dialog" in cls or cls == "#32770":
                user32.EnumChildWindows(hwnd, child_cb(enum_child), 0)
        return True

    user32.EnumWindows(top_cb(enum_top), 0)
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
    """Gracefully close every Citect process this run caused.

    The baseline at driver start is zero Citect processes, so every
    Citect PID present now belongs to this run. Posts WM_CLOSE, waits,
    then force-kills stragglers (CtCmp32 gets a grace period first).
    Returns True when zero Citect processes remain.
    """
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
        pid = ctypes.c_ulong(0)
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in targets and user32.IsWindowVisible(hwnd):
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
    # CtCmp32 (compiler) may outlive its parent; give it a grace period.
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


# ----------------------------------------------------------------------
# Minimal Modbus TCP client (driver-private, CDAB float decode)
# ----------------------------------------------------------------------
def _read_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("PLC simulator closed the connection")
        buf.extend(chunk)
    return bytes(buf)


class ModbusClient:
    def __init__(self):
        self.sock = socket.create_connection((PLC_HOST, PLC_PORT), timeout=10)
        self.txid = 100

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

    def read_float_cdab(self, reg):
        body = self.request(bytes([0x03]) + struct.pack(">HH", reg, 2))
        lo = struct.unpack(">H", body[2:4])[0]
        hi = struct.unpack(">H", body[4:6])[0]
        return struct.unpack(">f", struct.pack(">HH", hi, lo))[0]

    def write_coil(self, addr, on):
        self.request(bytes([0x05]) + struct.pack(">HH", addr, 0xFF00 if on else 0x0000))


def read_plc_manifest(client):
    coils = client.read_coils(0, 3)
    return {
        "Bool_CircPumpRun": coils[0],
        "Bool_BypassValveOpen": coils[1],
        "Bool_FanRun": coils[2],
        "Real_SupplyTempC": round(client.read_float_cdab(10), 2),
        "Real_ReturnTempC": round(client.read_float_cdab(12), 2),
        "Real_FlowRateLpm": round(client.read_float_cdab(14), 1),
    }


def verify_plc_live(label):
    client = ModbusClient()
    try:
        s1 = read_plc_manifest(client)
        log(f"{label} sample1: {s1}")
        time.sleep(2.0)
        s2 = read_plc_manifest(client)
        log(f"{label} sample2: {s2}")
        if s1 == s2:
            fail(f"{label}: PLC values did not change across 2 s (dead simulator?)")
        orig = s2["Bool_CircPumpRun"]
        client.write_coil(0, not orig)
        back = client.read_coils(0, 1)[0]
        log(f"{label} FC05 coil0: wrote {not orig}, readback {back}")
        if back != (not orig):
            fail(f"{label}: FC05 read-back mismatch")
        client.write_coil(0, orig)
        if client.read_coils(0, 1)[0] != orig:
            fail(f"{label}: FC05 restore mismatch")
        log(f"{label} FC05 coil0 restored to {orig}: OK")
        for name, lo, hi in (("Real_SupplyTempC", 18, 55), ("Real_ReturnTempC", 18, 65),
                             ("Real_FlowRateLpm", 0, 200)):
            if not (lo <= s2[name] <= hi):
                fail(f"{label}: {name}={s2[name]} outside [{lo},{hi}]")
        return s2
    finally:
        client.close()


# ----------------------------------------------------------------------
# MCP stdio client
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
            "clientInfo": {"name": "CoolingLoopV3Driver", "version": "1.0"},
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


# ----------------------------------------------------------------------
# Main flow
# ----------------------------------------------------------------------
def main():
    if not SERVER_EXE.exists():
        fail(f"SERVER EXE MISSING: {SERVER_EXE}")
    if not Path(STUDIO_EXE).exists():
        fail(f"STUDIO EXE MISSING: {STUDIO_EXE}")
    if not PLC_SCRIPT.exists():
        fail(f"PLC SCRIPT MISSING: {PLC_SCRIPT}")

    # Pre-flight: zero Citect processes (baseline — anything appearing
    # later belongs to this run). The :1504 pump simulator is python,
    # never in the Citect image set, and is never touched.
    pre = citect_processes()
    log(f"pre-flight Citect processes: {pre or 'none'}")
    if pre:
        fail(f"Citect processes already running {pre}; close Citect "
             f"Studio/Builder/Runtime first")

    report = {"project_name": PROJECT, "page_name": PAGE}
    watcher_stop = threading.Event()

    # ---- PLC simulator -------------------------------------------------
    plc_log = open(PLC_LOG_PATH, "wb")
    plc = subprocess.Popen([sys.executable, str(PLC_SCRIPT)],
                           stdout=plc_log, stderr=subprocess.STDOUT, cwd=str(HERE))
    log(f"plc_simulator.py started, PID {plc.pid} on {PLC_HOST}:{PLC_PORT}")
    builder = None
    server = None
    studio_proc = None
    exit_code = 0
    try:
        deadline = time.time() + 20
        while time.time() < deadline:
            if plc.poll() is not None:
                fail(f"plc_simulator exited early code={plc.returncode}")
            try:
                with socket.create_connection((PLC_HOST, PLC_PORT), timeout=2):
                    break
            except OSError:
                time.sleep(0.5)
        else:
            fail(f"plc_simulator did not listen on {PLC_HOST}:{PLC_PORT} within 20s")
        report["plc_manifest"] = verify_plc_live("PLC-SIM")

        # Background dialog watcher for our own Builder cold-start dialogs.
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
        report.update({"project_name": PROJECT, "page_name": PAGE,
                       "plc_manifest": report.get("plc_manifest")})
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
                {"name": "Utility", "cluster": CLUSTER,
                 "comment": "CoolingLoopV3 utility plant root"},
                {"name": EQUIPMENT_LEAF, "cluster": CLUSTER,
                 "comment": "Cooling water loop on live Modbus TCP PLC"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_equipment", summary=compact(eq))
        log(f"[equipment] {compact(eq)}")

        tag_rows = [
            {"name": "Bool_CircPumpRun", "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00001", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "CircPumpRun",
             "comment": "Circulation pump run, simulator coil 0 (00001)"},
            {"name": "Bool_BypassValveOpen", "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00002", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "BypassValveOpen",
             "comment": "Bypass valve open, simulator coil 1 (00002)"},
            {"name": "Bool_FanRun", "type": "DIGITAL", "io_device": IO_DEVICE,
             "address": "00003", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "FanRun",
             "comment": "Cooling fan run (ReturnTemp > 35 C), simulator coil 2 (00003)"},
            {"name": "Real_SupplyTempC", "type": "REAL", "io_device": IO_DEVICE,
             "address": "40011", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "SupplyTempC", "eng_units": "degC",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Supply temperature float32 CDAB at 40011"},
            {"name": "Real_ReturnTempC", "type": "REAL", "io_device": IO_DEVICE,
             "address": "40013", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "ReturnTempC", "eng_units": "degC",
             "raw_zero": "0", "raw_full": "100", "eng_zero": "0", "eng_full": "100",
             "comment": "Return temperature float32 CDAB at 40013"},
            {"name": "Real_FlowRateLpm", "type": "REAL", "io_device": IO_DEVICE,
             "address": "40015", "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF,
             "item": "FlowRateLpm", "eng_units": "lpm",
             "raw_zero": "0", "raw_full": "200", "eng_zero": "0", "eng_full": "200",
             "comment": "Flow rate float32 CDAB at 40015"},
        ]
        tags_res = builder.data("bulk_upsert_variable_tags", "bulk_upsert_variable_tags", {
            "project_name": PROJECT, "tags": tag_rows,
        }, timeout=600)
        builder.note("bulk_upsert_variable_tags", summary=compact(tags_res))
        log(f"[tags] {compact(tags_res)}")

        # ---- Alarms (category 70, ack_on_color omitted) ----------------
        cat = builder.data("upsert_alarm_categories", "upsert_alarm_categories", {
            "project_name": PROJECT,
            "categories": [{"name": "70", "comment": "CoolingLoopV3 process alarms"}],
        }, timeout=600)
        builder.note("upsert_alarm_categories", summary=compact(cat))
        log(f"[alarm category 70] {compact(cat)}")

        alarms_res = builder.data("bulk_upsert_alarms", "bulk_upsert_alarms", {
            "project_name": PROJECT,
            "alarms": [
                {"name": "Alm_PumpOff", "type": "digital",
                 "display_name": "Pump Off", "cluster": CLUSTER, "category": "70",
                 "equipment": EQUIPMENT_LEAF,
                 "description": "Circulation pump stopped (Bool_CircPumpRun off)",
                 "var_a": "Bool_CircPumpRun",
                 "comment": "Digital alarm on circulation pump coil"},
                {"name": "Alm_SupplyTempHigh", "type": "analog",
                 "display_name": "Supply Temp High", "cluster": CLUSTER, "category": "70",
                 "equipment": EQUIPMENT_LEAF, "var": "Real_SupplyTempC",
                 "high": "42", "high_high": "50",
                 "comment": "Analog high supply temperature alarm"},
                {"name": "Alm_CoolingDeltaHigh", "type": "advanced",
                 "display_name": "Cooling Delta High", "cluster": CLUSTER, "category": "70",
                 "equipment": EQUIPMENT_LEAF,
                 "description": "Return-supply temperature delta above 8 C",
                 "expr": "Real_ReturnTempC - Real_SupplyTempC > 8",
                 "comment": "Advanced cooling-delta alarm"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_alarms", summary=compact(alarms_res))
        log(f"[alarms] {compact(alarms_res)}")

        trends_res = builder.data("bulk_upsert_trends", "bulk_upsert_trends", {
            "project_name": PROJECT,
            "trends": [
                {"name": "Tr_SupplyTempC", "cluster": CLUSTER, "expr": "Real_SupplyTempC",
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "degC", "eng_zero": "0", "eng_full": "100",
                 "equipment": EQUIPMENT_LEAF, "comment": "Supply temperature trend"},
                {"name": "Tr_FlowRateLpm", "cluster": CLUSTER, "expr": "Real_FlowRateLpm",
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "lpm", "eng_zero": "0", "eng_full": "200",
                 "equipment": EQUIPMENT_LEAF, "comment": "Cooling water flow trend"},
            ],
        }, timeout=600)
        builder.note("bulk_upsert_trends", summary=compact(trends_res))
        log(f"[trends] {compact(trends_res)}")

        cicode_res = builder.data("write_cicode_file", "write_cicode_file", {
            "project_name": PROJECT, "filename": "CoolingLogic.ci",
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
        if template_ref.lower() != TEMPLATE_NAME.lower():
            log(f"[search template] WARNING: chose {template_ref}, expected {TEMPLATE_NAME}")

        def find_symbol(symbol_name, library_name):
            for args in (
                {"project_name": PROJECT, "query": symbol_name, "kind": "symbol",
                 "library": library_name, "limit": 50},
                {"project_name": PROJECT, "query": symbol_name, "kind": "symbol",
                 "limit": 100},
            ):
                data = search(f"search_graphics_library({symbol_name})", args)
                for e in data.get("entries") or []:
                    if (str(e.get("name")).lower() == symbol_name.lower()
                            and str(e.get("library")).lower() == library_name.lower()):
                        return e
            fail(f"symbol {symbol_name} in library {library_name} not found")

        sym_pump = find_symbol("Pump_Hor", "pump_inline")
        sym_valve = find_symbol("valve_2way_e_r", "VALVES")
        sym_fan = find_symbol("left_pos0", "fans_inline_large")
        symbols = {"pump": sym_pump, "valve": sym_valve, "fan": sym_fan}
        report["symbols"] = {k: {"name": v.get("name"), "library": v.get("library"),
                                 "source_project": v.get("source_project")}
                             for k, v in symbols.items()}
        log(f"[search symbols] {compact(report['symbols'])}")

        # ---- Pack, then Studio-first graphics session ------------------
        packed = builder.data("pack_project", "pack_project",
                              {"project_name": PROJECT}, timeout=900)
        builder.note("pack_project", removed_records=packed.get("removed_records"),
                     indexes_rebuilt=packed.get("indexes_rebuilt"))
        log(f"[pack #1] removed_records={packed.get('removed_records')} "
            f"rebuilt={packed.get('indexes_rebuilt')}")

        def launch_studio_first(label):
            """Real Studio-first launch: raw exe path string, no -i arg."""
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
            """Graphics call with modal-dialog dismissal + mismatch retry.

            A builder_project_mismatch after the external Studio launch
            means Studio opened the previously active project; closing
            our session lets the bridge launch its own verified Builder
            (ProjectSelect to CoolingLoopV3), which is the proven lane.
            Mutates are transactional (snapshot rollback on failure),
            so re-applying the same batch after dismissal is safe.
            """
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
                    # Stale COM session after an external Builder was
                    # closed: the bridge resets the dead RCW on RPC
                    # loss (0x800706BA) and the next call re-launches.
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
                    "template_name": TEMPLATE_NAME, "overwrite": True,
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
                    "self-launch will ProjectSelect CoolingLoopV3")
                close_citect_sessions("create mismatch recovery")
                studio_proc = None
                time.sleep(3)
                continue
            if code == "builder_modal_dialog" and attempt < 4:
                dismiss_until_quiet(max_s=25)
                time.sleep(2)
                continue
            if code == "internal_error" and attempt < 4:
                # Stale COM session (RPC loss 0x800706BA) after the
                # mismatched external Builder was closed: the bridge
                # resets the dead RCW and the next call re-launches.
                log("[create] retrying after internal_error (stale COM reset)")
                dismiss_until_quiet(max_s=15)
                time.sleep(5)
                continue
            if "timed out" in msg.lower() and attempt < 4:
                dismiss_until_quiet(max_s=15)
                # A timed-out PageNew may still have persisted the page.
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

        # ---- Build the CoolingOverview screen ---------------------------
        title_y = content_top
        sym_y = title_y + 85
        label_y = sym_y + 215
        row_y0 = label_y + 65
        row_h = 58
        buttons_y = row_y0 + 6 * row_h + 15
        buttons_bottom = buttons_y + 60
        if buttons_bottom > bottom_limit - 10:
            fail(f"layout overflow: buttons bottom {buttons_bottom} > "
                 f"bottom_limit {bottom_limit}; content_top={content_top}")
        log(f"[layout] title_y={title_y} sym_y={sym_y} label_y={label_y} "
            f"row_y0={row_y0} buttons_y={buttons_y} bottom={buttons_bottom}")

        ops = []
        op_index = {}

        def add_op(key, op):
            op_index[key] = len(ops)
            ops.append(op)

        add_op("title", {"kind": "place_primitive", "primitive_type": "text",
                         "x": 60, "y": title_y, "width": 1700, "height": 55,
                         "text": TITLE_TEXT})
        for key, sym, x in (("sym_pump", sym_pump, 150),
                            ("sym_valve", sym_valve, 750),
                            ("sym_fan", sym_fan, 1350)):
            add_op(key, {"kind": "place_symbol",
                         "library_name": sym.get("library"),
                         "symbol_name": sym.get("name"),
                         "library_project_name": sym.get("source_project"),
                         "x": x, "y": sym_y})
        for key, label, x in (("lbl_pump", "Circ Pump", 150),
                              ("lbl_valve", "Bypass Valve", 750),
                              ("lbl_fan", "Cooling Fan", 1350)):
            add_op(key, {"kind": "place_primitive", "primitive_type": "text",
                         "x": x, "y": label_y, "width": 320, "height": 45,
                         "text": label})

        readout_rows = [
            ("Supply Temp", "Real_SupplyTempC", "degC", True),
            ("Return Temp", "Real_ReturnTempC", "degC", True),
            ("Flow Rate", "Real_FlowRateLpm", "lpm", True),
            ("Circ Pump Run", "Bool_CircPumpRun", "1 = ON", False),
            ("Bypass Valve Open", "Bool_BypassValveOpen", "1 = OPEN", False),
            ("Fan Run", "Bool_FanRun", "1 = ON", False),
        ]
        for i, (label, tag, units, is_real) in enumerate(readout_rows):
            y = row_y0 + i * row_h
            add_op(f"row{i}_label", {"kind": "place_primitive",
                                     "primitive_type": "text", "x": 150, "y": y,
                                     "width": 300, "height": 42, "text": label})
            add_op(f"row{i}_display", {"kind": "place_primitive",
                                       "primitive_type": "number_display",
                                       "x": 470, "y": y, "width": 210, "height": 42,
                                       "text": tag})
            add_op(f"row{i}_units", {"kind": "place_primitive",
                                     "primitive_type": "text", "x": 700, "y": y,
                                     "width": 180, "height": 42, "text": units})
        add_op("btn_pump", {"kind": "place_primitive", "primitive_type": "button",
                            "x": 150, "y": buttons_y, "width": 340, "height": 60,
                            "text": "Toggle Pump"})
        add_op("btn_bypass", {"kind": "place_primitive", "primitive_type": "button",
                              "x": 560, "y": buttons_y, "width": 340, "height": 60,
                              "text": "Toggle Bypass"})
        if buttons_bottom + 60 < bottom_limit:
            add_op("footer", {"kind": "place_primitive", "primitive_type": "text",
                              "x": 60, "y": buttons_bottom + 15, "width": 1500,
                              "height": 40,
                              "text": "CoolingPLC - MODNET CDAB - Cluster1 - Utility.CoolingLoop1"})

        batch1_env, _ = call_gfx("mutate_graphics_page(placements)",
                                 "mutate_graphics_page", {
                                     "project_name": PROJECT, "page_name": PAGE,
                                     "operations": ops}, timeout=900)
        data1 = batch1_env.get("data") or {}
        applied = data1.get("applied") or []
        builder.note("mutate_graphics_page(placements)(attempt1)",
                     applied=applied, saved=data1.get("saved"),
                     result_warnings=data1.get("warnings"))
        log(f"[mutate placements] applied={len(applied)}/{len(ops)} "
            f"saved={data1.get('saved')} warnings={compact(data1.get('warnings'))}")
        if len(applied) != len(ops):
            fail(f"placement count mismatch {len(applied)} vs {len(ops)}: {compact(applied, 2000)}")

        an_by_index = {}
        for pos, item in enumerate(applied):
            if not isinstance(item, dict):
                continue
            idx = item.get("index", item.get("operation_index"))
            an = item.get("an", item.get("animation_number"))
            if idx is not None and an is not None:
                an_by_index[int(idx)] = an
            elif an is not None:
                an_by_index[pos] = an
        log(f"[mutate placements] AN map: {an_by_index}")
        missing = [k for k in op_index if op_index[k] not in an_by_index]
        if missing:
            fail(f"could not map ANs for ops {missing}; applied={compact(applied, 2000)}")

        prop_ops = []
        for i, (_label, tag, _units, is_real) in enumerate(readout_rows):
            an = an_by_index[op_index[f"row{i}_display"]]
            props = {"display_value": tag}
            if is_real:
                props["display_value_type"] = "numeric"
            prop_ops.append({"kind": "set_properties", "an": an, "properties": props})
        prop_ops.append({"kind": "set_properties",
                         "an": an_by_index[op_index["btn_pump"]],
                         "properties": {"touch_cicode":
                                        "Bool_CircPumpRun = NOT Bool_CircPumpRun"}})
        prop_ops.append({"kind": "set_properties",
                         "an": an_by_index[op_index["btn_bypass"]],
                         "properties": {"touch_cicode":
                                        "Bool_BypassValveOpen = NOT Bool_BypassValveOpen"}})

        batch2_env, _ = builder.call(
            "mutate_graphics_page(bindings)", "mutate_graphics_page", {
                "project_name": PROJECT, "page_name": PAGE,
                "operations": prop_ops}, timeout=900, expect_ok=False)
        if batch2_env.get("ok"):
            builder.note("mutate_graphics_page(bindings)",
                         applied=(batch2_env.get("data") or {}).get("applied"))
            log(f"[mutate bindings] ok warnings={compact(batch2_env.get('warnings'))}")
        else:
            err = batch2_env.get("error") or {}
            log(f"[mutate bindings] combined [{err.get('code')}] failed; "
                f"per-op fallback (slim retry drops display_value_type)")
            for i, op in enumerate(prop_ops):
                env_i, _ = builder.call(
                    f"mutate_graphics_page(bindings op{i})", "mutate_graphics_page", {
                        "project_name": PROJECT, "page_name": PAGE,
                        "operations": [op]}, timeout=900, expect_ok=False)
                if not env_i.get("ok"):
                    slim = json.loads(json.dumps(op))
                    slim.get("properties", {}).pop("display_value_type", None)
                    env_i, _ = builder.call(
                        f"mutate_graphics_page(bindings op{i} slim)",
                        "mutate_graphics_page", {
                            "project_name": PROJECT, "page_name": PAGE,
                            "operations": [slim]}, timeout=900, expect_ok=False)
                if not env_i.get("ok"):
                    fail(f"binding op{i} failed: {compact(env_i, 1500)}")
                log(f"[mutate bindings] op{i} ok")

        # ---- Inspect + assert -------------------------------------------
        insp_env, _ = call_gfx("inspect_graphics_page", "inspect_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE}, timeout=900)
        insp = insp_env.get("data") or {}
        objects = insp.get("objects") or []
        report["graphics_objects"] = objects
        symbol_objs = [o for o in objects
                       if str(o.get("object_type")).lower() == "symbol"]
        placed = [o for o in objects if o.get("an") not in template_ans]
        log(f"[inspect] total={len(objects)} placed={len(placed)} "
            f"symbols={len(symbol_objs)}")
        for o in objects:
            log(f"  obj an={o.get('an')} type={o.get('object_type')} "
                f"x={o.get('x')} y={o.get('y')} w={o.get('width')} h={o.get('height')} "
                f"text={str(o.get('text'))[:50]!r}")

        def overlaps(objs):
            boxes = []
            for o in objs:
                w, h = num(o.get("width")), num(o.get("height"))
                if w > 0 and h > 0:
                    boxes.append((o.get("an"), num(o.get("x")), num(o.get("y")),
                                  num(o.get("x")) + w, num(o.get("y")) + h))
            hits = []
            for i in range(len(boxes)):
                for j in range(i + 1, len(boxes)):
                    a, b = boxes[i], boxes[j]
                    if a[1] < b[3] and b[1] < a[3] and a[2] < b[4] and b[2] < a[4]:
                        hits.append((a[0], b[0]))
            return hits, len(boxes)

        placed_hits, placed_boxes = overlaps(placed)
        all_hits, all_boxes = overlaps(objects)
        # Placed-involved overlaps only (template master objects are
        # vendor-shipped and out of scope).
        placed_ans = {o.get("an") for o in placed}
        placed_involved = [h for h in all_hits if h[0] in placed_ans or h[1] in placed_ans]
        builder.note("inspect_graphics_page", object_count=len(objects),
                     symbol_count=len(symbol_objs), placed_count=len(placed),
                     placed_boxes=placed_boxes, placed_overlaps=placed_hits,
                     all_overlaps=all_hits)
        log(f"[inspect] placed_boxes={placed_boxes} placed_overlaps={placed_hits} "
            f"all_overlaps={len(all_hits)}")
        if len(symbol_objs) != 3:
            fail(f"expected exactly 3 Symbol objects, found {len(symbol_objs)}: "
                 f"{compact(symbol_objs, 1500)}")
        if placed_involved:
            fail(f"placed objects overlap: {placed_involved}")

        # ---- Preview -----------------------------------------------------
        prev_env, prev_raw = call_gfx("preview_graphics_page", "preview_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE, "mode": "full"}, timeout=900)
        prev_data = prev_env.get("data") or {}
        image_block = next((b for b in (prev_raw.get("content") or [])
                            if b.get("type") == "image"), None)
        preview_info = {
            "capture_source": prev_data.get("capture_source"),
            "mime_type": prev_data.get("mime_type"),
            "width": prev_data.get("width"), "height": prev_data.get("height"),
            "image_block_present": image_block is not None,
        }
        builder.note("preview_graphics_page", **preview_info)
        log(f"[preview] {preview_info}")
        if image_block is None:
            fail("preview returned no image block")
        payload = image_block.get("data") or ""
        if "�" in payload:
            fail("U+FFFD corruption in preview image data; refusing to write file")
        decoded = base64.b64decode(payload, validate=True)
        PREVIEW_PNG.write_bytes(decoded)
        dims = png_dimensions(decoded)
        preview_info.update({"status": "saved", "bytes": len(decoded),
                             "png_dims": list(dims) if dims else None,
                             "path": str(PREVIEW_PNG)})
        report["preview"] = preview_info
        builder.records[-1].update(preview_info)
        log(f"[preview] saved {PREVIEW_PNG} bytes={len(decoded)} png_dims={dims}")
        if dims is None:
            fail(f"preview image is not a PNG (magic={decoded[:8].hex()})")

        # ---- Close, startup params, pack, compile -----------------------
        if not close_citect_sessions("before startup params"):
            fail("Citect processes still running before bulk_upsert_parameters")

        params_env, _ = builder.call("bulk_upsert_parameters", "bulk_upsert_parameters", {
            "project_name": PROJECT,
            "parameters": [
                {"section": "Page", "name": "Startup", "value": PAGE,
                 "comment": "CoolingLoopV3 startup page"},
                {"section": "MultiMonitors", "name": "StartupPageScreen1", "value": PAGE,
                 "comment": "CoolingLoopV3 SA screen-1 startup page"},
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

        # ---- Close + configure computer setup ---------------------------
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

        # Final registration confirmation via MCP.
        final_projects = builder.data("list_projects(final)", "list_projects", {},
                                      timeout=300)
        final_names = [str(r.get("name")) for r in (final_projects.get("projects") or [])
                       if isinstance(r, dict) and r.get("name")]
        report["registered_in_master_final"] = any(
            n.lower() == PROJECT.lower() for n in final_names)
        log(f"[final list_projects] CoolingLoopV3 registered="
            f"{report['registered_in_master_final']} dir_exists={project_dir.is_dir()}")
        if not report["registered_in_master_final"]:
            fail("CoolingLoopV3 missing from MASTER.DBF registration at end")

    except Exception as exc:  # noqa: BLE001 - driver must report, not hide
        log(f"DRIVER FAILURE: {exc}")
        if builder is not None:
            builder.report["driver_failure"] = str(exc)
        exit_code = 1
    finally:
        watcher_stop.set()
        # Clean machine: close every Citect session we caused, stop our
        # PLC simulator, stop the MCP server. Never touch :1504 python.
        try:
            still = citect_processes()
            if still:
                log(f"[teardown] Citect processes remain {still}; closing")
                close_citect_sessions("final teardown")
        except Exception as exc:  # noqa: BLE001
            log(f"[teardown] close problem: {exc}")
        try:
            if plc.poll() is None:
                plc.terminate()
                try:
                    plc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    plc.kill()
                    plc.wait(timeout=10)
                log(f"[teardown] plc_simulator stopped (was PID {plc.pid})")
            plc_log.close()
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
                builder.report["plc_stopped"] = plc.poll() is not None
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
