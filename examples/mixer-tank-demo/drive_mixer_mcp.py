#!/usr/bin/env python3
"""End-to-end driver for the MixerTankLive CitechMCP integration test.

Builds the REAL Citect SCADA project `MixerTankLive` in the workstation
Citect User root exclusively through JSON-RPC 2.0 stdio calls to the
compiled CitechMcp.Server.exe. Nothing in this script reads, writes or
patches any Citect .dbf/.ndx/.ctg/.ctF/.ci/MASTER.DBF file directly:
every Citect artifact is produced by an MCP tool call.

Flow:
  1. Start plc_simulator.py on 127.0.0.1:1506, verify live Modbus TCP.
  2. Launch CitechMcp.Server.exe (after confirming zero Citect
     processes), initialize, tools/list (49 tools), diagnose_environment.
  3. create_project MixerTankLive (Tab_Style_1_HD1080_titlebar starter).
  4. provision_standalone_topology (Cluster1 / MixerServer) and
     provision_io_device (modbus_tcp / MODNET MixerPLC at 127.0.0.1:1506).
  5. Re-read the live PLC manifest, then import equipment + 5 variable
     tags, alarm category 60 + 3 alarms, 2 trends, MixerHelpers.ci.
  6. pack_project.
  7. list_graphics_library, create_graphics_page MixerOverview, build
     the operator screen with mutate_graphics_page (real Genie/Symbol
     placement when the library offers one), inspect, preview (full).
  8. compile_project; require success with 0 ERROR/FATAL diagnostics.
  9. Clean teardown: close MCP server (exit 0 expected), gracefully
     close only the Graphics Builder processes this run caused, stop
     the simulator (never touches the unrelated PID on port 1504).

The real Citect project stays in
  D:\\ProgramData\\AVEVA\\Citect SCADA 2018 R2\\User\\MixerTankLive
so it can be opened in Citect Studio afterwards.

Usage:  python drive_mixer_mcp.py
Exit 0 = every stage passed. Logs go to stdout and to logs/ next to
this script.
"""

import base64
import ctypes
import json
import os
import queue
import re
import socket
import struct
import subprocess
import sys
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
SERVER_EXE = r"D:\CitechMcp_project_\src\CitechMcp.Server\bin\x86\Debug\net48\CitechMcp.Server.exe"
SIMULATOR = os.path.join(HERE, "plc_simulator.py")
PREVIEW_PNG = os.path.join(HERE, "preview.png")
LOG_DIR = os.path.join(HERE, "logs")
USER_ROOT = r"D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User"
PROJECT = "MixerTankLive"
PAGE = "MixerOverview"
CLUSTER = "Cluster1"
COMPUTER = "MixerServer"
IO_DEVICE = "MixerPLC"
PLC_HOST = "127.0.0.1"
PLC_PORT = 1506
PLC_UNIT = 1

CICODE_CONTENT = """REAL FUNCTION MixerViscosityAtTemp(REAL fTemp)
    REAL fVisc;
    fVisc = 120.0 - 0.85 * (fTemp - 20.0);
    IF fVisc < 15.0 THEN
        fVisc = 15.0;
    END
    IF fVisc > 140.0 THEN
        fVisc = 140.0;
    END
    RETURN fVisc;
END

INT FUNCTION MixerTempBand(REAL fTemp)
    IF fTemp > 78.0 THEN
        RETURN 2;
    ELSE
        IF fTemp > 60.0 THEN
            RETURN 1;
        END
    END
    RETURN 0;
END
"""

# PLC manifest: (tag, citect type, modbus kind, address/reg, eng units, eng full)
PLC_MANIFEST = [
    ("Bool_AgitatorRun", "DIGITAL", "coil", 0, "", None),
    ("Bool_HeaterOn", "DIGITAL", "coil", 1, "", None),
    ("Real_BatchTempC", "REAL", "float", 10, "degC", "100"),
    ("Real_ViscosityCp", "REAL", "float", 12, "cP", "150"),
    ("Real_TorqueNm", "REAL", "float", 14, "Nm", "60"),
]

# Citect process image names (lowercase). Anything else is never touched.
CITECT_IMAGE_NAMES = {"citectide.exe", "ctdraw32.exe", "citect32.exe", "citect.exe"}


def log(msg):
    line = f"[{time.strftime('%H:%M:%S')}] {msg}"
    print(line, flush=True)


def fail(msg):
    raise RuntimeError(msg)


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


def graceful_close_window_pids(pids):
    """Post WM_CLOSE to the top-level windows owned by the given PIDs."""
    if not pids:
        return
    user32 = ctypes.windll.user32
    WM_CLOSE = 0x0010
    ENUM_PROC = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    targets = set(int(p) for p in pids)
    found = []

    def callback(hwnd, _lparam):
        pid = ctypes.c_ulong(0)
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in targets and user32.IsWindowVisible(hwnd):
            found.append(hwnd)
            user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
        return True

    user32.EnumWindows(ENUM_PROC(callback), 0)
    log(f"posted WM_CLOSE to {len(found)} window(s) for PIDs {sorted(targets)}")


def dismiss_blocking_dialogs():
    """BM_CLICK OK/Yes buttons on dialogs owned by our Citect PIDs.

    The bridge-launched Builder can pop a blocking info dialog on cold
    start (e.g. "Get Fields Info: Cannot open file"); the MCP watchdog
    then fails every call fast with builder_modal_dialog until a human
    clicks OK. These are dialogs in processes this run caused, so the
    driver dismisses them itself. Returns (clicks, dialog_titles).
    """
    pids = set(citect_processes())
    if not pids:
        return 0, []
    user32 = ctypes.windll.user32
    BM_CLICK = 0x00F5
    clicked = []
    titles = []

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
            # Strip Win32 accelerator prefixes ("&Yes" -> "yes"): the
            # CtCmp32 "Nothing to compile. Compile anyway?" dialog
            # labels its buttons &Yes/&No.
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
                titles.append(wtext(hwnd))
            user32.EnumChildWindows(hwnd, child_cb(enum_child), 0)
        return True

    user32.EnumWindows(top_cb(enum_top), 0)
    return len(clicked), titles


def dismiss_until_quiet(max_s=20, quiet_s=3):
    """Repeatedly dismiss blocking OK/Yes dialogs until quiet.

    Cold-start dialog chains are sequential (e.g. "Get Fields Info"
    then "Initializing dbf"), so a single pass is not enough. Polls
    every second; stops after `quiet_s` seconds with no clicks or
    after `max_s` total. Returns total clicks dismissed.
    """
    total = 0
    quiet_for = 0.0
    deadline = time.time() + max_s
    while time.time() < deadline:
        n_clicks, titles = dismiss_blocking_dialogs()
        if n_clicks:
            total += n_clicks
            quiet_for = 0.0
            log(f"dismiss_until_quiet: clicked {n_clicks} dialog button(s); titles={titles}")
        else:
            quiet_for += 1.0
            if quiet_for >= quiet_s:
                break
        time.sleep(1.0)
    return total


def wait_processes_gone(pids, timeout_s):
    deadline = time.time() + timeout_s
    while time.time() < deadline:
        alive = [p for p in pids if p in citect_processes()]
        if not alive:
            return True
        time.sleep(1.0)
    return not [p for p in pids if p in citect_processes()]


# ----------------------------------------------------------------------
# Minimal Modbus TCP client (driver-private copy for live verification)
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

    def read_float(self, reg):
        body = self.request(bytes([0x03]) + struct.pack(">HH", reg, 2))
        return struct.unpack(">f", body[2:6])[0]

    def write_coil(self, addr, on):
        self.request(bytes([0x05]) + struct.pack(">HH", addr, 0xFF00 if on else 0x0000))


def read_plc_manifest(client):
    coils = client.read_coils(0, 2)
    values = {
        "Bool_AgitatorRun": coils[0],
        "Bool_HeaterOn": coils[1],
        "Real_BatchTempC": client.read_float(10),
        "Real_ViscosityCp": client.read_float(12),
        "Real_TorqueNm": client.read_float(14),
    }
    return values


def verify_plc_live(label):
    """Two samples 2 s apart + FC05 write/read-back/restore. Returns values."""
    client = ModbusClient()
    try:
        s1 = read_plc_manifest(client)
        log(f"{label} sample1: {s1}")
        time.sleep(2.0)
        s2 = read_plc_manifest(client)
        log(f"{label} sample2: {s2}")
        changed = any(s1[k] != s2[k] for k in s1)
        log(f"{label} live change between samples: {changed}")
        if not changed:
            fail(f"{label}: PLC values did not change across 2 s (dead simulator?)")
        orig = s2["Bool_AgitatorRun"]
        client.write_coil(0, not orig)
        back = client.read_coils(0, 1)[0]
        log(f"{label} FC05 coil0: wrote {not orig}, readback {back}")
        if back != (not orig):
            fail(f"{label}: FC05 read-back mismatch")
        client.write_coil(0, orig)
        restored = client.read_coils(0, 1)[0]
        if restored != orig:
            fail(f"{label}: FC05 restore mismatch readback={restored}")
        log(f"{label} FC05 coil0 restored to {orig}: OK")
        for name, lo, hi in (("Real_BatchTempC", 0, 120), ("Real_ViscosityCp", 15, 140), ("Real_TorqueNm", 0, 60)):
            if not (lo <= s2[name] <= hi):
                fail(f"{label}: {name}={s2[name]} outside [{lo},{hi}]")
        return s2
    finally:
        client.close()


# ----------------------------------------------------------------------
# MCP stdio client
# ----------------------------------------------------------------------
class McpToolError(RuntimeError):
    def __init__(self, tool, envelope):
        err = envelope.get("error", {})
        super().__init__(f"MCP tool {tool} failed [{err.get('code')}]: {err.get('message')}")
        self.envelope = envelope


class McpClient:
    def __init__(self, err_log_path):
        self._err = open(err_log_path, "w", encoding="utf-8")
        self.proc = subprocess.Popen([SERVER_EXE], stdin=subprocess.PIPE,
                                     stdout=subprocess.PIPE, stderr=self._err,
                                     text=True, bufsize=1)
        self._q = queue.Queue()
        self._next_id = 0
        threading.Thread(target=self._reader, daemon=True).start()
        self.tools = {}

    def _reader(self):
        for line in self.proc.stdout:
            self._q.put(line)

    def _send(self, obj):
        line = json.dumps(obj)
        log(f"MCP >> {line[:300]}")
        self.proc.stdin.write(line + "\n")
        self.proc.stdin.flush()

    def _wait(self, want_id, timeout_s):
        deadline = time.time() + timeout_s
        while time.time() < deadline:
            if self.proc.poll() is not None:
                fail(f"MCP server exited early with code {self.proc.returncode}")
            try:
                line = self._q.get(timeout=2)
            except queue.Empty:
                continue
            try:
                msg = json.loads(line)
            except Exception:
                continue
            if msg.get("id") == want_id:
                return msg
            log(f"MCP << (non-matching id={msg.get('id')}) {line[:200]}")
        fail(f"timed out after {timeout_s}s waiting for MCP response id={want_id}")

    def request(self, method, params=None, timeout_s=120):
        self._next_id += 1
        req = {"jsonrpc": "2.0", "id": self._next_id, "method": method}
        if params is not None:
            req["params"] = params
        self._send(req)
        return self._wait(self._next_id, timeout_s)

    def notify(self, method):
        self._send({"jsonrpc": "2.0", "method": method})

    def initialize(self):
        resp = self.request("initialize", {
            "protocolVersion": "2024-11-05", "capabilities": {},
            "clientInfo": {"name": "mixer-tank-demo-driver", "version": "1.0"}})
        log(f"MCP initialize result: {json.dumps(resp.get('result', {}))[:300]}")
        self.notify("notifications/initialized")
        # Ping first: proves the session is live before tools/list.
        self.request("ping", {}, timeout_s=30)

    def list_tools(self):
        resp = self.request("tools/list", timeout_s=120)
        tools = resp.get("result", {}).get("tools", [])
        self.tools = {t["name"]: t for t in tools}
        return tools

    def call(self, name, arguments=None, timeout_s=300):
        args = arguments or {}
        log(f"MCP tools/call {name} args={json.dumps(args)[:600]}")
        t0 = time.time()
        resp = self.request("tools/call", {"name": name, "arguments": args}, timeout_s=timeout_s)
        result = resp.get("result")
        if result is None:
            fail(f"tools/call {name}: no result in response: {json.dumps(resp)[:1000]}")
        content = result.get("content", [])
        text = ""
        image = None
        for block in content:
            if block.get("type") == "text":
                text = block.get("text", "")
            elif block.get("type") == "image":
                image = block
        if not text:
            fail(f"tools/call {name}: empty content: {json.dumps(result)[:1000]}")
        envelope = json.loads(text)
        elapsed = time.time() - t0
        if not envelope.get("ok"):
            log(f"MCP tools/call {name} FAILED after {elapsed:.1f}s: {json.dumps(envelope)[:3000]}")
            raise McpToolError(name, envelope)
        data = envelope.get("data")
        if envelope.get("warnings"):
            log(f"MCP tools/call {name} warnings: {envelope['warnings']}")
        log(f"MCP tools/call {name} OK ({elapsed:.1f}s) data={json.dumps(data)[:1200]}")
        return {"data": data, "warnings": envelope.get("warnings", []), "image": image, "raw_result": result}

    def close(self):
        """Close stdin and wait for the server to exit. Returns exit code."""
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
        except Exception:
            pass
        try:
            code = self.proc.wait(timeout=60)
        except subprocess.TimeoutExpired:
            log("MCP server did not exit within 60s; terminating our server process")
            self.proc.terminate()
            try:
                code = self.proc.wait(timeout=15)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                code = self.proc.wait(timeout=15)
        try:
            self._err.close()
        except Exception:
            pass
        return code


# ----------------------------------------------------------------------
# Graphics helpers
# ----------------------------------------------------------------------
KEYWORDS = ("motor", "tank", "pump", "agitator", "mixer", "indicator", "lamp",
            "gauge", "level", "valve", "fan", "meter")


def library_stem(entry):
    """Best-effort library stem for a list_graphics_library entry."""
    for key in ("library_name", "library"):
        if entry.get(key):
            return entry[key]
    fname = entry.get("file_name") or entry.get("name") or ""
    stem = os.path.splitext(os.path.basename(fname))[0]
    return stem


def find_genie_candidate(entries, prefer_genies=True):
    kinds = ("genie_library", "super_genie_library") if prefer_genies else ("symbol",)
    candidates = []
    for e in entries:
        if e.get("kind") not in kinds:
            continue
        gname = e.get("genie_name") or e.get("symbol_name") or e.get("name") or ""
        hay = f"{gname} {e.get('file_name', '')} {library_stem(e)}".lower()
        score = sum(1 for kw in KEYWORDS if kw in hay)
        if score:
            candidates.append((score, e, gname))
    candidates.sort(key=lambda c: -c[0])
    return candidates


def build_substitutions(params, tag_value):
    subs = {}
    for p in params:
        pname = p.get("name", "")
        low = pname.lower()
        if low in ("x", "y", "width", "height"):
            continue
        if any(k in low for k in ("tag", "var", "expr", "value", "input", "process")):
            subs[pname] = tag_value
        elif p.get("default_value") not in (None, ""):
            subs[pname] = str(p["default_value"])
    return subs


def png_dimensions(path):
    with open(path, "rb") as f:
        data = f.read(32)
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        fail(f"preview file {path} is not a PNG (bad signature)")
    width, height = struct.unpack(">II", data[16:24])
    return width, height, os.path.getsize(path)


# ----------------------------------------------------------------------
# Main flow
# ----------------------------------------------------------------------
def main():
    os.makedirs(LOG_DIR, exist_ok=True)
    summary = {"stages": []}

    def stage(name):
        summary["stages"].append(name)
        log(f"=== STAGE: {name} ===")

    # Pre-flight: zero Citect processes, server + user root present.
    if not os.path.exists(SERVER_EXE):
        fail(f"MCP server exe not found: {SERVER_EXE}")
    if not os.path.isdir(USER_ROOT):
        fail(f"Citect User root not found: {USER_ROOT}")
    pre_existing = citect_processes()
    log(f"pre-flight Citect processes: {pre_existing or 'none'}")
    if pre_existing:
        fail(f"Citect processes already running {pre_existing}; refusing to start "
             f"(close Citect Studio/Builder/Runtime first; PID 9904 python on :1504 is unrelated and untouched)")

    # ---- Stage 1: PLC simulator + live verification ------------------
    stage("start plc simulator and verify live over Modbus TCP")
    plc_log = open(os.path.join(LOG_DIR, "plc_run.log"), "w", encoding="utf-8")
    plc = subprocess.Popen([sys.executable, SIMULATOR], stdout=plc_log,
                           stderr=subprocess.STDOUT, cwd=HERE)
    log(f"plc_simulator.py started, PID {plc.pid}")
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
            fail("plc_simulator did not listen on 127.0.0.1:1506 within 20s")
        manifest = verify_plc_live("PLC-SIM")
        summary["plc_manifest"] = manifest
    except Exception:
        try:
            plc.terminate()
        except Exception:
            pass
        raise

    builder_pids_caused = set()
    mcp = None
    watcher_stop = None
    exit_code_holder = {}
    try:
        # ---- Stage 2: MCP server -------------------------------------
        stage("launch MCP server, initialize, tools/list, diagnose")
        mcp = McpClient(os.path.join(LOG_DIR, "mcp_server.log"))
        # Background dialog watcher: cold/warm Builder operations can
        # pop sequential init dialogs MID-operation (e.g. during
        # PageSave), hanging the COM call until the bridge's 30 s
        # timeout. Entry-point checks cannot catch those; this thread
        # clicks OK/Yes on our own Builder PIDs' dialogs within ~0.5 s
        # so the blocked COM call proceeds. Stopped during teardown.
        watcher_stop = threading.Event()

        def _dialog_watcher():
            while not watcher_stop.is_set():
                try:
                    dismiss_blocking_dialogs()
                except Exception:
                    pass
                watcher_stop.wait(0.5)

        threading.Thread(target=_dialog_watcher, daemon=True).start()
        log("background Builder dialog watcher started")
        log(f"CitechMcp.Server.exe PID {mcp.proc.pid}")
        mcp.initialize()
        tools = mcp.list_tools()
        log(f"tools/list returned {len(tools)} tools: {sorted(mcp.tools)}")
        if len(tools) != 49:
            fail(f"expected 49 MCP tools from tools/list, got {len(tools)}")
        summary["tool_count"] = len(tools)
        diag = mcp.call("diagnose_environment", {})["data"]
        summary["diagnose"] = diag
        log(f"diagnose_environment: {json.dumps(diag)[:2000]}")
        for flag in ("studio_running", "studio_lockout_active", "runtime_running", "runtime_lockout_active"):
            if isinstance(diag, dict) and diag.get(flag):
                fail(f"diagnose_environment reports {flag}=true; lockout would break writes: {diag}")
        projects_data = mcp.call("list_projects", {})["data"]
        names = [p.get("name") for p in projects_data.get("projects", [])] if isinstance(projects_data, dict) else []
        log(f"registered projects ({len(names)}): {names}")

        # ---- Stage 3: create project ---------------------------------
        stage("create_project MixerTankLive")
        if PROJECT in names:
            log(f"{PROJECT} already registered; keeping existing project")
            summary["project_created"] = False
        else:
            created = mcp.call("create_project", {
                "project_name": PROJECT,
                "starter_name": "Tab_Style_1_HD1080_titlebar",
            }, timeout_s=600)["data"]
            summary["project_created"] = True
            log(f"create_project result: {json.dumps(created)[:1500]}")

        # ---- Stage 4: topology + IO device ---------------------------
        stage("provision_standalone_topology Cluster1/MixerServer")
        topo = mcp.call("provision_standalone_topology", {
            "project_name": PROJECT,
            "cluster_name": CLUSTER,
            "computer_name": COMPUTER,
            "dns_name": "localhost",
            "alarm_server_name": "AlarmServer1",
            "trend_server_name": "TrendServer1",
            "report_server_name": "ReportServer1",
        }, timeout_s=600)["data"]
        log(f"topology result: {json.dumps(topo)[:1500]}")

        stage("provision_io_device modbus_tcp MixerPLC")
        io_result = mcp.call("provision_io_device", {
            "project_name": PROJECT,
            "preset": "modbus_tcp",
            "io_device_name": IO_DEVICE,
            "computer_name": COMPUTER,
            "board_name": "TCPIPBoard",
            "port_name": "ModbusPort",
            "port_overrides": {"OPTIONS": f"-I{PLC_HOST} -P{PLC_PORT} -T"},
            "unit_overrides": {"ADDR": str(PLC_UNIT)},
        }, timeout_s=600)["data"]
        log(f"io device result: {json.dumps(io_result)[:2000]}")
        summary["io_device"] = io_result
        for table in ("cluster", "computer", "board", "port", "io_device"):
            recs = mcp.call("list_records", {"table": table, "project_name": PROJECT})["data"]
            log(f"list_records {table}: {json.dumps(recs)[:1200]}")

        # ---- Stage 5: live manifest + import tags --------------------
        stage("re-read live PLC manifest before importing tags")
        manifest2 = verify_plc_live("PLC-IMPORT")
        summary["plc_manifest_import"] = manifest2

        stage("bulk_upsert_equipment BatchPlant / BatchPlant.Mixer1")
        eq = mcp.call("bulk_upsert_equipment", {
            "project_name": PROJECT,
            "equipment": [
                {"name": "BatchPlant", "cluster": CLUSTER,
                 "comment": "MixerTankLive batch plant"},
                {"name": "BatchPlant.Mixer1", "cluster": CLUSTER,
                 "comment": "Batch chemical mixer reactor tank 1"},
            ],
        }, timeout_s=600)["data"]
        log(f"equipment result: {json.dumps(eq)[:1200]}")

        stage("bulk_upsert_variable_tags (5 PLC variables)")
        tags = []
        comments = {
            "Bool_AgitatorRun": "Agitator run status (MODNET coil 00001)",
            "Bool_HeaterOn": "Heater on status (MODNET coil 00002)",
            "Real_BatchTempC": "Batch temperature (MODNET 40011 float)",
            "Real_ViscosityCp": "Fluid viscosity (MODNET 40013 float)",
            "Real_TorqueNm": "Agitator shaft torque (MODNET 40015 float)",
        }
        for tag_name, tag_type, kind, addr, units, eng_full in PLC_MANIFEST:
            modbus_addr = f"0000{addr + 1}" if kind == "coil" else f"4{addr + 1:04d}"
            # coil 0 -> 00001, coil 1 -> 00002 ; reg 10 -> 40011, 12 -> 40013, 14 -> 40015
            if kind == "coil":
                modbus_addr = f"0000{addr + 1}"
            row = {
                "name": tag_name,
                "type": tag_type,
                "io_device": IO_DEVICE,
                "address": modbus_addr,
                "cluster": CLUSTER,
                "equipment": "BatchPlant.Mixer1",
                "comment": comments[tag_name],
            }
            if tag_type == "REAL":
                row.update({
                    "raw_zero": "0", "raw_full": eng_full,
                    "eng_zero": "0", "eng_full": eng_full,
                    "eng_units": units,
                })
            tags.append(row)
        log(f"tag rows: {json.dumps(tags)}")
        tag_result = mcp.call("bulk_upsert_variable_tags", {
            "project_name": PROJECT, "tags": tags,
        }, timeout_s=600)["data"]
        log(f"variable tags result: {json.dumps(tag_result)[:1500]}")
        queried = mcp.call("query_variable_tags", {"project_name": PROJECT})["data"]
        log(f"query_variable_tags: {json.dumps(queried)[:2500]}")

        stage("alarm category 60 + alarms + trends + Cicode")
        cat = mcp.call("upsert_alarm_categories", {
            "project_name": PROJECT,
            "categories": [{"name": "60", "comment": "MixerTankLive process alarms"}],
        }, timeout_s=600)["data"]
        log(f"alarm category result: {json.dumps(cat)[:1200]}")

        alarms = mcp.call("bulk_upsert_alarms", {
            "project_name": PROJECT,
            "alarms": [
                {"name": "Alm_AgitatorOff", "type": "digital",
                 "display_name": "Agitator Off", "cluster": CLUSTER, "category": "60",
                 "equipment": "BatchPlant.Mixer1",
                 "description": "Agitator stopped (Bool_AgitatorRun off)",
                 "var_a": "Bool_AgitatorRun", "comment": "Digital alarm on agitator coil"},
                {"name": "Alm_BatchTempHigh", "type": "analog",
                 "display_name": "Batch Temp High", "cluster": CLUSTER, "category": "60",
                 "equipment": "BatchPlant.Mixer1",
                 "var": "Real_BatchTempC", "high": "80", "high_high": "90",
                 "comment": "Analog high batch temperature alarm"},
                {"name": "Alm_TorqueHigh", "type": "advanced",
                 "display_name": "Torque High", "cluster": CLUSTER, "category": "60",
                 "equipment": "BatchPlant.Mixer1",
                 "description": "Agitator torque above 40 Nm",
                 "expr": "Real_TorqueNm > 40", "comment": "Advanced torque alarm"},
            ],
        }, timeout_s=600)["data"]
        log(f"alarms result: {json.dumps(alarms)[:1500]}")

        trends = mcp.call("bulk_upsert_trends", {
            "project_name": PROJECT,
            "trends": [
                {"name": "Tr_BatchTempC", "cluster": CLUSTER, "expr": "Real_BatchTempC",
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "degC", "eng_zero": "0", "eng_full": "100",
                 "equipment": "BatchPlant.Mixer1", "comment": "Batch temperature trend"},
                {"name": "Tr_TorqueNm", "cluster": CLUSTER, "expr": "Real_TorqueNm",
                 "sample_period": "00:00:02", "period": "24:00:00",
                 "eng_units": "Nm", "eng_zero": "0", "eng_full": "60",
                 "equipment": "BatchPlant.Mixer1", "comment": "Agitator torque trend"},
            ],
        }, timeout_s=600)["data"]
        log(f"trends result: {json.dumps(trends)[:1500]}")

        cicode = mcp.call("write_cicode_file", {
            "project_name": PROJECT, "filename": "MixerHelpers.ci",
            "content": CICODE_CONTENT, "overwrite": True,
        }, timeout_s=600)["data"]
        log(f"cicode result: {json.dumps(cicode)[:1200]}")

        # ---- Stage 6: pack -------------------------------------------
        stage("pack_project")
        before_builder = set(citect_processes())
        packed = mcp.call("pack_project", {"project_name": PROJECT}, timeout_s=900)["data"]
        log(f"pack result: {json.dumps(packed)[:1500]}")
        summary["pack"] = packed
        builder_pids_caused |= (set(citect_processes()) - before_builder)

        # ---- Stage 7: graphics ---------------------------------------
        def call_gfx(tool, arguments, timeout_s=900, retry_timeout=False):
            """Graphics call with cold-start re-verify retries.

            builder_project_mismatch means the attach was refused before
            anything ran (safe to retry for every tool). Timeouts are
            retried only for read-only/idempotent tools (inspect,
            preview, compile); mutates retry on mismatch only.
            """
            for attempt in range(3):
                try:
                    return mcp.call(tool, arguments, timeout_s=timeout_s)
                except McpToolError as exc:
                    code = exc.envelope.get("error", {}).get("code", "")
                    details = exc.envelope.get("error", {}).get("details") or {}
                    if (tool == "mutate_graphics_page" and attempt < 2
                            and details.get("bytes_restored") is True):
                        # Server rolled the page back to its pre-batch
                        # snapshot bytes: re-applying the same batch is
                        # safe (the dialog watcher now handles the
                        # mid-save dialog that caused the timeout).
                        log(f"call_gfx {tool}: mutate rolled back to snapshot; "
                            f"clearing dialogs and re-applying batch")
                        dismiss_until_quiet(max_s=15)
                        time.sleep(2)
                        continue
                    if code == "builder_modal_dialog" and attempt < 2:
                        log(f"call_gfx {tool}: dismissing blocking dialogs, then retrying")
                        dismiss_until_quiet(max_s=20)
                        time.sleep(2)
                        continue
                    retriable = (code == "builder_project_mismatch"
                                 or (retry_timeout and ("timed out" in str(exc).lower()
                                                        or code == "internal_error")))
                    if not retriable or attempt == 2:
                        raise
                    log(f"call_gfx {tool} attempt {attempt + 1} [{code}] failed; "
                        f"sleeping 5s and re-verifying Builder session")
                    time.sleep(5)
            raise RuntimeError("unreachable")

        stage("list_graphics_library")
        lib = mcp.call("list_graphics_library", {
            "project_name": PROJECT, "limit": 5000, "offset": 0,
        }, timeout_s=600)["data"]
        entries = lib.get("entries", []) if isinstance(lib, dict) else []
        log(f"library total={lib.get('total_count')} kinds={lib.get('kind_counts')} chain={lib.get('chain_projects')}")
        summary["library_kind_counts"] = lib.get("kind_counts")
        templates = [e for e in entries if e.get("kind") == "template"]
        log(f"templates ({len(templates)}): {[e.get('name') for e in templates][:20]}")
        summary["templates"] = [e.get("name") for e in templates]
        genie_cands = find_genie_candidate(entries, prefer_genies=True)
        symbol_cands = find_genie_candidate(entries, prefer_genies=False)
        log(f"genie candidates: {[(s, e.get('genie_name') or e.get('name'), e.get('kind')) for s, e, _ in genie_cands[:10]]}")
        log(f"symbol candidates: {[(s, e.get('symbol_name') or e.get('name')) for s, e, _ in symbol_cands[:10]]}")
        summary["genie_candidates"] = [
            {"score": s, "name": g, "kind": e.get("kind"), "library": library_stem(e), "file_name": e.get("file_name")}
            for s, e, g in genie_cands[:10]]

        stage("create_graphics_page MixerOverview")
        # Template discovery is generic: the library listing above is the
        # source of truth. '<style>' form (a .ctt stem) lets the bridge
        # pick the style's default template (HD1080 titlebar page).
        template_name = None
        for e in templates:
            nm = (e.get("name") or "")
            if "tab_style" in nm.lower():
                template_name = os.path.splitext(os.path.basename(nm))[0]
                break
        if template_name is None and templates:
            nm = templates[0].get("name") or ""
            template_name = os.path.splitext(os.path.basename(nm))[0]
        create_args = {"project_name": PROJECT, "page_name": PAGE, "overwrite": True}
        if template_name:
            create_args["template_name"] = template_name
        log(f"create_graphics_page args: {create_args}")
        # Warm-up compile: cold-starting the Builder inside
        # create_graphics_page's 30 s op races ProjectSelected settling
        # (mismatch ''), and a cold-open info dialog ("Get Fields Info")
        # then blocks every later call. compile_project uses a 300 s
        # bridge timeout and selects the Project, so run it first as a
        # warm-up (the verdict compile still runs at the end). Modal
        # info dialogs in our own Builder PIDs are dismissed via
        # Win32 OK clicks between attempts.
        log("warm-up compile (Builder launch + project select)...")
        warm_summary = None
        for warm_attempt in range(1, 4):
            try:
                warm_data = mcp.call("compile_project", {
                    "project_name": PROJECT, "pack_first": False,
                }, timeout_s=900)["data"]
                warm_summary = {"attempt": warm_attempt, "success": warm_data.get("success"),
                                "diagnostics": warm_data.get("diagnostics")}
                log(f"warm-up compile attempt {warm_attempt} attached OK: {json.dumps(warm_data)[:300]}")
                break
            except McpToolError as exc:
                code = exc.envelope.get("error", {}).get("code", "")
                log(f"warm-up compile attempt {warm_attempt} failed [{code}]: {str(exc)[:300]}")
                if code == "builder_modal_dialog":
                    dismiss_until_quiet(max_s=20)
                    time.sleep(2)
                else:
                    time.sleep(5)
        summary["warmup_compile"] = warm_summary
        builder_pids_caused |= (set(citect_processes()) - before_builder)
        if warm_summary is None:
            log("WARNING: warm-up compile never attached; create retries remain as fallback")

        created_page = None
        # The Builder bridge applies fixed operation timeouts and
        # deliberately leaves the session unverified on timeout or
        # cold-start project mismatch ("the next call re-verifies").
        # Retry the (overwrite=true, idempotent) create on those two
        # transient cold-start failures. A pre-existing page from an
        # earlier run must NEVER be mistaken for success: recovery via
        # list_graphics_pages is accepted only on a pure timeout when
        # the page did not exist before these attempts.
        pre_pages = mcp.call("list_graphics_pages", {
            "project_name": PROJECT, "limit": 500})["data"]
        pre_existed = any(str(p.get("name", "")).lower() == PAGE.lower()
                          and (p.get("has_file") or p.get("has_pages_row"))
                          for p in pre_pages.get("pages", []))
        log(f"MixerOverview pre-existed before create attempts: {pre_existed}")
        # Existing-page fast path (idempotent reruns): if the page from
        # a previous run already contains the full operator screen
        # (title, both toggle buttons with touch Cicode, all three live
        # readouts), verify it by inspection and skip the flaky
        # cold-start PageNew rebuild entirely. Fresh projects (no page)
        # always take the full create path below.
        page_ready = False
        existing_objs = None
        if pre_existed:
            try:
                insp_existing = call_gfx("inspect_graphics_page", {
                    "project_name": PROJECT, "page_name": PAGE},
                    timeout_s=900, retry_timeout=True)["data"]
                existing_objs = insp_existing.get("objects", []) if isinstance(insp_existing, dict) else []
            except Exception as exc:
                log(f"existing-page inspect failed (will rebuild): {exc}")
                existing_objs = None
            if existing_objs:
                texts = " ".join(str(o.get("text") or (o.get("button") or {}).get("text") or "")
                                 for o in existing_objs)
                displays = " ".join(str(v) for o in existing_objs
                                     for v in ((o.get("display_value") or {}).get("values") or []))
                touches = " ".join(str((o.get("touch") or {}).get("expression") or "")
                                   for o in existing_objs)
                complete = ("Batch Mixer Station 1" in texts
                            and "Toggle Agitator" in texts and "Toggle Heater" in texts
                            and "Bool_AgitatorRun" in touches and "Bool_HeaterOn" in touches
                            and "Real_BatchTempC" in displays
                            and "Real_ViscosityCp" in displays
                            and "Real_TorqueNm" in displays)
                log(f"existing MixerOverview completeness check: complete={complete} "
                    f"(objects={len(existing_objs)})")
                if complete:
                    page_ready = True
                    created_page = {"skipped_existing_complete": True}
        summary["page_ready_existing"] = page_ready
        # Shell reuse: a pre-existing page that is NOT complete (e.g.
        # blanked by an earlier timed-out overwrite) is rebuilt by
        # mutating onto the existing shell instead of PageNew. PageNew
        # with a template hangs in the 30 s bridge op whenever the
        # cold Builder pops its sequential init dialogs, while mutate
        # on the warm verified session works (and the Builder's native
        # save recreates page-object indexes such as PGBUTTON.NDX).
        shell_reuse = bool(pre_existed and not page_ready)
        if shell_reuse:
            log("reusing existing MixerOverview shell: skipping PageNew, "
                "mutate will (re)build the objects")
            created_page = {"reused_existing_shell": True}
        summary["shell_reuse"] = shell_reuse
        for attempt in ([] if (page_ready or shell_reuse) else range(1, 7)):
            try:
                created_page = mcp.call("create_graphics_page", create_args, timeout_s=900)["data"]
                break
            except McpToolError as exc:
                msg = str(exc)
                code = exc.envelope.get("error", {}).get("code", "")
                retriable = (code == "builder_project_mismatch"
                             or "timed out" in msg.lower()
                             or code in ("internal_error", "builder_modal_dialog"))
                log(f"create attempt {attempt} failed [{code}]: {msg[:250]}")
                if not pre_existed and "timed out" in msg.lower():
                    pages_now = mcp.call("list_graphics_pages", {
                        "project_name": PROJECT, "limit": 500})["data"]
                    found = [p for p in pages_now.get("pages", [])
                             if str(p.get("name", "")).lower() == PAGE.lower()
                             and (p.get("has_file") or p.get("has_pages_row"))]
                    if found:
                        created_page = {"recovered_after_timeout": True, "page": found[0],
                                        "attempt": attempt}
                        log(f"page persisted despite timeout on attempt {attempt}; continuing")
                        break
                if attempt == 6 or not retriable:
                    raise
                if code == "builder_modal_dialog":
                    dismiss_until_quiet(max_s=25)
                    time.sleep(2)
                else:
                    # A dialog may also have appeared mid-operation
                    # (30 s timeout); clear any chain before retrying.
                    dismiss_until_quiet(max_s=15)
                    time.sleep(3)
        log(f"create_graphics_page result: {json.dumps(created_page)[:2000]}")
        summary["create_page"] = created_page
        builder_pids_caused |= (set(citect_processes()) - before_builder)

        stage("inspect template page to choose a clean layout band")
        if (page_ready or shell_reuse) and existing_objs is not None:
            objs0 = existing_objs
            log(f"reusing existing-page inspection ({len(objs0)} objects)")
        else:
            insp0 = call_gfx("inspect_graphics_page", {
                "project_name": PROJECT, "page_name": PAGE},
                timeout_s=900, retry_timeout=True)["data"]
            objs0 = insp0.get("objects", []) if isinstance(insp0, dict) else []
        log(f"template page objects: {len(objs0)}")
        for o in objs0:
            log(f"  template object an={o.get('an') or o.get('animation_number')} type={o.get('object_type')} "
                f"class={o.get('class')} x={o.get('x')} y={o.get('y')} w={o.get('width')} h={o.get('height')} "
                f"text={str(o.get('text'))[:60]!r}")

        def num(v, default=0.0):
            try:
                return float(v)
            except (TypeError, ValueError):
                return default

        top_band_bottom = 150.0
        for o in objs0:
            oy = num(o.get("y")); oh = num(o.get("height"))
            if oy < 250 and oy + oh > top_band_bottom:
                top_band_bottom = oy + oh
        content_top = int(min(320, max(170, top_band_bottom + 20)))
        bottom_limit = 1060
        for o in objs0:
            oy = num(o.get("y"))
            if oy >= 900:
                bottom_limit = min(bottom_limit, int(oy))
        log(f"layout: content_top={content_top} bottom_limit={bottom_limit}")

        stage("mutate_graphics_page: build operator screen")
        title = "Batch Mixer Station 1 - Modbus TCP PLC (127.0.0.1:1506)"
        cy = content_top
        panel_y = cy + 80
        panel_h = max(380, bottom_limit - panel_y - 70)
        ops = []
        returned = {}

        def prim(ptype, x, y, w=None, h=None, text=None):
            op = {"kind": "place_primitive", "primitive_type": ptype, "x": int(x), "y": int(y)}
            if w is not None:
                op["width"] = int(w)
            if h is not None:
                op["height"] = int(h)
            if text is not None:
                op["text"] = text
            ops.append(op)
            return len(ops) - 1

        # Title + panels
        prim("text", 40, cy, 1500, 55, title)
        prim("rectangle", 40, panel_y, 880, panel_h)
        prim("rectangle", 960, panel_y, 920, panel_h)
        # Controls (left panel)
        row = panel_y + 20
        prim("text", 70, row, 500, 40, "OPERATOR CONTROLS")
        row += 70
        prim("text", 70, row, 300, 40, "Agitator")
        prim("number_display", 380, row, 180, 45, "Bool_AgitatorRun")
        prim("text", 570, row, 200, 40, "(1 = ON)")
        row += 70
        idx_btn_agit = prim("button", 70, row, 380, 60, "Toggle Agitator")
        row += 90
        prim("text", 70, row, 300, 40, "Heater")
        prim("number_display", 380, row, 180, 45, "Bool_HeaterOn")
        prim("text", 570, row, 200, 40, "(1 = ON)")
        row += 70
        idx_btn_heat = prim("button", 70, row, 380, 60, "Toggle Heater")
        # Readouts (right panel)
        rrow = panel_y + 20
        prim("text", 990, rrow, 600, 40, "LIVE PROCESS READOUTS")
        rrow += 70
        readouts = [
            ("Batch Temp", "Real_BatchTempC", "degC"),
            ("Viscosity", "Real_ViscosityCp", "cP"),
            ("Torque", "Real_TorqueNm", "Nm"),
        ]
        for label, tag, units in readouts:
            prim("text", 990, rrow, 320, 45, label)
            prim("number_display", 1330, rrow, 220, 50, tag)
            prim("text", 1570, rrow, 200, 45, units)
            rrow += 80
        # Footer
        prim("text", 40, panel_y + panel_h + 15, 1500, 40,
             "MixerPLC - MODNET - Cluster1 - BatchPlant.Mixer1")

        if page_ready:
            log("existing page already complete: skipping primitive rebuild mutate")
            mutate1 = {"data": {"applied": []}, "warnings": []}
        else:
            mutate1 = call_gfx("mutate_graphics_page", {
                "project_name": PROJECT, "page_name": PAGE, "operations": ops,
            }, timeout_s=900)
        log(f"mutate primitives result: {json.dumps(mutate1['data'])[:3000]}")
        applied = (mutate1["data"].get("applied") or mutate1["data"].get("applied_operations")
                   or mutate1["data"].get("operations") or [])
        summary["mutate_primitives"] = mutate1["data"]
        # Map placement order -> ANs (applied ops echo indexes/ANs best-effort)
        an_by_index = {}
        for item in (applied if isinstance(applied, list) else []):
            if isinstance(item, dict):
                idx = item.get("index", item.get("operation_index"))
                an = item.get("an", item.get("animation_number"))
                if idx is not None and an is not None:
                    an_by_index[int(idx)] = an
        log(f"AN map by op index: {an_by_index}")
        summary["an_by_index"] = {str(k): v for k, v in an_by_index.items()}

        # Button touch wiring (separate batch; needs ANs from batch 1)
        touch_ops = []
        if idx_btn_agit in an_by_index:
            touch_ops.append({"kind": "set_properties", "an": an_by_index[idx_btn_agit],
                              "properties": {"touch_cicode": "Bool_AgitatorRun = NOT Bool_AgitatorRun"}})
        if idx_btn_heat in an_by_index:
            touch_ops.append({"kind": "set_properties", "an": an_by_index[idx_btn_heat],
                              "properties": {"touch_cicode": "Bool_HeaterOn = NOT Bool_HeaterOn"}})
        if touch_ops:
            stage("mutate_graphics_page: button touch Cicode")
            touch_res = call_gfx("mutate_graphics_page", {
                "project_name": PROJECT, "page_name": PAGE, "operations": touch_ops,
            }, timeout_s=900)
            log(f"touch wiring result: {json.dumps(touch_res['data'])[:2000]}")
            summary["mutate_touch"] = touch_res["data"]
        else:
            log("WARNING: could not map button ANs; touch wiring skipped (inspect will show the truth)")

        builder_pids_caused |= (set(citect_processes()) - before_builder)

        # Real Genie / Symbol placement (best-effort, separate batches).
        # Genuine discovery: list_graphics_library returns library FILES
        # (.ctl/.ctm), not the Genie objects inside them. Real Genie
        # identities (library + name) are discovered by inspecting
        # existing chain pages (list_graphics_pages + inspect_graphics_
        # page report genie_library/genie_name for placed Genies), plus
        # any Genies the template itself placed (objs0 above).
        template_genies = []
        seen_genies = set()

        def _collect_genies(objects, source_label):
            for o in objects or []:
                glib = o.get("genie_library"); gname0 = o.get("genie_name")
                if glib and gname0 and (glib, gname0) not in seen_genies:
                    seen_genies.add((glib, gname0))
                    score0 = sum(1 for kw in KEYWORDS if kw in str(gname0).lower())
                    template_genies.append({
                        "library_name": glib, "genie_name": gname0,
                        "genie_kind": o.get("genie_kind"), "score": score0,
                        "discovered_via": source_label})

        _collect_genies(objs0, "template_page")
        # Bounded inspect_genie probes (read-only library-property probe;
        # navigates no pages, so the verified Builder session stays put).
        # NOTE: inspecting other chain pages was tried first and wedges
        # the Builder session (EnumeratePageObjects 30 s timeouts), so
        # discovery is deliberately limited to these quick probes.
        probe_plan = [
            ("global", ["Tank", "Motor", "Pump", "Agitator", "Mixer", "Indicator",
                        "Valve", "Lamp", "Gauge", "Level", "Fan", "Switch"]),
            ("tab_base", ["Tank", "Motor", "Pump", "Indicator"]),
            ("Progress", ["Progress"]),
        ]
        probes = 0
        probe_hit = None
        for lib_name, names in probe_plan:
            if probe_hit:
                break
            for probe_name in names:
                if probes >= 20:
                    break
                probes += 1
                try:
                    info = mcp.call("inspect_genie", {
                        "project_name": PROJECT, "genie_name": probe_name,
                        "library_name": lib_name}, timeout_s=300)["data"]
                except McpToolError as exc:
                    if "not found" in str(exc).lower():
                        continue
                    log(f"genie probe {lib_name}/{probe_name} stopped: {exc}")
                    probe_hit = None
                    break
                except Exception as exc:
                    log(f"genie probe {lib_name}/{probe_name} errored: {exc}")
                    continue
                log(f"genie probe HIT {lib_name}/{probe_name}: {json.dumps(info)[:1500]}")
                resolved_lib = info.get("library_name") or info.get("library") or lib_name
                resolved_name = info.get("genie_name") or probe_name
                if (resolved_lib, resolved_name) not in seen_genies:
                    seen_genies.add((resolved_lib, resolved_name))
                    template_genies.append({
                        "library_name": resolved_lib, "genie_name": resolved_name,
                        "genie_kind": info.get("kind"),
                        "score": sum(1 for kw in KEYWORDS if kw in resolved_name.lower()),
                        "discovered_via": f"inspect_genie:{lib_name}/{probe_name}",
                        "parameters": info.get("parameters", [])})
                probe_hit = (resolved_lib, resolved_name)
                break
            if probes >= 20:
                break
        log(f"genie probes attempted: {probes}, hit: {probe_hit}")
        template_genies.sort(key=lambda c: -c["score"])
        log(f"genies discovered: {template_genies}")
        summary["template_genies"] = template_genies

        genie_placed = None
        gx, gy = 1560, panel_y + panel_h - 240
        if gx < 960:
            gx = 1000
        for cand in template_genies[:5]:
            gname = cand["genie_name"]; lib_name = cand["library_name"]
            kind0 = str(cand.get("genie_kind") or "")
            if "super" in kind0.lower():
                log(f"skipping Super Genie {gname!r} (placement rejected by tool)")
                continue
            try:
                log(f"Trying genie {gname!r} from library {lib_name!r} (score {cand['score']})")
                params = cand.get("parameters")
                if params is None:
                    info = mcp.call("inspect_genie", {
                        "project_name": PROJECT, "genie_name": gname, "library_name": lib_name,
                    }, timeout_s=600)["data"]
                    log(f"inspect_genie {gname}: {json.dumps(info)[:2000]}")
                    params = info.get("parameters", []) if isinstance(info, dict) else []
                subs = build_substitutions(params, "Real_BatchTempC")
                log(f"genie substitutions for {gname}: {subs}")
                gop = {"kind": "place_genie", "library_name": lib_name, "genie_name": gname,
                       "x": int(gx), "y": int(gy), "substitutions": subs}
                gres = mcp.call("mutate_graphics_page", {
                    "project_name": PROJECT, "page_name": PAGE, "operations": [gop],
                }, timeout_s=900)
                genie_placed = {"genie_name": gname, "library_name": lib_name, "result": gres["data"]}
                log(f"GENIE PLACED {gname}: {json.dumps(gres['data'])[:1500]}")
                break
            except Exception as exc:  # try next candidate; primitives already safe
                log(f"genie candidate {gname!r} failed: {exc}")
                continue
        if not genie_placed:
            for score, entry, sname in symbol_cands[:5]:
                lib_name = library_stem(entry)
                try:
                    log(f"Trying symbol {sname!r} from library {lib_name!r} (score {score})")
                    sop = {"kind": "place_symbol", "library_name": lib_name, "symbol_name": sname,
                           "x": int(gx), "y": int(gy)}
                    sres = mcp.call("mutate_graphics_page", {
                        "project_name": PROJECT, "page_name": PAGE, "operations": [sop],
                    }, timeout_s=900)
                    genie_placed = {"symbol_name": sname, "library_name": lib_name, "result": sres["data"]}
                    log(f"SYMBOL PLACED {sname}: {json.dumps(sres['data'])[:1500]}")
                    break
                except Exception as exc:
                    log(f"symbol candidate {sname!r} failed: {exc}")
                    continue
        summary["genie_placed"] = genie_placed
        if genie_placed:
            log(f"placed library object: {json.dumps(genie_placed)[:1000]}")
        else:
            log("WARNING: no suitable Genie/Symbol could be placed from the library "
                f"(template itself placed {len(template_genies)} genie(s): {template_genies})")
        builder_pids_caused |= (set(citect_processes()) - before_builder)

        stage("inspect_graphics_page MixerOverview (final)")
        insp = call_gfx("inspect_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE},
            timeout_s=900, retry_timeout=True)["data"]
        with open(os.path.join(LOG_DIR, "graphics_inspect.json"), "w", encoding="utf-8") as f:
            json.dump(insp, f, indent=2)
        objs = insp.get("objects", []) if isinstance(insp, dict) else []
        summary["inspect_object_count"] = len(objs)
        summary["inspect_page"] = {k: insp.get(k) for k in
                                   ("page_name", "name", "source_project", "has_file", "has_pages_row", "template", "title")
                                   if isinstance(insp, dict)}
        for o in objs:
            log(f"  object an={o.get('an') or o.get('animation_number')} type={o.get('object_type')} "
                f"class={o.get('class')} x={o.get('x')} y={o.get('y')} w={o.get('width')} h={o.get('height')} "
                f"text={str(o.get('text'))[:70]!r} genie={o.get('genie_library')}/{o.get('genie_name')} "
                f"display={o.get('display_value')} touch={o.get('touch')}")
        builder_pids_caused |= (set(citect_processes()) - before_builder)

        stage("preview_graphics_page MixerOverview (full)")
        prev = call_gfx("preview_graphics_page", {
            "project_name": PROJECT, "page_name": PAGE, "mode": "full",
        }, timeout_s=900, retry_timeout=True)
        pdata = prev["data"] or {}
        log(f"preview data: {json.dumps(pdata)[:1500]}")
        image_block = prev.get("image")
        if not image_block:
            fail("preview_graphics_page returned no MCP image content block")
        b64 = image_block.get("data", "")
        png_bytes = base64.b64decode(b64)
        with open(PREVIEW_PNG, "wb") as f:
            f.write(png_bytes)
        w, h, nbytes = png_dimensions(PREVIEW_PNG)
        log(f"saved preview PNG: {PREVIEW_PNG} {w}x{h} {nbytes} bytes capture_source={pdata.get('capture_source')}")
        summary["preview"] = {"path": PREVIEW_PNG, "width": w, "height": h, "bytes": nbytes,
                              "capture_source": pdata.get("capture_source"),
                              "reported_width": pdata.get("width"), "reported_height": pdata.get("height")}

        # ---- Stage 8: compile -----------------------------------------
        stage("compile_project MixerTankLive")
        builder_pids_caused |= (set(citect_processes()) - before_builder)
        comp = call_gfx("compile_project", {
            "project_name": PROJECT, "pack_first": False,
        }, timeout_s=1200, retry_timeout=True)["data"]
        log(f"compile result: {json.dumps(comp)[:4000]}")
        summary["compile"] = comp
        success = comp.get("success") if isinstance(comp, dict) else None
        diags = comp.get("diagnostics", []) if isinstance(comp, dict) else []
        bad = [d for d in diags if str(d.get("severity", "")).upper() in ("ERROR", "FATAL")]
        log(f"compile success={success} diagnostics={len(diags)} ERROR/FATAL={len(bad)}")
        if success is not True or bad:
            fail(f"compile did not succeed cleanly: success={success} "
                 f"ERROR/FATAL diagnostics={json.dumps(bad)[:3000]} raw_text={str(comp.get('raw_text'))[:3000]}")
        summary["compile_verdict"] = {"success": True, "error_fatal_count": 0,
                                      "diagnostic_count": len(diags)}
        builder_pids_caused |= (set(citect_processes()) - before_builder)
        summary["builder_pids_caused"] = sorted(builder_pids_caused)
        log("ALL STAGES PASSED")
        return summary

    finally:
        # ---- Stage 9: clean teardown ---------------------------------
        log("=== STAGE: teardown ===")
        if mcp is not None:
            code = mcp.close()
            exit_code_holder["mcp_exit"] = code
            log(f"MCP server exit code: {code}")
            summary["mcp_exit_code"] = code
        # Close only Builder/Studio PIDs that appeared during this run.
        now_procs = citect_processes()
        caused = {pid: nm for pid, nm in now_procs.items()
                  if pid in builder_pids_caused or pid not in pre_existing}
        log(f"Citect processes to close (caused by this run): {caused or 'none'}")
        if caused:
            graceful_close_window_pids(list(caused))
            if not wait_processes_gone(list(caused), 25):
                still = {pid: citect_processes().get(pid) for pid in caused
                         if pid in citect_processes()}
                log(f"graceful close did not finish for {still}; terminating those PIDs only")
                for pid in still:
                    subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"],
                                   capture_output=True, timeout=30)
                wait_processes_gone(list(caused), 15)
        remaining = citect_processes()
        log(f"Citect processes after teardown: {remaining or 'none'}")
        summary["citect_after_teardown"] = remaining
        if watcher_stop is not None:
            watcher_stop.set()
            log("background Builder dialog watcher stopped")
        # Stop our simulator (our Popen handle only).
        if plc.poll() is None:
            plc.terminate()
            try:
                plc.wait(timeout=15)
                log(f"plc_simulator exit code: {plc.returncode}")
            except subprocess.TimeoutExpired:
                plc.kill()
                plc.wait(timeout=15)
                log("plc_simulator force-killed after timeout")
        try:
            plc_log.close()
        except Exception:
            pass
        with open(os.path.join(LOG_DIR, "drive_summary.json"), "w", encoding="utf-8") as f:
            json.dump(summary, f, indent=2, default=str)


if __name__ == "__main__":
    try:
        result = main()
    except Exception as exc:
        log(f"DRIVER FAILED: {exc}")
        sys.exit(1)
    log("DRIVER PASS")
    sys.exit(0)
