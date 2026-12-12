"""Workstream 2 live verification: Genie lane + Citect Runtime polling.

Self-contained. Every Citect project construction action goes through MCP
tools/call frames to the built Debug x86 server exe (minimal stdio
JSON-RPC client copied from drive_valve_mcp.py's pattern). The ONLY
non-MCP actions, all disclosed in the result JSON / README:

  * simulator process management (kill verified PID 876 / start detached /
    raw Modbus TCP checks incl. FC5 validation) -- harness, not Citect;
  * a Debug x86 rebuild is NOT done here (done once by the operator);
  * closing THIS script's own Studio/Builder lane processes if (and only
    if) compile fails F4019 (graceful CloseMainWindow, verified PIDs),
    then pack_project via MCP + relaunch via inspect_graphics_page;
  * closing this script's own Builder lane at end of Task A;
  * Task B runtime launch (Citect32.exe with the documented -i"<ini>"
    form as a raw command line; no project switch exists in install
    evidence. Live finding: both plain and -i forms delegate to
    RuntimeManager, which refuses Failed_NoProjectSelected -- see
    README), window-title /
    child-text enumeration of the runtime windows this script launched,
    and PowerShell System.Drawing screenshots of the runtime window rect.

No direct .dbf edits, no COM scripting from this file, no Studio wizard.
Runtime + simulator are left RUNNING at the end (user watches).
"""

import base64
import ctypes
import ctypes.wintypes as w
import json
import os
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
SIMULATOR = HERE / "plc_simulator.py"
SIM_LOG = HERE / "plc-genie-stdout.log"
SERVER_STDERR = HERE / "genie-server-stderr.log"
PREVIEW_PATH = HERE / "preview_genie.bmp"
RESULT_PATH = HERE / "genie-runtime-result.json"
SHOT_OPEN = HERE / "runtime_open.png"
SHOT_CLOSED = HERE / "runtime_closed.png"

PROJECT = "ValveDemoLive"
PAGE = "ValveGenieTest"
PAGE_OLD = "ValveDemo"

RESULT = {"non_mcp_actions": [], "steps": []}
SCRIPT_START = time.time()


def note_non_mcp(text):
    RESULT["non_mcp_actions"].append(text)
    print(f"[non-MCP] {text}", flush=True)


def log_step(step, ok, extra=None):
    entry = {"step": step, "ok": ok}
    if extra:
        entry.update(extra)
    RESULT["steps"].append(entry)
    print(f"[{step}] ok={ok} {json.dumps(extra, default=str)[:1500] if extra else ''}", flush=True)
    return entry


def short(obj, limit=1200):
    t = json.dumps(obj, default=str)
    return t if len(t) <= limit else t[:limit] + "...<truncated>"


# --------------------------------------------------------------------------
# Minimal MCP client (pattern copied from drive_valve_mcp.py)
# --------------------------------------------------------------------------
class McpClient:
    def __init__(self, exe, stderr_path):
        self._stderr_file = open(stderr_path, "wb")
        self._proc = subprocess.Popen(
            [str(exe)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=self._stderr_file)
        self._next_id = 0
        self._lines = []
        self._reader = threading.Thread(target=self._drain, daemon=True)
        self._reader.start()
        self.notifications = 0

    def _drain(self):
        for raw in self._proc.stdout:
            line = raw.decode("utf-8", errors="replace").rstrip("\r\n")
            if line.strip():
                self._lines.append(line)
        self._lines.append(None)

    def _send(self, payload):
        self._proc.stdin.write((json.dumps(payload) + "\n").encode("utf-8"))
        self._proc.stdin.flush()

    def request(self, method, params, timeout=600):
        self._next_id += 1
        req_id = self._next_id
        self._send({"jsonrpc": "2.0", "id": req_id, "method": method, "params": params})
        deadline = time.time() + timeout
        consumed = 0
        while time.time() < deadline:
            while consumed < len(self._lines):
                line = self._lines[consumed]
                consumed += 1
                if line is None:
                    raise RuntimeError(f"server stdout closed awaiting {method} id={req_id}")
                try:
                    msg = json.loads(line)
                except json.JSONDecodeError:
                    continue
                if msg.get("id") == req_id:
                    return msg
                self.notifications += 1
            time.sleep(0.05)
        raise TimeoutError(f"MCP {method} id={req_id} timed out after {timeout}s")

    def initialize(self):
        r = self.request("initialize", {
            "protocolVersion": "2024-11-05", "capabilities": {},
            "clientInfo": {"name": "GenieRuntimeProbe", "version": "1.0"}}, timeout=120)
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return r

    def close(self):
        try:
            if self._proc.stdin:
                self._proc.stdin.close()
        except Exception:
            pass
        try:
            rc = self._proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            self._proc.kill()
            rc = self._proc.wait(timeout=10)
            print("[server] stdin close failed; killed", flush=True)
        self._stderr_file.close()
        return rc


def call_tool(client, name, arguments, timeout=600):
    resp = client.request("tools/call", {"name": name, "arguments": arguments}, timeout=timeout)
    if "error" in resp:
        return {"ok": False, "error": {"code": "jsonrpc_error", "message": str(resp["error"]),
                                        "details": resp.get("error")}}, resp.get("result") or {}
    result = resp.get("result") or {}
    text = ""
    for block in result.get("content") or []:
        if block.get("type") == "text":
            text = block.get("text") or ""
            break
    try:
        envelope = json.loads(text) if text else {"ok": False, "error": {"code": "empty", "message": "no text block"}}
    except json.JSONDecodeError as exc:
        envelope = {"ok": False, "error": {"code": "envelope_parse_failed", "message": str(exc), "details": text[:500]}}
    return envelope, result


def env_error(env):
    err = env.get("error") or {}
    return {"code": err.get("code"), "message": err.get("message"), "details": err.get("details")}


# --------------------------------------------------------------------------
# Process helpers (non-MCP, disclosed)
# --------------------------------------------------------------------------
def ps_processes(names=None, pid=None):
    filt = f"ProcessId={pid}" if pid else " OR ".join(f"Name='{n}'" for n in (names or []))
    script = (f"Get-CimInstance Win32_Process -Filter \"{filt}\" | "
              "Select-Object ProcessId,ParentProcessId,Name,CommandLine,CreationDate | ConvertTo-Json -Compress")
    out = subprocess.run(["powershell", "-NoProfile", "-Command", script],
                         capture_output=True, text=True, timeout=120)
    if not out.stdout.strip():
        return []
    data = json.loads(out.stdout)
    return data if isinstance(data, list) else [data]


def close_own_lane(reason):
    """Gracefully close Studio/Builder processes launched by THIS script
    (creation >= script start; at start none were running). Escalates to
    TerminateProcess on those own PIDs only if graceful fails."""
    note_non_mcp(f"close own Studio/Builder lane ({reason}): CloseMainWindow, escalate TerminateProcess on own PIDs only")
    procs = [p for p in ps_processes(["CitectIDE.exe", "CtDraw32.exe"])]
    own = []
    for p in procs:
        # CreationDate may be ISO or the /Date(<epoch-ms>)/ JSON form.
        created = None
        raw_date = str(p.get("CreationDate") or "")
        try:
            if raw_date.startswith("/Date("):
                created = int(raw_date[6:].split(")")[0].split("+")[0].split("-")[0]) / 1000.0
            else:
                from datetime import datetime
                created = datetime.fromisoformat(raw_date.replace("Z", "")).timestamp()
        except Exception:
            created = None
        is_own = created is None or created >= SCRIPT_START - 5
        own.append({**p, "own_by_creation": bool(is_own)})
    closed = []
    for p in own:
        if not p["own_by_creation"]:
            closed.append({"pid": p["ProcessId"], "name": p["Name"], "action": "SKIPPED-foreign-not-ours"})
            continue
        pid = int(p['ProcessId'])
        ps = (f"$p=Get-Process -Id {pid} -ErrorAction SilentlyContinue; "
              "if($p){ $ok=$p.CloseMainWindow(); Start-Sleep -Seconds 8; "
              f"$alive=[bool](Get-Process -Id {pid} -ErrorAction SilentlyContinue); "
              "[pscustomobject]@{close_sent=$ok; alive_after_8s=$alive} | ConvertTo-Json -Compress }")
        r = subprocess.run(["powershell", "-NoProfile", "-Command", ps],
                           capture_output=True, text=True, timeout=180)
        info = {}
        try:
            info = json.loads(r.stdout.strip().splitlines()[-1])
        except Exception:
            info = {"raw": r.stdout[-300:], "stderr": r.stderr[-300:]}
        if info.get("alive_after_8s"):
            subprocess.run(["powershell", "-NoProfile", "-Command",
                            f"Stop-Process -Id {p['ProcessId']} -Force -ErrorAction SilentlyContinue"],
                           capture_output=True, text=True, timeout=60)
            info["escalated"] = "Stop-Process -Force on own PID (graceful failed)"
            time.sleep(3)
        closed.append({"pid": p["ProcessId"], "name": p["Name"], "command_line": p.get("CommandLine"), **info})
    log_step("close_own_lane", True, {"reason": reason, "processes": own, "actions": closed})
    return closed


# --------------------------------------------------------------------------
# Raw Modbus client (non-MCP harness checks against the simulator)
# --------------------------------------------------------------------------
class RawModbus:
    def __init__(self):
        self.sock = socket.create_connection(("127.0.0.1", 1503), timeout=10)
        self.txn = 0

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass

    def _frame(self, pdu):
        self.txn += 1
        return struct.pack(">HHHB", self.txn, 0, len(pdu) + 1, 1) + pdu

    def _exchange(self, pdu):
        self.sock.sendall(self._frame(pdu))
        header = b""
        while len(header) < 7:
            chunk = self.sock.recv(7 - len(header))
            if not chunk:
                raise ConnectionError("simulator closed connection")
            header += chunk
        _txn, _proto, length = struct.unpack(">HHH", header[:6])
        rest = b""
        while len(rest) < length - 1:
            chunk = self.sock.recv(length - 1 - len(rest))
            if not chunk:
                raise ConnectionError("simulator closed mid-frame")
            rest += chunk
        return rest  # function byte + payload (or 0x80|fc, code)

    def read_coils(self, start, qty):
        r = self._exchange(bytes([0x01]) + struct.pack(">HH", start, qty))
        if r[0] & 0x80:
            return ("exception", r[0] & 0x7F, r[1])
        byte_count = r[1]
        bits = []
        for i in range(qty):
            bits.append(bool(r[2 + i // 8] >> (i % 8) & 1))
        return ("ok", bits)

    def read_holding(self, start, qty):
        r = self._exchange(bytes([0x03]) + struct.pack(">HH", start, qty))
        if r[0] & 0x80:
            return ("exception", r[0] & 0x7F, r[1])
        vals = [struct.unpack(">H", r[2 + 2 * i:4 + 2 * i])[0] for i in range(qty)]
        return ("ok", vals)

    def write_coil(self, addr, value):
        r = self._exchange(bytes([0x05]) + struct.pack(">HH", addr, value))
        if r[0] & 0x80:
            return ("exception", r[0] & 0x7F, r[1])
        _a, v = struct.unpack(">HH", r[1:5])
        return ("ok", _a, v)


def float_regs(reg_pair):
    return struct.unpack(">f", struct.pack(">HH", reg_pair[0], reg_pair[1]))[0]


def _kill_verified_simulator(pid, why):
    """Kill pid only if its command line verifies plc_simulator.py."""
    procs = ps_processes(pid=int(pid))
    for p in procs:
        cmd = str(p.get("CommandLine") or "")
        if "plc_simulator.py" in cmd.replace("/", "\\").lower():
            subprocess.run(["powershell", "-NoProfile", "-Command",
                            f"Stop-Process -Id {p['ProcessId']} -Force"], capture_output=True, text=True)
            time.sleep(1)
            return {"pid": p["ProcessId"], "command_line": cmd, "why": why, "action": "killed (verified simulator)"}
        return {"pid": p["ProcessId"], "command_line": cmd, "why": why,
                "action": "NOT KILLED (cmdline does not contain plc_simulator.py)"}
    return {"pid": int(pid), "why": why, "action": "no such process"}


def simulator_restart_and_checks():
    note_non_mcp("simulator restart: kill PID 876 if verified plc_simulator.py; on rerun also kill the verified "
                 "1503-listener simulator from the previous run of this script; start new plc_simulator.py "
                 "detached (auto mode); raw Modbus FC1/FC3 sampling + FC5 validation probes")
    before = ps_processes(pid=876)
    killed = _kill_verified_simulator(876, "original stale simulator") if before else None
    listen = subprocess.run(["powershell", "-NoProfile", "-Command",
                             "(Get-NetTCPConnection -LocalPort 1503 -State Listen -ErrorAction SilentlyContinue | "
                             "Select-Object -First 1 -ExpandProperty OwningProcess)"], capture_output=True, text=True)
    owner = listen.stdout.strip()
    owner_info = None
    owner_killed = None
    if owner:
        owner_info = ps_processes(pid=int(owner))
        # previous run of THIS script (its simulator); verified by cmdline inside helper
        owner_killed = _kill_verified_simulator(int(owner), "previous run of this script (1503 listener)")
    logfile = open(SIM_LOG, "ab")
    proc = subprocess.Popen([sys.executable, str(SIMULATOR)], stdout=logfile, stderr=subprocess.STDOUT,
                            cwd=str(HERE),
                            creationflags=getattr(subprocess, "DETACHED_PROCESS", 0) | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0),
                            close_fds=True)
    note_non_mcp(f"started simulator detached pid={proc.pid} log={SIM_LOG}")
    deadline = time.time() + 30
    raw = None
    while time.time() < deadline:
        try:
            raw = RawModbus()
            break
        except OSError:
            time.sleep(0.5)
    if raw is None:
        raise RuntimeError("simulator did not listen on 1503 within 30s")
    coils, temps, flows = [], [], []
    t_end = time.time() + 8
    while time.time() < t_end:
        c = raw.read_coils(1, 1)
        t = raw.read_holding(10, 2)
        f = raw.read_holding(12, 2)
        if c[0] == "ok":
            coils.append(c[1][0])
        if t[0] == "ok":
            temps.append(round(float_regs(t[1]), 4))
        if f[0] == "ok":
            flows.append(round(float_regs(f[1]), 4))
        time.sleep(0.5)
    fc5_bad = raw.write_coil(5, 0x1234)
    fc5_on = raw.write_coil(5, 0xFF00)
    coil5_after_on = raw.read_coils(5, 1)
    fc5_off = raw.write_coil(5, 0x0000)
    coil5_after_off = raw.read_coils(5, 1)
    valve_now = raw.read_coils(1, 1)
    raw.close()
    checks = {
        "pid876_before": before, "pid876_action": killed,
        "port1503_owner_before_start": owner_info, "port1503_owner_action": owner_killed,
        "new_simulator_pid": proc.pid,
        "coil1_samples": coils, "coil1_toggled": (True in coils and False in coils),
        "temp_samples_unique": sorted(set(temps)), "temp_varies": len(set(temps)) > 1,
        "flow_samples_unique": sorted(set(flows)), "flow_varies": len(set(flows)) > 1,
        "fc5_bad_value_0x1234_at_coil5": fc5_bad,
        "fc5_expectation": "exception fc=5 code=0x03",
        "fc5_good_on": fc5_on, "coil5_after_on": coil5_after_on,
        "fc5_good_off": fc5_off, "coil5_after_off": coil5_after_off,
        "coil1_at_end_of_checks": valve_now,
    }
    log_step("simulator_restart_and_raw_checks", True, checks)
    return proc.pid, checks


# --------------------------------------------------------------------------
# Task A: Genie via MCP
# --------------------------------------------------------------------------
def task_a(client):
    out = {}

    env, _ = call_tool(client, "diagnose_environment", {}, timeout=180)
    if env.get("ok"):
        d = env.get("data") or {}
        out["diagnose"] = {k: d.get(k) for k in ("citect_home", "user_root", "citect_version",
                                                  "studio_running", "graphics_builder_running", "studio_lockout_active")}
        out["diagnose"]["warnings"] = env.get("warnings")
    log_step("diagnose_environment", bool(env.get("ok")), out.get("diagnose") or env_error(env))

    env, _ = call_tool(client, "list_projects", {}, timeout=180)
    canonical = {}
    if env.get("ok"):
        for row in (env.get("data") or {}).get("projects") or []:
            if isinstance(row, dict):
                nm = row.get("name") or row.get("project_name")
                if nm:
                    canonical[str(nm).lower()] = str(nm)
    out["list_projects_count"] = (env.get("data") or {}).get("project_count")
    out["canonical_example"] = canonical.get("example")
    out["canonical_valvedemo"] = canonical.get("valvedemolive")
    log_step("list_projects", bool(env.get("ok")), {"count": out["list_projects_count"],
                                                    "Example_canonical": out["canonical_example"],
                                                    "ValveDemoLive_canonical": out["canonical_valvedemo"]} | (env_error(env) if not env.get("ok") else {}))

    # library listing BEFORE adding Example (current chain)
    env, _ = call_tool(client, "list_graphics_library", {"project_name": PROJECT, "limit": 5000}, timeout=300)
    if env.get("ok"):
        d = env.get("data") or {}
        boiler = [e for e in (d.get("entries") or []) if str(e.get("name", "")).lower().startswith("boiler")
                  or "boiler" in json.dumps(e).lower()]
        out["library_before"] = {"kind_counts": d.get("kind_counts"), "chain_projects": d.get("chain_projects"),
                                 "total_count": d.get("total_count"), "truncated": d.get("truncated"),
                                 "boiler_entries": boiler[:20]}
    else:
        out["library_before"] = env_error(env)
    log_step("list_graphics_library(before Example)", bool(env.get("ok")), out["library_before"])

    env, _ = call_tool(client, "inspect_project", {"project_name": PROJECT}, timeout=180)
    direct = []
    if env.get("ok"):
        d = env.get("data") or {}
        chain = d.get("include_chain") or []
        direct = [e["project"] for e in sorted([e for e in chain if e.get("depth") == 1], key=lambda e: e.get("order", 0))]
        out["inspect_project_before"] = {"chain_health": d.get("chain_health"), "direct_includes": direct,
                                         "chain": chain}
    else:
        out["inspect_project_before"] = env_error(env)
    log_step("inspect_project(before)", bool(env.get("ok")), out.get("inspect_project_before"))

    example_name = canonical.get("example", "Example")
    if any(x.lower() == "example" for x in direct):
        out["set_project_includes"] = "SKIPPED (Example already in direct includes)"
        log_step("set_project_includes", True, {"skipped": True, "includes": direct})
    else:
        proposed = list(direct) + [example_name]
        env, _ = call_tool(client, "set_project_includes",
                           {"project_name": PROJECT, "includes": proposed}, timeout=600)
        if env.get("ok"):
            d = env.get("data") or {}
            out["set_project_includes"] = {"proposed": proposed, "includes": d.get("includes"),
                                           "chain_health": d.get("chain_health"), "warnings": env.get("warnings")}
        else:
            out["set_project_includes"] = {"proposed": proposed, **env_error(env)}
        log_step("set_project_includes(+Example)", bool(env.get("ok")), out["set_project_includes"])

    env, _ = call_tool(client, "list_graphics_library", {"project_name": PROJECT, "limit": 5000}, timeout=300)
    if env.get("ok"):
        d = env.get("data") or {}
        boiler = [e for e in (d.get("entries") or []) if "boiler" in json.dumps(e).lower()]
        out["library_after"] = {"kind_counts": d.get("kind_counts"), "chain_projects": d.get("chain_projects"),
                                "total_count": d.get("total_count"), "boiler_entries": boiler[:20]}
    else:
        out["library_after"] = env_error(env)
    log_step("list_graphics_library(after Example)", bool(env.get("ok")), out["library_after"])

    # inspect_genie twice (cache proof), then Example-project attempt (mismatch evidence)
    probes = []
    for i in (1, 2):
        env, _ = call_tool(client, "inspect_genie",
                           {"project_name": PROJECT, "genie_name": "Smoke", "library_name": "BOILER"}, timeout=600)
        entry = {"attempt": i, "ok": bool(env.get("ok"))}
        if env.get("ok"):
            entry["data"] = env.get("data")
            entry["warnings"] = env.get("warnings")
        else:
            entry["error"] = env_error(env)
        probes.append(entry)
        log_step(f"inspect_genie(Smoke via {PROJECT}) attempt{i}", bool(env.get("ok")), entry)
    out["inspect_genie_probes"] = probes

    env, _ = call_tool(client, "inspect_genie",
                       {"project_name": "Example", "genie_name": "Smoke", "library_name": "BOILER"}, timeout=600)
    entry = {"ok": bool(env.get("ok"))}
    if env.get("ok"):
        entry["data"] = env.get("data")
    else:
        entry["error"] = env_error(env)
    out["inspect_genie_example_project"] = entry
    log_step("inspect_genie(project=Example)", bool(env.get("ok")), entry)

    # substitutions decided from probe schema
    subs = {"Comment": "Valve genie live test"}
    tag_decision = "no successful probe; Tag omitted"
    if probes and probes[0].get("ok"):
        d0 = probes[0]["data"]
        sub_params = d0.get("substitution_parameters") or []
        params = {p.get("name"): p for p in (d0.get("parameters") or [])}
        if "Tag" in sub_params:
            subs["Tag"] = "Bool_ValveOpen"
            tag_decision = f"Tag IS in substitution_parameters {sub_params} (is_likely_standard={params.get('Tag', {}).get('is_likely_standard')}); added Tag=Bool_ValveOpen"
        else:
            tag_decision = f"Tag NOT in substitution_parameters {sub_params}; params={short(params)}; Tag omitted"
    out["substitutions_decision"] = {"substitutions": subs, "tag_decision": tag_decision}
    log_step("genie_substitutions_decision", True, out["substitutions_decision"])

    # Reselection check (MCP only): attaching to the existing ValveDemo page
    # proves ValveDemoLive is the Builder selection. If the Example probe
    # switched selection (run-1 behavior before the latch fix), fall back to
    # closing THIS script's own lane and relaunching via MCP inspect.
    env_r, _ = call_tool(client, "inspect_graphics_page",
                         {"project_name": PROJECT, "page_name": PAGE_OLD}, timeout=600)
    reselect = {"first_inspect_ok": bool(env_r.get("ok"))}
    if not env_r.get("ok"):
        reselect["first_error"] = env_error(env_r)
        if (env_r.get("error") or {}).get("code") == "builder_project_mismatch":
            note_non_mcp("selection was switched by the Example probe; closing own lane and relaunching via MCP inspect_graphics_page (no non-MCP ProjectSelect/COM)")
            close_own_lane("reselection after Example-probe selection switch")
            env_r2, _ = call_tool(client, "inspect_graphics_page",
                                  {"project_name": PROJECT, "page_name": PAGE_OLD}, timeout=900)
            reselect["relaunch_inspect_ok"] = bool(env_r2.get("ok"))
            if not env_r2.get("ok"):
                reselect["relaunch_error"] = env_error(env_r2)
    out["reselection_check"] = reselect
    log_step("reselection_check(ValveDemo page)", bool(env_r.get("ok")) or bool(reselect.get("relaunch_inspect_ok")), reselect)

    # create page
    env, _ = call_tool(client, "create_graphics_page",
                       {"project_name": PROJECT, "page_name": PAGE, "template_name": "tab_style_1"}, timeout=900)
    create_log = {"attempt1_template": "tab_style_1", "ok1": bool(env.get("ok"))}
    if not env.get("ok"):
        create_log["error1"] = env_error(env)
        env2, _ = call_tool(client, "create_graphics_page",
                            {"project_name": PROJECT, "page_name": PAGE, "template_name": "tab_style_1.blank@HD1080"}, timeout=900)
        create_log["ok2"] = bool(env2.get("ok"))
        if not env2.get("ok"):
            create_log["error2"] = env_error(env2)
            # rerun tolerance: page may already exist
            env3, _ = call_tool(client, "inspect_graphics_page",
                                {"project_name": PROJECT, "page_name": PAGE}, timeout=600)
            create_log["inspect_after_both_failed_ok"] = bool(env3.get("ok"))
            if env3.get("ok"):
                create_log["note"] = "page already existed (rerun); proceeding to mutate"
                env = env3  # treat as proceed signal; flag below
                create_log["proceed_existing_page"] = True
            else:
                create_log["inspect_error"] = env_error(env3)
        else:
            env = env2
    out["create_graphics_page"] = create_log
    proceed = bool(env.get("ok")) or create_log.get("proceed_existing_page")
    log_step("create_graphics_page", proceed, create_log)
    if not proceed:
        out["fatal"] = "create_graphics_page failed both attempts and page does not pre-exist"
        return out

    example_canon = canonical.get("example", "Example")
    place_ops = [
        {"kind": "place_genie", "library_project_name": example_canon, "library_name": "BOILER",
         "genie_name": "Smoke", "x": 100, "y": 100, "substitutions": subs},
        {"kind": "place_primitive", "primitive_type": "rectangle", "x": 100, "y": 300, "width": 300, "height": 120},
        {"kind": "place_primitive", "primitive_type": "number_display", "x": 450, "y": 300, "width": 120, "height": 30},
    ]
    env, _ = call_tool(client, "mutate_graphics_page",
                       {"project_name": PROJECT, "page_name": PAGE, "operations": place_ops}, timeout=900)
    m1 = {"ok": bool(env.get("ok"))}
    applied = []
    if env.get("ok"):
        d = env.get("data") or {}
        applied = d.get("applied") or []
        m1.update({"applied": applied, "saved": d.get("saved"), "warnings": d.get("warnings") or env.get("warnings")})
    else:
        m1["error"] = env_error(env)
    out["mutate_placements"] = m1
    log_step("mutate_graphics_page(placements)", bool(env.get("ok")), m1)
    if not env.get("ok") or len(applied) < 3:
        out["fatal"] = "placements mutate failed/incomplete"
        return out
    an_genie, an_rect, an_nd = applied[0].get("an"), applied[1].get("an"), applied[2].get("an")
    out["ans"] = {"genie": an_genie, "rectangle": an_rect, "number_display": an_nd}

    prop_ops = [
        {"kind": "set_properties", "an": an_rect, "properties": {"fill_color": 5}},
        {"kind": "set_properties", "an": an_nd, "properties": {"display_value": "Real_TempC"}},
    ]
    env, _ = call_tool(client, "mutate_graphics_page",
                       {"project_name": PROJECT, "page_name": PAGE, "operations": prop_ops}, timeout=900)
    m2 = {"ok": bool(env.get("ok"))}
    if env.get("ok"):
        d = env.get("data") or {}
        m2.update({"applied": d.get("applied"), "saved": d.get("saved"), "warnings": d.get("warnings") or env.get("warnings")})
    else:
        m2["error"] = env_error(env)
        # per-op fallback (disclosed): fill then display separately
        m2["fallback_per_op"] = []
        for op in prop_ops:
            ei, _ = call_tool(client, "mutate_graphics_page",
                              {"project_name": PROJECT, "page_name": PAGE, "operations": [op]}, timeout=900)
            m2["fallback_per_op"].append({"ok": bool(ei.get("ok")), "op": op,
                                          "error": env_error(ei) if not ei.get("ok") else None,
                                          "applied": (ei.get("data") or {}).get("applied") if ei.get("ok") else None})
    out["mutate_set_properties"] = m2
    log_step("mutate_graphics_page(set_properties)", bool(env.get("ok")), m2)

    env, _ = call_tool(client, "inspect_graphics_page",
                       {"project_name": PROJECT, "page_name": PAGE}, timeout=900)
    insp = {"ok": bool(env.get("ok"))}
    smoke_present = False
    if env.get("ok"):
        d = env.get("data") or {}
        objects = d.get("objects") or []
        smoke_hits = [o for o in objects if "smoke" in json.dumps(o, default=str).lower()]
        # inspect objects carry an/class only (no genie name field); AN+class is the assertion
        smoke_present = any(o.get("an") == an_genie and str(o.get("class", "")).lower() == "genie"
                            for o in objects) if an_genie else bool(smoke_hits)
        insp.update({"object_count": d.get("object_count"), "objects": objects,
                     "smoke_hits": smoke_hits, "smoke_an_present": smoke_present})
    else:
        insp["error"] = env_error(env)
    out["inspect_graphics_page_genie"] = insp
    log_step("inspect_graphics_page(ValveGenieTest)", bool(env.get("ok")), insp)

    env, raw = call_tool(client, "preview_graphics_page",
                         {"project_name": PROJECT, "page_name": PAGE}, timeout=900)
    prev = {"ok": bool(env.get("ok"))}
    if env.get("ok"):
        d = env.get("data") or {}
        image_block = next((b for b in (raw.get("content") or []) if b.get("type") == "image"), None)
        prev.update({"capture_source": d.get("capture_source"), "mime_type": d.get("mime_type"),
                     "width": d.get("width"), "height": d.get("height"),
                     "source_project": d.get("source_project"), "page_name": d.get("page_name"),
                     "image_block_present": image_block is not None})
        if image_block is not None:
            b64 = image_block.get("data") or ""
            prev["block_mimeType"] = image_block.get("mimeType")
            prev["data_len"] = len(b64)
            if "\ufffd" in b64:
                prev["status"] = "U+FFFD corruption detected; file NOT written"
            else:
                try:
                    img = base64.b64decode(b64, validate=True)
                    PREVIEW_PATH.write_bytes(img)
                    prev.update({"status": "saved_standard_base64", "bytes": len(img),
                                 "magic": img[:4].hex(), "path": str(PREVIEW_PATH)})
                except Exception as exc:
                    prev["status"] = f"base64_decode_failed: {exc}"
    else:
        prev["error"] = env_error(env)
    out["preview"] = prev
    log_step("preview_graphics_page", bool(env.get("ok")), prev)

    # compile
    attempts = []
    env, _ = call_tool(client, "compile_project",
                       {"project_name": PROJECT, "pack_first": False}, timeout=1200)
    att = {"attempt": 1, "ok_envelope": bool(env.get("ok"))}
    if env.get("ok"):
        d = env.get("data") or {}
        att.update({"success": d.get("success"), "diagnostic_count": d.get("diagnostic_count"),
                    "diagnostics": d.get("diagnostics"), "raw_text": (d.get("raw_text") or "")[:4000],
                    "warnings": env.get("warnings")})
    else:
        att["error"] = env_error(env)
        att["success"] = None
    attempts.append(att)
    log_step("compile_project attempt1", bool(att.get("success")), att)
    codes = [str(dg.get("code")) for dg in (att.get("diagnostics") or []) if isinstance(dg, dict)]
    if att.get("success") is False and "F4019" in codes:
        note_non_mcp("F4019 remedy sequence: close own Studio/Builder lane, pack_project (MCP), relaunch via inspect_graphics_page (MCP), recompile")
        close_own_lane("F4019 remedy before pack")
        envp, _ = call_tool(client, "pack_project", {"project_name": PROJECT}, timeout=900)
        pack_info = {"ok": bool(envp.get("ok"))}
        if envp.get("ok"):
            dp = envp.get("data") or {}
            pack_info.update({"removed_records": dp.get("removed_records"),
                              "removed_indexes": dp.get("removed_indexes"),
                              "indexes_rebuilt": dp.get("indexes_rebuilt"), "warnings": envp.get("warnings")})
        else:
            pack_info["error"] = env_error(envp)
        out["pack_remedy"] = pack_info
        log_step("pack_project(remedy)", bool(envp.get("ok")), pack_info)
        envr, _ = call_tool(client, "inspect_graphics_page",
                            {"project_name": PROJECT, "page_name": PAGE}, timeout=900)
        out["relaunch_inspect_ok"] = bool(envr.get("ok"))
        if not envr.get("ok"):
            out["relaunch_inspect_error"] = env_error(envr)
        log_step("inspect_graphics_page(relaunch)", bool(envr.get("ok")), {"error": env_error(envr)} if not envr.get("ok") else {})
        env, _ = call_tool(client, "compile_project",
                           {"project_name": PROJECT, "pack_first": False}, timeout=1200)
        att2 = {"attempt": 2, "ok_envelope": bool(env.get("ok"))}
        if env.get("ok"):
            d = env.get("data") or {}
            att2.update({"success": d.get("success"), "diagnostic_count": d.get("diagnostic_count"),
                         "diagnostics": d.get("diagnostics"), "raw_text": (d.get("raw_text") or "")[:4000],
                         "warnings": env.get("warnings")})
        else:
            att2["error"] = env_error(env)
        attempts.append(att2)
        log_step("compile_project attempt2", bool(att2.get("success")), att2)
    out["compile_attempts"] = attempts
    return out


# --------------------------------------------------------------------------
# Window enumeration + screenshots (non-MCP, disclosed)
# --------------------------------------------------------------------------
user32 = ctypes.windll.user32
EnumWindowsProc = ctypes.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)


def _text(hwnd):
    n = user32.GetWindowTextLengthW(hwnd)
    buf = ctypes.create_unicode_buffer(n + 1)
    user32.GetWindowTextW(hwnd, buf, n + 1)
    return buf.value


def enumerate_windows(pids):
    found = []

    def cb(hwnd, _l):
        pid = w.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in pids and user32.IsWindowVisible(hwnd):
            rect = w.RECT()
            user32.GetWindowRect(hwnd, ctypes.byref(rect))
            children = []

            def ccb(chwnd, _l2):
                t = _text(chwnd)
                if t.strip():
                    children.append(t.strip())
                return True
            user32.EnumChildWindows(hwnd, EnumWindowsProc(ccb), 0)
            found.append({"hwnd": int(hwnd), "pid": pid.value, "title": _text(hwnd),
                          "rect": [rect.left, rect.top, rect.right, rect.bottom],
                          "children_text": children[:40]})
        return True
    user32.EnumWindows(EnumWindowsProc(cb), 0)
    return found


def screenshot_window(hwnd, rect, path, label):
    note_non_mcp(f"screenshot {label} via PowerShell System.Drawing CopyFromScreen rect={rect} -> {path}")
    user32.ShowWindow(hwnd, 9)  # SW_RESTORE
    user32.SetForegroundWindow(hwnd)
    time.sleep(1.5)
    x, y, r, b = rect
    width, height = max(1, r - x), max(1, b - y)
    ps = (
        "Add-Type -AssemblyName System.Drawing; "
        f"$bmp=New-Object System.Drawing.Bitmap {width},{height}; "
        "$g=[System.Drawing.Graphics]::FromImage($bmp); "
        f"$g.CopyFromScreen({x},{y},0,0,$bmp.Size); "
        f"$bmp.Save('{path}',[System.Drawing.Imaging.ImageFormat]::Png); "
        "$g.Dispose(); $bmp.Dispose(); 'saved'"
    )
    r_ = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True, timeout=120)
    exists = Path(path).exists()
    info = {"label": label, "path": str(path), "exists": exists,
            "bytes": Path(path).stat().st_size if exists else None, "ps_stdout": r_.stdout.strip()[-200:],
            "ps_stderr": r_.stderr.strip()[-300:]}
    log_step(f"screenshot({label})", exists, info)
    return info


def wait_coil_phase(raw_http_holder, want_open, timeout=10):
    raw = RawModbus()
    try:
        deadline = time.time() + timeout
        last = None
        while time.time() < deadline:
            c = raw.read_coils(1, 1)
            last = c
            if c[0] == "ok" and c[1][0] == want_open:
                return c
            time.sleep(0.25)
        return last
    finally:
        raw.close()


# --------------------------------------------------------------------------
# Task B: Runtime
# --------------------------------------------------------------------------
def find_citect32():
    candidates = [
        r"D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\Citect32.exe",
        r"C:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\Citect32.exe",
    ]
    for c in candidates:
        if Path(c).exists():
            return c
    raise RuntimeError("Citect32.exe not found in candidate paths")


def task_b(sim_pid):
    out = {}
    # close own builder lane from Task A so Runtime is the only Citect32-family session we launched fresh
    close_own_lane("end of Task A (leave only simulator; Runtime launched next)")
    time.sleep(2)
    ini = Path(r"D:\ProgramData\AVEVA\Citect SCADA 2018 R2\Config\citect.ini")
    ini_lines = []
    if ini.exists():
        for line in ini.read_text(errors="replace").splitlines():
            if "LASTDATABASE" in line:
                ini_lines.append(line.strip())
    exe = find_citect32()
    # Documented form (install help "Using an Alternative INI File"):
    #   Citect32.exe -i"<ini>"   -- the ONLY documented switch; there is no
    # project-name switch. Live finding (2026-12-12): BOTH the plain form
    # and this -i form delegate to RuntimeManager, which refuses with
    # Failed_NoProjectSelected ("run it from Citect Studio") because no
    # project is selected in the manager. The raw-string command line is
    # required: list-argv quoting mangles the -i"..." token and Citect
    # reports "The Citect.INI was not found."
    note_non_mcp(f"runtime launch: documented -i form raw cmdline '\"{exe}\" -i\"{ini}\"' (no project switch exists). "
                 f"real citect.ini {ini_lines} (read-only harness check). Normal Popen, cwd=Bin.")
    log_before = SIM_LOG.stat().st_size if SIM_LOG.exists() else 0
    proc = subprocess.Popen(f'"{exe}" -i"{ini}"', cwd=str(Path(exe).parent), close_fds=True)
    out["launch"] = {"exe": exe, "pid": proc.pid, "ini_LASTDATABASE_lines": ini_lines,
                     "simulator_log_offset_at_launch": log_before}
    log_step("runtime_launch", True, out["launch"])

    windows_snapshots = []
    runtime_lines = []
    child_pids_seen = []
    exit_streak = 0
    for tick in range(150):
        time.sleep(1)
        # child processes (Citect32 may spawn helpers owning dialogs)
        kids = subprocess.run(["powershell", "-NoProfile", "-Command",
                               f"Get-CimInstance Win32_Process -Filter \"ParentProcessId={proc.pid}\" | "
                               "Select-Object ProcessId,Name,CommandLine | ConvertTo-Json -Compress"],
                              capture_output=True, text=True, timeout=60)
        try:
            kdata = json.loads(kids.stdout) if kids.stdout.strip() else []
            for k in (kdata if isinstance(kdata, list) else [kdata]):
                if int(k["ProcessId"]) not in child_pids_seen:
                    child_pids_seen.append(int(k["ProcessId"]))
                    windows_snapshots.append({"t": round(time.time() - SCRIPT_START, 1),
                                              "child": k})
        except Exception:
            pass
        wins = enumerate_windows({proc.pid} | set(child_pids_seen))
        if wins:
            windows_snapshots.append({"t": round(time.time() - SCRIPT_START, 1), "windows": wins})
        try:
            with open(SIM_LOG, "r", errors="replace") as fh:
                fh.seek(log_before)
                runtime_lines = fh.read().splitlines()
        except OSError:
            runtime_lines = []
        fc1 = [ln for ln in runtime_lines if "FC1" in ln]
        fc3 = [ln for ln in runtime_lines if "FC3" in ln]
        if fc1 and fc3 and len([s for s in windows_snapshots if "windows" in s]) >= 2:
            break
        if proc.poll() is not None:
            exit_streak += 1
            if exit_streak >= 5:
                break
        else:
            exit_streak = 0
    fc1 = [ln for ln in runtime_lines if "FC1" in ln]
    fc3_start10 = [ln for ln in runtime_lines if "FC3" in ln and "start=10" in ln]
    fc3_start12 = [ln for ln in runtime_lines if "FC3" in ln and "start=12" in ln]
    fc3_other = [ln for ln in runtime_lines if "FC3" in ln and "start=10" not in ln and "start=12" not in ln]
    exceptions = [ln for ln in runtime_lines if "exception" in ln]
    dialogs = []
    for snap in windows_snapshots:
        for win in snap.get("windows") or []:
            txt = " ".join(win.get("children_text") or [])
            low = (win.get("title", "") + " " + txt).lower()
            if any(k in low for k in ("wizard", "setup", "license", "licence", "computer setup",
                                      "could not", "error", "failed", "invalid", "corrupt")):
                dialogs.append(win)
    out["runtime_phase"] = {
        "polls_observed_seconds": round(time.time() - SCRIPT_START, 1),
        "runtime_pid": proc.pid, "runtime_exit_poll": proc.poll(),
        "fc1_count": len(fc1), "fc1_start1_count": len([ln for ln in fc1 if "start=1" in ln]),
        "fc3_start10_count": len(fc3_start10), "fc3_start12_count": len(fc3_start12),
        "fc3_other_count": len(fc3_other),
        "exception_count_runtime_phase": len(exceptions),
        "fc1_excerpt": fc1[:5], "fc3_start10_excerpt": fc3_start10[:3],
        "fc3_start12_excerpt": fc3_start12[:3], "fc3_other_excerpt": fc3_other[:5],
        "exception_excerpt": exceptions[:10],
        "dialog_suspects": dialogs,
        "windows_last": windows_snapshots[-1]["windows"] if windows_snapshots else [],
        "window_snapshot_count": len(windows_snapshots),
        "child_pids_seen": child_pids_seen,
    }
    out["window_snapshots"] = windows_snapshots
    log_step("runtime_poll_capture", bool(fc1 or fc3_start10 or fc3_start12), out["runtime_phase"])

    shots = {}
    if fc1 or fc3_start10 or fc3_start12:
        pidset = {proc.pid} | set(child_pids_seen)
        wins = enumerate_windows(pidset)
        main = None
        for win in wins:
            if win["title"].strip():
                main = win
                break
        if main:
            out["runtime_main_window"] = main
            # let simulator settle into a window, then time shots to phases
            for want_open, path, label in ((True, SHOT_OPEN, "open"), (False, SHOT_CLOSED, "closed")):
                phase = wait_coil_phase(None, want_open, timeout=12)
                wins2 = enumerate_windows(pidset)
                m2 = next((w_ for w_ in wins2 if w_["title"].strip()), main)
                info = screenshot_window(m2["hwnd"], m2["rect"], str(path), label)
                info["coil_phase_at_shot_attempt"] = phase
                info["window_title_at_shot"] = m2["title"]
                shots[label] = info
            out["screenshots"] = shots
        else:
            out["screenshots_note"] = "no visible titled runtime window found for screenshot"
            log_step("screenshots", False, {"note": out["screenshots_note"], "windows": wins})
    else:
        out["screenshots_note"] = "no runtime polls observed; screenshots skipped (see dialogs)"
        log_step("screenshots", False, {"note": out["screenshots_note"]})
    out["left_running"] = {"simulator_pid": sim_pid, "runtime_pid": proc.pid, "runtime_poll": proc.poll()}
    return out


def main():
    RESULT["server_exe"] = str(SERVER_EXE)
    RESULT["started"] = time.strftime("%Y-%m-%d %H:%M:%S")
    # foreign process guard
    foreign = ps_processes(["CitectIDE.exe", "CtDraw32.exe", "Citect32.exe"])
    RESULT["foreign_citect_at_start"] = foreign
    # CreationDate check: any pre-existing Citect process is foreign -> STOP
    if foreign:
        log_step("foreign_process_guard", False, {"processes": foreign})
        RESULT["fatal"] = "foreign Citect process(es) running at start; stopped without killing them"
        RESULT_PATH.write_text(json.dumps(RESULT, indent=2, default=str), encoding="utf-8")
        print(json.dumps(RESULT["fatal"]), flush=True)
        return 4
    log_step("foreign_process_guard", True, {"processes": foreign})

    sim_pid, sim_checks = simulator_restart_and_checks()
    RESULT["simulator"] = {"pid": sim_pid, "checks": sim_checks}

    if not SERVER_EXE.exists():
        RESULT["fatal"] = f"server exe missing {SERVER_EXE}"
        RESULT_PATH.write_text(json.dumps(RESULT, indent=2, default=str), encoding="utf-8")
        return 2

    client = McpClient(SERVER_EXE, SERVER_STDERR)
    exit_code = 0
    try:
        init = client.initialize()
        RESULT["init"] = (init.get("result") or {}).get("serverInfo")
        print(f"[init] {short(RESULT['init'])}", flush=True)
        RESULT["task_a"] = task_a(client)
        if RESULT["task_a"].get("fatal"):
            exit_code = 1
    except Exception as exc:
        import traceback
        traceback.print_exc()
        RESULT["task_a_failure"] = str(exc)
        exit_code = 1
    finally:
        try:
            rc = client.close()
            RESULT["server_exit_code"] = rc
            print(f"[server] exit={rc}", flush=True)
        except Exception as exc:
            print(f"[server] close problem {exc}", flush=True)

    try:
        RESULT["task_b"] = task_b(sim_pid)
    except Exception as exc:
        import traceback
        traceback.print_exc()
        RESULT["task_b_failure"] = str(exc)
        exit_code = 1

    RESULT["final_processes"] = ps_processes(["CitectIDE.exe", "CtDraw32.exe", "Citect32.exe"])
    # simulator pid record (python simulator cmdline contains plc_simulator)
    RESULT["exit_code"] = exit_code
    RESULT_PATH.write_text(json.dumps(RESULT, indent=2, default=str), encoding="utf-8")
    print(f"[result] {RESULT_PATH} exit={exit_code}", flush=True)
    print(f"[left running] simulator pid={sim_pid} runtime={RESULT.get('task_b', {}).get('left_running')}", flush=True)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
