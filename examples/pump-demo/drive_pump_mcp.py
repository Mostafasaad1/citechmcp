"""PumpDemoLive driver — builds the whole demo through CitechMCP only.

Fresh driver for this demo (not a copy of the earlier Bool/Valve drivers).
It speaks newline-delimited JSON-RPC (MCP over stdio) to the built
CitechMcp.Server executable using only the Python standard library.
Every Citect construction step is a tools/call frame; this file never
touches project DBF files, COM, or server assemblies directly.

Sequence: diagnose -> list -> create project -> standalone topology ->
Modbus TCP IO device -> equipment -> three variable tags (+ one temp tag
created and deleted) -> pack -> graphics page create/mutate/inspect/
preview -> compile. The preview image is saved with a plain standard
base64 decode of the MCP image block.
"""

import base64
import json
import queue
import subprocess
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parents[1]
SERVER_EXE = (REPO_ROOT / "src" / "CitechMcp.Server" / "bin" / "x86"
              / "Debug" / "net48" / "CitechMcp.Server.exe")
PREVIEW_FILE = HERE / "preview.bmp"
RESULT_FILE = HERE / "driver-result.json"
SERVER_ERR = HERE / "server-stderr.log"

PROJECT_BASE = "PumpDemoLive"
CLUSTER = "Cluster1"
COMPUTER = "PumpComputer"
BOARD = "PumpBoard"
PORT_NAME = "PumpPort"
IO_DEVICE = "PumpPlc"
PAGE_NAME = "PumpDemo"
LEAF_EQUIPMENT = "Plant.PumpStation.Pump01"

TAG_MOTOR = "Bool_MotorRun"
TAG_LEVEL = "Real_LevelPct"
TAG_SPEED = "Real_SpeedRpm"
TAG_DISPOSABLE = "Trash_PumpTmp"
TAG_MISSING = "Bool_NoSuchPumpTag"


def compact(value, cap=1200):
    text = json.dumps(value, default=str)
    return text if len(text) <= cap else text[:cap] + "...<cut>"


class StdioServer:
    """Tiny stdio MCP client: writer thread is the caller, reader thread
    pushes decoded stdout lines onto a queue."""

    def __init__(self, exe, err_path):
        self._err = open(err_path, "wb")
        self._child = subprocess.Popen(
            [str(exe)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=self._err)
        self._wire = queue.Queue()
        self._seq = 0
        self.skipped_frames = 0
        threading.Thread(target=self._pump_lines, daemon=True).start()

    def _pump_lines(self):
        for raw in self._child.stdout:
            self._wire.put(raw.decode("utf-8", errors="replace").rstrip("\r\n"))
        self._wire.put(None)

    def _emit(self, message):
        self._child.stdin.write((json.dumps(message) + "\n").encode("utf-8"))
        self._child.stdin.flush()

    def request(self, method, params, timeout):
        self._seq += 1
        wanted = self._seq
        self._emit({"jsonrpc": "2.0", "id": wanted, "method": method, "params": params})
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
                print(f"  [stdout non-json] {line[:160]}", flush=True)
                continue
            if frame.get("id") == wanted:
                return frame
            self.skipped_frames += 1

    def handshake(self):
        reply = self.request("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "PumpDemoDriver", "version": "1.0"},
        }, timeout=120)
        self._emit({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return reply

    def stop(self):
        try:
            if self._child.stdin:
                self._child.stdin.close()
        except Exception:
            pass
        try:
            code = self._child.wait(timeout=30)
        except subprocess.TimeoutExpired:
            self._child.kill()
            code = self._child.wait(timeout=10)
            print("[server] had to be killed after stdin close", flush=True)
        self._err.close()
        return code


class PumpDemoBuilder:
    def __init__(self, server):
        self.server = server
        self.project = PROJECT_BASE
        self.records = []
        self.report = {"steps": self.records}

    # -- plumbing ---------------------------------------------------------
    def call(self, step, tool, arguments, timeout=600, expect_ok=True):
        frame = self.server.request(
            "tools/call", {"name": tool, "arguments": arguments}, timeout=timeout)
        raw_result = frame.get("result") or {}
        if "error" in frame:
            envelope = {"ok": False, "error": {
                "code": "jsonrpc_error", "message": str(frame["error"])}}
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
            raise RuntimeError(
                f"{step} ({tool}) FAILED {err.get('code')}: {err.get('message')} "
                f"details={compact(err.get('details'), 1800)}")
        return envelope, raw_result

    def note(self, step, **fields):
        for entry in reversed(self.records):
            if entry["step"] == step:
                entry.update(fields)
                return

    # -- build stages ------------------------------------------------------
    def environment(self):
        env, _ = self.call("diagnose_environment", "diagnose_environment", {}, timeout=180)
        data = env.get("data") or {}
        self.note("diagnose_environment",
                  citect_home=data.get("citect_home"), user_root=data.get("user_root"),
                  citect_version=data.get("citect_version"),
                  studio_running=data.get("studio_running"),
                  graphics_builder_running=data.get("graphics_builder_running"),
                  studio_lockout_active=data.get("studio_lockout_active"),
                  starter_projects=data.get("starter_projects"))
        print(f"[diagnose] version={data.get('citect_version')} "
              f"studio={data.get('studio_running')} "
              f"builder={data.get('graphics_builder_running')} "
              f"lockout={data.get('studio_lockout_active')}", flush=True)

        env, _ = self.call("list_projects", "list_projects", {}, timeout=180)
        data = env.get("data") or {}
        taken = set()
        for row in data.get("projects") or []:
            if isinstance(row, dict):
                for key in ("name", "project_name"):
                    if row.get(key):
                        taken.add(str(row[key]).lower())
        n = 1
        while self.project.lower() in taken:
            n += 1
            self.project = f"{PROJECT_BASE}{n}"
        self.report["project_name"] = self.project
        self.note("list_projects", project_count=data.get("project_count"),
                  chosen_project_name=self.project)
        print(f"[list_projects] count={data.get('project_count')} chosen={self.project}",
              flush=True)

    def scaffold(self):
        env, _ = self.call("create_project", "create_project",
                           {"project_name": self.project})
        self.note("create_project", summary=compact(env.get("data") or {}))
        print(f"[create_project] {compact(env.get('data') or {})}", flush=True)

        env, _ = self.call("provision_standalone_topology",
                           "provision_standalone_topology", {
                               "project_name": self.project,
                               "cluster_name": CLUSTER,
                               "computer_name": COMPUTER,
                               "dns_name": "localhost",
                           })
        self.note("provision_standalone_topology", summary=compact(env.get("data") or {}))
        print(f"[topology] {compact(env.get('data') or {})}", flush=True)

        env, _ = self.call("provision_io_device", "provision_io_device", {
            "project_name": self.project,
            "preset": "modbus_tcp",
            "io_device_name": IO_DEVICE,
            "computer_name": COMPUTER,
            "board_name": BOARD,
            "port_name": PORT_NAME,
            "port_overrides": {"OPTIONS": "-I127.0.0.1 -P1504 -T"},
            "unit_overrides": {"ADDR": "1"},
        })
        self.note("provision_io_device", summary=compact(env.get("data") or {}))
        print(f"[io_device] {compact(env.get('data') or {})}", flush=True)

    def equipment_and_tags(self):
        env, _ = self.call("bulk_upsert_equipment", "bulk_upsert_equipment", {
            "project_name": self.project,
            "equipment": [
                {"name": "Plant", "cluster": CLUSTER,
                 "comment": "Pump demo plant root"},
                {"name": "Plant.PumpStation", "cluster": CLUSTER,
                 "comment": "Pump demo pump station"},
                {"name": LEAF_EQUIPMENT, "cluster": CLUSTER,
                 "comment": "Modbus TCP pump under test"},
            ],
        })
        self.note("bulk_upsert_equipment", summary=compact(env.get("data") or {}))
        print(f"[equipment] {compact(env.get('data') or {})}", flush=True)

        env, _ = self.call("bulk_upsert_variable_tags", "bulk_upsert_variable_tags", {
            "project_name": self.project,
            "tags": [
                {"name": TAG_MOTOR, "type": "DIGITAL", "io_device": IO_DEVICE,
                 "address": "00006", "cluster": CLUSTER,
                 "equipment": LEAF_EQUIPMENT, "item": "MotorRun",
                 "comment": "Motor run state, simulator coil offset 5"},
                {"name": TAG_LEVEL, "type": "REAL", "io_device": IO_DEVICE,
                 "address": "40021", "cluster": CLUSTER,
                 "equipment": LEAF_EQUIPMENT, "item": "LevelPct",
                 "comment": "Tank level percent, float32 ABCD at 40021",
                 "eng_units": "%"},
                {"name": TAG_SPEED, "type": "REAL", "io_device": IO_DEVICE,
                 "address": "40023", "cluster": CLUSTER,
                 "equipment": LEAF_EQUIPMENT, "item": "SpeedRpm",
                 "comment": "Motor speed rpm, float32 ABCD at 40023",
                 "eng_units": "rpm"},
            ],
        })
        self.note("bulk_upsert_variable_tags", summary=compact(env.get("data") or {}))
        print(f"[tags] {compact(env.get('data') or {})}", flush=True)

        # One disposable tag, deleted again, so pack has a record to remove.
        env, _ = self.call("bulk_upsert_variable_tags(trash)",
                           "bulk_upsert_variable_tags", {
                               "project_name": self.project,
                               "tags": [
                                   {"name": TAG_DISPOSABLE, "type": "DIGITAL",
                                    "io_device": IO_DEVICE, "address": "00007",
                                    "cluster": CLUSTER,
                                    "equipment": LEAF_EQUIPMENT, "item": "TrashPump",
                                    "comment": "Temporary tag; deleted before pack"},
                               ],
                           })
        print(f"[tags trash created] {compact(env.get('data') or {})}", flush=True)

        env, _ = self.call("delete_variable_tags", "delete_variable_tags", {
            "project_name": self.project, "names": [TAG_DISPOSABLE],
        })
        self.note("delete_variable_tags", summary=compact(env.get("data") or {}))
        print(f"[tags trash deleted] {compact(env.get('data') or {})}", flush=True)

    def pack_and_readback(self):
        env, _ = self.call("pack_project", "pack_project",
                           {"project_name": self.project}, timeout=900)
        data = env.get("data") or {}
        rebuilt = [str(x) for x in (data.get("indexes_rebuilt") or [])]
        self.note("pack_project",
                  removed_records=data.get("removed_records"),
                  removed_indexes=data.get("removed_indexes"),
                  indexes_rebuilt=rebuilt, packed_files=data.get("packed_files"))
        print(f"[pack] removed_records={data.get('removed_records')} "
              f"indexes_rebuilt={rebuilt}", flush=True)
        assert int(data.get("removed_records") or 0) >= 1, "pack removed_records < 1"
        assert any("variable.ndx" in item.lower() for item in rebuilt), \
            f"VARIABLE.NDX missing from indexes_rebuilt: {rebuilt}"

        env, _ = self.call("query_variable_tags(trash,include_deleted)",
                           "query_variable_tags", {
                               "project_name": self.project,
                               "name_pattern": TAG_DISPOSABLE,
                               "include_deleted": True,
                           }, timeout=300)
        data = env.get("data") or {}
        self.note("query_variable_tags(trash,include_deleted)",
                  total_count=data.get("total_count"), rows=data.get("tags") or [])
        assert not (data.get("tags") or []), "disposable tag survived pack"

        env, _ = self.call("query_variable_tags(all)", "query_variable_tags", {
            "project_name": self.project, "include_deleted": False,
        }, timeout=300)
        data = env.get("data") or {}
        self.report["tags_readback"] = data.get("tags") or []
        self.note("query_variable_tags(all)", total_count=data.get("total_count"))
        print(f"[tags readback] {compact(self.report['tags_readback'], 2200)}", flush=True)

    def graphics_page(self):
        env, _ = self.call("create_graphics_page(style-only)",
                           "create_graphics_page", {
                               "project_name": self.project,
                               "page_name": PAGE_NAME,
                               "template_name": "tab_style_1",
                           }, timeout=900, expect_ok=False)
        if env.get("ok"):
            self.note("create_graphics_page(style-only)",
                      summary=compact(env.get("data") or {}), attempt=1)
            print(f"[page create] tab_style_1 ok {compact(env.get('data') or {})}",
                  flush=True)
        else:
            err = env.get("error") or {}
            print(f"[page create] attempt1 tab_style_1 FAILED "
                  f"{err.get('code')}: {err.get('message')}", flush=True)
            print(f"  attempt1 details={compact(err.get('details'), 1800)}", flush=True)
            env, _ = self.call("create_graphics_page(explicit)",
                               "create_graphics_page", {
                                   "project_name": self.project,
                                   "page_name": PAGE_NAME,
                                   "template_name": "tab_style_1.blank@HD1080",
                               }, timeout=900)
            self.note("create_graphics_page(explicit)",
                      summary=compact(env.get("data") or {}), attempt=2)
            print(f"[page create] attempt2 explicit ok {compact(env.get('data') or {})}",
                  flush=True)

    def mutate(self, operations, step, timeout=900):
        env, _ = self.call(step, "mutate_graphics_page", {
            "project_name": self.project, "page_name": PAGE_NAME,
            "operations": operations,
        }, timeout=timeout, expect_ok=False)
        return env

    def graphics_objects(self):
        placements = [
            {"kind": "place_primitive", "primitive_type": "rectangle",
             "x": 100, "y": 100, "width": 300, "height": 120},
            {"kind": "place_primitive", "primitive_type": "ellipse",
             "x": 500, "y": 100, "width": 180, "height": 120},
            {"kind": "place_primitive", "primitive_type": "text",
             "x": 100, "y": 260, "text": "Motor Run"},
            {"kind": "place_primitive", "primitive_type": "text",
             "x": 100, "y": 320, "text": "Level %"},
            {"kind": "place_primitive", "primitive_type": "text",
             "x": 100, "y": 380, "text": "Speed RPM"},
            {"kind": "place_primitive", "primitive_type": "number_display",
             "x": 250, "y": 255, "width": 120, "height": 30},
            {"kind": "place_primitive", "primitive_type": "number_display",
             "x": 250, "y": 315, "width": 120, "height": 30},
            {"kind": "place_primitive", "primitive_type": "number_display",
             "x": 250, "y": 375, "width": 120, "height": 30},
            {"kind": "place_primitive", "primitive_type": "number_display",
             "x": 250, "y": 435, "width": 120, "height": 30},
        ]
        env = self.mutate(placements, "mutate_graphics_page(placements)")
        if not env.get("ok"):
            err = env.get("error") or {}
            raise RuntimeError(f"placements FAILED {err.get('code')}: "
                               f"{err.get('message')} {compact(err.get('details'), 1800)}")
        data = env.get("data") or {}
        applied = data.get("applied") or []
        self.note("mutate_graphics_page(placements)", applied=applied,
                  saved=data.get("saved"), result_warnings=data.get("warnings"))
        print(f"[placements] applied={compact(applied, 2000)} saved={data.get('saved')}",
              flush=True)
        assert len(applied) == len(placements), "placement count mismatch"
        an_rect, an_ellipse = applied[0]["an"], applied[1]["an"]
        an_motor, an_level, an_speed, an_scratch = (applied[5]["an"], applied[6]["an"],
                                                    applied[7]["an"], applied[8]["an"])

        bindings = [
            {"kind": "set_properties", "an": an_rect,
             "properties": {"fill_color": 5}},
            {"kind": "set_properties", "an": an_ellipse,
             "properties": {"visibility": TAG_MOTOR}},
            {"kind": "set_properties", "an": an_motor,
             "properties": {"display_value": TAG_MOTOR}},
            {"kind": "set_properties", "an": an_level,
             "properties": {"display_value": TAG_LEVEL,
                            "display_value_type": "numeric"}},
            {"kind": "set_properties", "an": an_speed,
             "properties": {"display_value": TAG_SPEED,
                            "display_value_type": "numeric"}},
        ]
        env = self.mutate(bindings, "mutate_graphics_page(bindings)")
        if env.get("ok"):
            data = env.get("data") or {}
            self.note("mutate_graphics_page(bindings)", applied=data.get("applied"),
                      saved=data.get("saved"), result_warnings=data.get("warnings"))
            print(f"[bindings] ok applied={compact(data.get('applied'), 1600)}", flush=True)
        else:
            err = env.get("error") or {}
            print(f"[bindings] combined FAILED {err.get('code')}: {err.get('message')}; "
                  f"retrying one operation at a time", flush=True)
            for index, op in enumerate(bindings):
                op_env = self.mutate([op], f"mutate_graphics_page(bindings op{index}=fallback)")
                if not op_env.get("ok"):
                    err_i = op_env.get("error") or {}
                    print(f"  op{index} FAILED {err_i.get('code')}: {err_i.get('message')}; "
                          f"retrying without display_value_type", flush=True)
                    slim = json.loads(json.dumps(op))
                    slim.get("properties", {}).pop("display_value_type", None)
                    op_env = self.mutate(
                        [slim], f"mutate_graphics_page(bindings op{index}=fallback-no-type)")
                assert op_env.get("ok"), f"binding op{index} failed: {compact(op_env)}"
                self.note(f"mutate_graphics_page(bindings op{index}=fallback)",
                          applied=(op_env.get("data") or {}).get("applied"))
                print(f"  op{index} ok", flush=True)

        # Unresolved-reference probe on the scratch display: expect ok=True
        # plus a non-blocking unresolved_reference warning, then rebind the
        # scratch display to a real tag so the page compiles clean.
        env = self.mutate(
            [{"kind": "set_properties", "an": an_scratch,
              "properties": {"display_value": TAG_MISSING}}],
            "mutate_graphics_page(unresolved-probe)")
        probe_data = env.get("data") or {}
        probe_warnings = (probe_data.get("warnings") if isinstance(probe_data, dict)
                          else None) or env.get("warnings")
        self.note("mutate_graphics_page(unresolved-probe)",
                  applied=probe_data.get("applied") if isinstance(probe_data, dict) else None,
                  result_warnings=probe_warnings)
        print(f"[unresolved probe] ok={env.get('ok')} warnings={compact(probe_warnings)} "
              f"envelope_warnings={compact(env.get('warnings'))}", flush=True)
        assert env.get("ok"), f"unresolved probe hard-failed: {compact(env, 1800)}"

        env = self.mutate(
            [{"kind": "set_properties", "an": an_scratch,
              "properties": {"display_value": TAG_MOTOR}}],
            "mutate_graphics_page(scratch-rebind)")
        assert env.get("ok"), f"scratch rebind failed: {compact(env, 1800)}"
        self.note("mutate_graphics_page(scratch-rebind)",
                  applied=(env.get("data") or {}).get("applied"))
        print("[scratch rebind] ok (scratch display now bound to Bool_MotorRun)", flush=True)

    def inspect_and_preview(self):
        env, _ = self.call("inspect_graphics_page", "inspect_graphics_page", {
            "project_name": self.project, "page_name": PAGE_NAME}, timeout=900)
        data = env.get("data") or {}
        objects = data.get("objects") or []
        self.report["graphics_objects"] = objects
        self.note("inspect_graphics_page",
                  object_count=data.get("object_count"), objects=objects,
                  page={k: data.get(k) for k in
                        ("page_name", "source_project", "has_file",
                         "has_pages_row", "template", "title")})
        print(f"[inspect] count={data.get('object_count')} objects={compact(objects, 2200)}",
              flush=True)

        env, raw = self.call("preview_graphics_page", "preview_graphics_page", {
            "project_name": self.project, "page_name": PAGE_NAME}, timeout=900)
        data = env.get("data") or {}
        blocks = raw.get("content") or []
        image = next((b for b in blocks if b.get("type") == "image"), None)
        info = {
            "capture_source": data.get("capture_source"),
            "mime_type": data.get("mime_type"),
            "width": data.get("width"), "height": data.get("height"),
            "source_project": data.get("source_project"),
            "page_name": data.get("page_name"),
            "image_block_present": image is not None,
        }
        self.note("preview_graphics_page", **info)
        print(f"[preview] {info}", flush=True)
        if image is None:
            self.report["preview"] = {**info, "status": "no_image_block"}
            print("[preview] no image block; preview.bmp not written", flush=True)
            return
        payload = image.get("data") or ""
        self.report["preview"] = {**info, "mimeType_block": image.get("mimeType"),
                                  "data_len": len(payload)}
        if "�" in payload:
            self.report["preview"]["status"] = \
                "UP_FFFD_CORRUPTION_DETECTED (preview.bmp NOT written)"
            print("[preview] U+FFFD corruption in image data; not writing file",
                  flush=True)
            return
        decoded = base64.b64decode(payload, validate=True)
        PREVIEW_FILE.write_bytes(decoded)
        self.report["preview"].update({
            "status": "saved_standard_base64", "bytes": len(decoded),
            "magic": decoded[:4].hex(), "path": str(PREVIEW_FILE)})
        print(f"[preview] saved {PREVIEW_FILE} bytes={len(decoded)} "
              f"magic={decoded[:4].hex()}", flush=True)

    def compile_it(self):
        attempts = []
        for number in (1, 2):
            env, _ = self.call(f"compile_project(attempt{number})", "compile_project", {
                "project_name": self.project, "pack_first": False}, timeout=1200)
            data = env.get("data") or {}
            attempt = {
                "attempt": number, "success": data.get("success"),
                "diagnostic_count": data.get("diagnostic_count"),
                "diagnostics": data.get("diagnostics"),
                "raw_text": data.get("raw_text"),
                "warnings": env.get("warnings"),
            }
            attempts.append(attempt)
            self.note(f"compile_project(attempt{number})",
                      success=data.get("success"),
                      diagnostic_count=data.get("diagnostic_count"),
                      diagnostics=data.get("diagnostics"))
            print(f"[compile attempt{number}] success={data.get('success')} "
                  f"diagnostics={data.get('diagnostic_count')}", flush=True)
            for diag in data.get("diagnostics") or []:
                print(f"  DIAG {compact(diag, 1500)}", flush=True)
            if data.get("raw_text"):
                print(f"  RAW_TEXT:\n{data.get('raw_text')}", flush=True)
            if data.get("success"):
                break
            if number == 1:
                print("[compile] retry path: pack via MCP, then compile again", flush=True)
                env_p, _ = self.call("pack_project(retry)", "pack_project",
                                     {"project_name": self.project}, timeout=900)
                data_p = env_p.get("data") or {}
                self.note("pack_project(retry)",
                          removed_records=data_p.get("removed_records"),
                          indexes_rebuilt=data_p.get("indexes_rebuilt"))
                print(f"[pack retry] removed_records={data_p.get('removed_records')} "
                      f"rebuilt={data_p.get('indexes_rebuilt')}", flush=True)
        self.report["compile_attempts"] = attempts
        return bool(attempts and attempts[-1].get("success"))

    def run(self):
        self.environment()
        self.scaffold()
        self.equipment_and_tags()
        self.pack_and_readback()
        self.graphics_page()
        self.graphics_objects()
        self.inspect_and_preview()
        return self.compile_it()


def main():
    if not SERVER_EXE.exists():
        print(f"SERVER EXE MISSING: {SERVER_EXE}", flush=True)
        return 2
    server = StdioServer(SERVER_EXE, SERVER_ERR)
    builder = PumpDemoBuilder(server)
    exit_code = 0
    try:
        hello = server.handshake()
        print(f"[init] {compact((hello.get('result') or {}).get('serverInfo'))} "
              f"protocol={(hello.get('result') or {}).get('protocolVersion')}", flush=True)
        if not builder.run():
            print("[compile] FINAL success=False (diagnostics above)", flush=True)
            exit_code = 3
    except Exception as exc:  # noqa: BLE001 - driver must report, not hide
        print(f"DRIVER FAILURE: {exc}", flush=True)
        builder.report["driver_failure"] = str(exc)
        exit_code = 1
    finally:
        try:
            code = server.stop()
        except Exception as exc:  # noqa: BLE001
            code = f"stop-problem: {exc}"
            print(f"[server] stop problem: {exc}", flush=True)
        builder.report["server_exit_code"] = code
        builder.report["skipped_frames"] = server.skipped_frames
        builder.report["exit_code"] = exit_code
        RESULT_FILE.write_text(json.dumps(builder.report, indent=2, default=str),
                               encoding="utf-8")
        print(f"[server] exit={code} skipped_frames={server.skipped_frames}", flush=True)
        print(f"[result] wrote {RESULT_FILE}", flush=True)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
