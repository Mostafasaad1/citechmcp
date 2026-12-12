"""ValveDemoLive driver: build the whole demo through CitechMCP only.

Fresh driver for this demo. Speaks newline-delimited JSON-RPC (MCP over
stdio) to the CitechMcp.Server executable using only the Python standard
library. Every Citect construction step below is a tools/call frame;
nothing in this file touches project DBF files, COM, or server assemblies.

Sequence: diagnose -> list -> create project -> standalone topology ->
Modbus TCP IO device -> equipment -> variable tags (+ temporary tag
create/delete) -> pack -> graphics page create/mutate/inspect/preview ->
compile. The preview image block is saved with a standard base64 decode.
"""

import base64
import json
import subprocess
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
SERVER_EXE = REPO / "src" / "CitechMcp.Server" / "bin" / "x86" / "Debug" / "net48" / "CitechMcp.Server.exe"
PREVIEW_PATH = HERE / "preview.bmp"
RESULT_PATH = HERE / "driver-result.json"
SERVER_STDERR_PATH = HERE / "server-stderr.log"

BASE_PROJECT = "ValveDemoLive"
CLUSTER = "Cluster1"
COMPUTER = "ValveComputer"
BOARD = "ValveBoard"
PORT = "ValvePort"
IO_DEVICE = "ValvePlc"
PAGE = "ValveDemo"
EQUIPMENT_LEAF = "Plant.Line1.Valve01"

TAG_BOOL = "Bool_ValveOpen"
TAG_TEMP = "Real_TempC"
TAG_FLOW = "Real_FlowRate"
TAG_TRASH = "Trash_TmpTag"


class McpClient:
    """Minimal newline-JSON-RPC MCP client over a child server process."""

    def __init__(self, exe, stderr_path):
        self._stderr_file = open(stderr_path, "wb")
        self._proc = subprocess.Popen(
            [str(exe)],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=self._stderr_file,
        )
        self._next_id = 0
        self._lines = []
        self._reader = threading.Thread(target=self._drain_stdout, daemon=True)
        self._reader.start()
        self.notifications = 0

    def _drain_stdout(self):
        for raw in self._proc.stdout:
            line = raw.decode("utf-8", errors="replace").rstrip("\r\n")
            if line.strip():
                self._lines.append(line)
                # Wake any waiter by appending; waiters poll the list.
        self._lines.append(None)  # EOF sentinel

    def _send(self, payload):
        data = (json.dumps(payload) + "\n").encode("utf-8")
        self._proc.stdin.write(data)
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
                    raise RuntimeError(f"server stdout closed while awaiting {method} (id={req_id})")
                try:
                    msg = json.loads(line)
                except json.JSONDecodeError:
                    print(f"  [non-json stdout line] {line[:200]}", flush=True)
                    continue
                if msg.get("id") == req_id:
                    return msg
                self.notifications += 1  # notification / unrelated frame
            time.sleep(0.05)
        raise TimeoutError(f"MCP request {method} (id={req_id}) timed out after {timeout}s")

    def notify(self, method, params):
        self._send({"jsonrpc": "2.0", "method": method, "params": params})

    def initialize(self):
        result = self.request("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "ValveDemoDriver", "version": "1.0"},
        }, timeout=120)
        self.notify("notifications/initialized", {})
        return result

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
            print(f"server did not exit on stdin close; killed (rc after kill={rc})", flush=True)
        self._stderr_file.close()
        return rc


class StepLog:
    def __init__(self):
        self.entries = []

    def add(self, step, envelope, extra=None):
        entry = {"step": step, "ok": envelope.get("ok") if envelope else None}
        if envelope and not envelope.get("ok"):
            err = envelope.get("error") or {}
            entry["code"] = err.get("code")
            entry["message"] = err.get("message")
            entry["details"] = err.get("details")
        if extra:
            entry.update(extra)
        self.entries.append(entry)
        return entry


LOG = StepLog()
RESULT = {"steps": LOG.entries}


def call_tool(client, name, arguments, timeout=600):
    """One tools/call; returns (envelope_dict, raw_result_dict)."""
    resp = client.request("tools/call", {"name": name, "arguments": arguments}, timeout=timeout)
    if "error" in resp:
        envelope = {"ok": False, "error": {"code": "jsonrpc_error", "message": str(resp["error"]), "details": resp.get("error")}}
        return envelope, resp.get("result") or {}
    result = resp.get("result") or {}
    content = result.get("content") or []
    text = ""
    for block in content:
        if block.get("type") == "text":
            text = block.get("text") or ""
            break
    try:
        envelope = json.loads(text) if text else {"ok": False, "error": {"code": "empty", "message": "no text block"}}
    except json.JSONDecodeError as exc:
        envelope = {"ok": False, "error": {"code": "envelope_parse_failed", "message": str(exc), "details": text[:500]}}
    return envelope, result


def require_ok(step, envelope):
    if not envelope.get("ok"):
        err = envelope.get("error") or {}
        raise RuntimeError(f"step '{step}' failed: {err.get('code')}: {err.get('message')} details={json.dumps(err.get('details'))[:2000]}")
    return envelope.get("data") or {}


def short(obj, limit=900):
    text = json.dumps(obj, default=str)
    return text if len(text) <= limit else text[:limit] + "...<truncated>"


def main():
    if not SERVER_EXE.exists():
        print(f"SERVER EXE MISSING: {SERVER_EXE}", flush=True)
        return 2

    client = McpClient(SERVER_EXE, SERVER_STDERR_PATH)
    project = BASE_PROJECT
    exit_code = 0
    try:
        init = client.initialize()
        print(f"[init] server={short(init.get('result', {}).get('serverInfo'))} "
              f"protocol={init.get('result', {}).get('protocolVersion')}", flush=True)

        # 1 diagnose_environment
        env, _ = call_tool(client, "diagnose_environment", {}, timeout=180)
        data = require_ok("diagnose_environment", env)
        LOG.add("diagnose_environment", env, {
            "citect_home": data.get("citect_home"), "user_root": data.get("user_root"),
            "citect_version": data.get("citect_version"),
            "studio_running": data.get("studio_running"),
            "graphics_builder_running": data.get("graphics_builder_running"),
            "studio_lockout_active": data.get("studio_lockout_active"),
            "starter_projects": data.get("starter_projects"),
            "warnings": env.get("warnings"),
        })
        print(f"[diagnose_environment] ok studio_running={data.get('studio_running')} "
              f"builder_running={data.get('graphics_builder_running')} version={data.get('citect_version')}", flush=True)

        # 2 list_projects -> choose a free project name
        env, _ = call_tool(client, "list_projects", {}, timeout=180)
        data = require_ok("list_projects", env)
        existing = set()
        for row in data.get("projects") or []:
            if isinstance(row, dict):
                for key in ("name", "project_name"):
                    if row.get(key):
                        existing.add(str(row[key]).lower())
        suffix = 1
        while project.lower() in existing:
            suffix += 1
            project = f"{BASE_PROJECT}{suffix}"
        RESULT["project_name"] = project
        LOG.add("list_projects", env, {"project_count": data.get("project_count"), "chosen_project_name": project})
        print(f"[list_projects] ok count={data.get('project_count')} chosen={project}", flush=True)

        # 3 create_project (default starter)
        env, _ = call_tool(client, "create_project", {"project_name": project}, timeout=600)
        data = require_ok("create_project", env)
        LOG.add("create_project", env, {"data_keys": sorted(data.keys())})
        print(f"[create_project] ok {short(data)}", flush=True)

        # 4 provision_standalone_topology
        env, _ = call_tool(client, "provision_standalone_topology", {
            "project_name": project, "cluster_name": CLUSTER,
            "computer_name": COMPUTER, "dns_name": "localhost",
        }, timeout=600)
        data = require_ok("provision_standalone_topology", env)
        LOG.add("provision_standalone_topology", env, {"summary": short(data)})
        print(f"[provision_standalone_topology] ok {short(data)}", flush=True)

        # 5 provision_io_device preset=modbus_tcp
        env, _ = call_tool(client, "provision_io_device", {
            "project_name": project, "preset": "modbus_tcp",
            "io_device_name": IO_DEVICE, "computer_name": COMPUTER,
            "board_name": BOARD, "port_name": PORT,
            "port_overrides": {"OPTIONS": "-I127.0.0.1 -P1503 -T"},
            "unit_overrides": {"ADDR": "1"},
        }, timeout=600)
        data = require_ok("provision_io_device", env)
        LOG.add("provision_io_device", env, {"summary": short(data)})
        print(f"[provision_io_device] ok {short(data)}", flush=True)

        # 6 bulk_upsert_equipment Plant -> Plant.Line1 -> Plant.Line1.Valve01
        env, _ = call_tool(client, "bulk_upsert_equipment", {
            "project_name": project,
            "equipment": [
                {"name": "Plant", "cluster": CLUSTER, "comment": "Valve demo plant root"},
                {"name": "Plant.Line1", "cluster": CLUSTER, "comment": "Valve demo line 1"},
                {"name": EQUIPMENT_LEAF, "cluster": CLUSTER, "comment": "Modbus TCP valve under test"},
            ],
        }, timeout=600)
        data = require_ok("bulk_upsert_equipment", env)
        LOG.add("bulk_upsert_equipment", env, {"summary": short(data)})
        print(f"[bulk_upsert_equipment] ok {short(data)}", flush=True)

        # 7 bulk_upsert_variable_tags (the three live signals)
        env, _ = call_tool(client, "bulk_upsert_variable_tags", {
            "project_name": project,
            "tags": [
                {"name": TAG_BOOL, "type": "DIGITAL", "io_device": IO_DEVICE, "address": "00002",
                 "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF, "item": "ValveOpen",
                 "comment": "Valve state coil 00002 (simulator coil offset 1)"},
                {"name": TAG_TEMP, "type": "REAL", "io_device": IO_DEVICE, "address": "40011",
                 "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF, "item": "TempC",
                 "comment": "Temperature float32 ABCD at 40011", "eng_units": "degC"},
                {"name": TAG_FLOW, "type": "REAL", "io_device": IO_DEVICE, "address": "40013",
                 "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF, "item": "FlowRate",
                 "comment": "Flow float32 ABCD at 40013, follows valve"},
            ],
        }, timeout=600)
        data = require_ok("bulk_upsert_variable_tags", env)
        LOG.add("bulk_upsert_variable_tags", env, {"summary": short(data)})
        print(f"[bulk_upsert_variable_tags] ok {short(data)}", flush=True)

        # 7b temporary tag, then delete it (pack proof)
        env, _ = call_tool(client, "bulk_upsert_variable_tags", {
            "project_name": project,
            "tags": [
                {"name": TAG_TRASH, "type": "DIGITAL", "io_device": IO_DEVICE, "address": "00003",
                 "cluster": CLUSTER, "equipment": EQUIPMENT_LEAF, "item": "Trash",
                 "comment": "Temporary tag for pack proof; deleted before pack"},
            ],
        }, timeout=600)
        data = require_ok("bulk_upsert_variable_tags(trash)", env)
        LOG.add("bulk_upsert_variable_tags(trash)", env, {"summary": short(data)})
        print(f"[bulk_upsert_variable_tags] ok (trash created) {short(data)}", flush=True)

        env, _ = call_tool(client, "delete_variable_tags", {
            "project_name": project, "names": [TAG_TRASH],
        }, timeout=600)
        data = require_ok("delete_variable_tags", env)
        LOG.add("delete_variable_tags", env, {"summary": short(data)})
        print(f"[delete_variable_tags] ok {short(data)}", flush=True)

        # 8 pack_project (native) + assertions
        env, _ = call_tool(client, "pack_project", {"project_name": project}, timeout=900)
        data = require_ok("pack_project", env)
        rebuilt = [str(x) for x in (data.get("indexes_rebuilt") or [])]
        LOG.add("pack_project", env, {
            "removed_records": data.get("removed_records"),
            "removed_indexes": data.get("removed_indexes"),
            "indexes_rebuilt": rebuilt,
            "packed_files": data.get("packed_files"),
            "warnings": env.get("warnings"),
        })
        print(f"[pack_project] ok removed_records={data.get('removed_records')} "
              f"removed_indexes={data.get('removed_indexes')} indexes_rebuilt={rebuilt} "
              f"warnings={env.get('warnings')}", flush=True)
        assert int(data.get("removed_records") or 0) >= 1, "pack removed_records < 1"
        assert any("variable.ndx" in x.lower() for x in rebuilt), f"VARIABLE.NDX not in indexes_rebuilt: {rebuilt}"

        # pack proof: trash tag physically gone even with include_deleted
        env, _ = call_tool(client, "query_variable_tags", {
            "project_name": project, "name_pattern": TAG_TRASH, "include_deleted": True,
        }, timeout=300)
        data_q = require_ok("query_variable_tags(trash,include_deleted)", env)
        trash_rows = data_q.get("tags") or []
        LOG.add("query_variable_tags(trash,include_deleted)", env, {
            "total_count": data_q.get("total_count"), "rows": trash_rows,
        })
        print(f"[query_variable_tags] trash include_deleted total_count={data_q.get('total_count')} rows={short(trash_rows)}", flush=True)
        assert not trash_rows, f"trash tag still present after pack: {trash_rows}"

        # read back the live tag table for the report
        env, _ = call_tool(client, "query_variable_tags", {
            "project_name": project, "include_deleted": False,
        }, timeout=300)
        data_q = require_ok("query_variable_tags(all)", env)
        RESULT["tags_readback"] = data_q.get("tags") or []
        LOG.add("query_variable_tags(all)", env, {"total_count": data_q.get("total_count")})
        print(f"[query_variable_tags] all live tags={short(RESULT['tags_readback'], 2000)}", flush=True)

        # 9 create_graphics_page style-only, retry once with explicit template
        env, _ = call_tool(client, "create_graphics_page", {
            "project_name": project, "page_name": PAGE, "template_name": "tab_style_1",
        }, timeout=900)
        if env.get("ok"):
            data = require_ok("create_graphics_page(tab_style_1)", env)
            LOG.add("create_graphics_page(tab_style_1)", env, {"summary": short(data)})
            print(f"[create_graphics_page] ok tab_style_1 -> {short(data)}", flush=True)
        else:
            err = env.get("error") or {}
            LOG.add("create_graphics_page(tab_style_1)", env, {"attempt": 1})
            print(f"[create_graphics_page] attempt1 tab_style_1 FAILED {err.get('code')}: {err.get('message')}", flush=True)
            print(f"  attempt1 details={short(err.get('details'), 2000)}", flush=True)
            env2, _ = call_tool(client, "create_graphics_page", {
                "project_name": project, "page_name": PAGE, "template_name": "tab_style_1.blank@HD1080",
            }, timeout=900)
            if env2.get("ok"):
                data = require_ok("create_graphics_page(tab_style_1.blank@HD1080)", env2)
                LOG.add("create_graphics_page(tab_style_1.blank@HD1080)", env2, {"attempt": 2, "summary": short(data)})
                print(f"[create_graphics_page] ok attempt2 explicit -> {short(data)}", flush=True)
            else:
                LOG.add("create_graphics_page(tab_style_1.blank@HD1080)", env2, {"attempt": 2})
                raise RuntimeError(f"create_graphics_page failed both attempts; attempt2={short(env2)}")

        # 10 mutate batch 1: placements
        place_ops = [
            {"kind": "place_primitive", "primitive_type": "rectangle", "x": 100, "y": 100, "width": 300, "height": 120},
            {"kind": "place_primitive", "primitive_type": "ellipse", "x": 500, "y": 100, "width": 180, "height": 120},
            {"kind": "place_primitive", "primitive_type": "text", "x": 100, "y": 260, "text": "Valve Open"},
            {"kind": "place_primitive", "primitive_type": "text", "x": 100, "y": 320, "text": "Temp C"},
            {"kind": "place_primitive", "primitive_type": "text", "x": 100, "y": 380, "text": "Flow Rate"},
            {"kind": "place_primitive", "primitive_type": "number_display", "x": 250, "y": 255, "width": 120, "height": 30},
            {"kind": "place_primitive", "primitive_type": "number_display", "x": 250, "y": 315, "width": 120, "height": 30},
            {"kind": "place_primitive", "primitive_type": "number_display", "x": 250, "y": 375, "width": 120, "height": 30},
        ]
        env, _ = call_tool(client, "mutate_graphics_page", {
            "project_name": project, "page_name": PAGE, "operations": place_ops,
        }, timeout=900)
        data = require_ok("mutate_graphics_page(placements)", env)
        applied = data.get("applied") or []
        LOG.add("mutate_graphics_page(placements)", env, {"applied": applied, "saved": data.get("saved"), "warnings": data.get("warnings")})
        print(f"[mutate_graphics_page placements] ok applied={short(applied, 2000)} saved={data.get('saved')}", flush=True)
        assert len(applied) == len(place_ops), f"placement count mismatch {len(applied)} vs {len(place_ops)}"
        an_rect, an_ellipse = applied[0]["an"], applied[1]["an"]
        an_nd_bool, an_nd_temp, an_nd_flow = applied[5]["an"], applied[6]["an"], applied[7]["an"]

        # 10b mutate batch 2: set_properties (fill, visibility, display bindings)
        prop_ops = [
            {"kind": "set_properties", "an": an_rect, "properties": {"fill_color": 5}},
            {"kind": "set_properties", "an": an_ellipse, "properties": {"visibility": TAG_BOOL}},
            {"kind": "set_properties", "an": an_nd_bool, "properties": {"display_value": TAG_BOOL}},
            {"kind": "set_properties", "an": an_nd_temp, "properties": {"display_value": TAG_TEMP, "display_value_type": "numeric"}},
            {"kind": "set_properties", "an": an_nd_flow, "properties": {"display_value": TAG_FLOW, "display_value_type": "numeric"}},
        ]
        env, _ = call_tool(client, "mutate_graphics_page", {
            "project_name": project, "page_name": PAGE, "operations": prop_ops,
        }, timeout=900)
        if env.get("ok"):
            data = require_ok("mutate_graphics_page(set_properties)", env)
            LOG.add("mutate_graphics_page(set_properties)", env, {"applied": data.get("applied"), "saved": data.get("saved"), "warnings": data.get("warnings")})
            print(f"[mutate_graphics_page set_properties] ok applied={short(data.get('applied'), 2000)}", flush=True)
        else:
            err = env.get("error") or {}
            LOG.add("mutate_graphics_page(set_properties)", env, {"combined_failed": True})
            print(f"[mutate_graphics_page set_properties] combined batch FAILED {err.get('code')}: {err.get('message')}; falling back to per-op calls", flush=True)
            for i, op in enumerate(prop_ops):
                env_i, _ = call_tool(client, "mutate_graphics_page", {
                    "project_name": project, "page_name": PAGE, "operations": [op],
                }, timeout=900)
                if not env_i.get("ok"):
                    err_i = env_i.get("error") or {}
                    print(f"  op{i} {op.get('kind')} FAILED {err_i.get('code')}: {err_i.get('message')}; retrying without display_value_type", flush=True)
                    op2 = json.loads(json.dumps(op))
                    op2.get("properties", {}).pop("display_value_type", None)
                    env_i, _ = call_tool(client, "mutate_graphics_page", {
                        "project_name": project, "page_name": PAGE, "operations": [op2],
                    }, timeout=900)
                data_i = require_ok(f"mutate_graphics_page(set_properties op{i} fallback)", env_i)
                LOG.add(f"mutate_graphics_page(set_properties op{i} fallback)", env_i, {"applied": data_i.get("applied")})
                print(f"  op{i} ok applied={short(data_i.get('applied'))}", flush=True)

        # 11 inspect_graphics_page
        env, _ = call_tool(client, "inspect_graphics_page", {
            "project_name": project, "page_name": PAGE,
        }, timeout=900)
        data = require_ok("inspect_graphics_page", env)
        objects = data.get("objects") or []
        RESULT["graphics_objects"] = objects
        LOG.add("inspect_graphics_page", env, {
            "object_count": data.get("object_count"), "objects": objects,
            "page": {k: data.get(k) for k in ("page_name", "source_project", "has_file", "has_pages_row", "template", "title")},
        })
        print(f"[inspect_graphics_page] ok count={data.get('object_count')} objects={short(objects, 2000)}", flush=True)

        # 12 preview_graphics_page -> standard base64 decode of image block
        env, raw = call_tool(client, "preview_graphics_page", {
            "project_name": project, "page_name": PAGE,
        }, timeout=900)
        data = require_ok("preview_graphics_page", env)
        content = raw.get("content") or []
        image_block = next((b for b in content if b.get("type") == "image"), None)
        preview_info = {
            "capture_source": data.get("capture_source"), "mime_type": data.get("mime_type"),
            "width": data.get("width"), "height": data.get("height"),
            "source_project": data.get("source_project"), "page_name": data.get("page_name"),
            "image_block_present": image_block is not None,
        }
        LOG.add("preview_graphics_page", env, preview_info)
        print(f"[preview_graphics_page] ok {preview_info}", flush=True)
        if image_block is None:
            RESULT["preview"] = {**preview_info, "status": "no_image_block"}
            print("[preview] NO image content block returned", flush=True)
        else:
            b64data = image_block.get("data") or ""
            RESULT["preview"] = {**preview_info, "mimeType_block": image_block.get("mimeType"),
                                 "data_len": len(b64data)}
            if "\ufffd" in b64data:
                RESULT["preview"]["status"] = "UP_FFFD_CORRUPTION_DETECTED (server wire bug; file NOT written)"
                print("[preview] U+FFFD corruption detected in image block data - server bug; preview.bmp NOT written (no repair hacks)", flush=True)
                exit_code = 2
            else:
                try:
                    img = base64.b64decode(b64data, validate=True)
                except Exception as exc:
                    RESULT["preview"]["status"] = f"base64_decode_failed: {exc}"
                    print(f"[preview] standard base64 decode FAILED: {exc}", flush=True)
                    exit_code = 2
                else:
                    PREVIEW_PATH.write_bytes(img)
                    RESULT["preview"]["status"] = "saved_standard_base64"
                    RESULT["preview"]["bytes"] = len(img)
                    RESULT["preview"]["magic"] = img[:4].hex()
                    RESULT["preview"]["path"] = str(PREVIEW_PATH)
                    print(f"[preview] saved {PREVIEW_PATH} bytes={len(img)} magic={img[:4].hex()}", flush=True)

        # 13 compile_project pack_first=false (one MCP pack+retry only if it fails)
        compile_attempts = []
        for attempt in (1, 2):
            env, _ = call_tool(client, "compile_project", {
                "project_name": project, "pack_first": False,
            }, timeout=1200)
            data = require_ok("compile_project", env)
            compile_attempts.append({
                "attempt": attempt, "success": data.get("success"),
                "diagnostic_count": data.get("diagnostic_count"),
                "diagnostics": data.get("diagnostics"), "raw_text": data.get("raw_text"),
                "warnings": env.get("warnings"),
            })
            LOG.add(f"compile_project(attempt{attempt})", env, {
                "success": data.get("success"), "diagnostic_count": data.get("diagnostic_count"),
                "diagnostics": data.get("diagnostics"), "warnings": env.get("warnings"),
            })
            print(f"[compile_project attempt{attempt}] success={data.get('success')} "
                  f"diagnostics={data.get('diagnostic_count')}", flush=True)
            for d in (data.get("diagnostics") or []):
                print(f"  DIAG {short(d, 1500)}", flush=True)
            if data.get("raw_text"):
                print(f"  RAW_TEXT:\n{data.get('raw_text')}", flush=True)
            if data.get("success"):
                break
            if attempt == 1:
                print("[compile_project] failed; retry path: pack_project via MCP, then compile again", flush=True)
                env_p, _ = call_tool(client, "pack_project", {"project_name": project}, timeout=900)
                data_p = require_ok("pack_project(retry)", env_p)
                LOG.add("pack_project(retry)", env_p, {
                    "removed_records": data_p.get("removed_records"), "indexes_rebuilt": data_p.get("indexes_rebuilt"),
                })
                print(f"[pack_project retry] ok removed_records={data_p.get('removed_records')} rebuilt={data_p.get('indexes_rebuilt')}", flush=True)
        RESULT["compile_attempts"] = compile_attempts
        if not (compile_attempts and compile_attempts[-1].get("success")):
            print("[compile_project] FINAL success=False (see diagnostics above)", flush=True)
            if exit_code == 0:
                exit_code = 3

    except Exception as exc:
        print(f"DRIVER FAILURE: {exc}", flush=True)
        RESULT["driver_failure"] = str(exc)
        exit_code = 1
    finally:
        try:
            rc = client.close()
            RESULT["server_exit_code"] = rc
            print(f"[server] exit_code={rc} notifications_skipped={client.notifications}", flush=True)
        except Exception as exc:
            print(f"[server] close problem: {exc}", flush=True)
        RESULT["exit_code"] = exit_code
        RESULT_PATH.write_text(json.dumps(RESULT, indent=2, default=str), encoding="utf-8")
        print(f"[result] wrote {RESULT_PATH}", flush=True)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
