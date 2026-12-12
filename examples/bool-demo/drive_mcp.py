#!/usr/bin/env python3
"""Drive the CitechMCP server (stdio JSON-RPC) to build the BoolDemoLive project.

Stdlib only: subprocess + newline-delimited JSON-RPC frames
(initialize -> notifications/initialized -> tools/list -> tools/call).

ALL Citect construction goes through MCP tools/call frames to
src\\CitechMcp.Server\\bin\\x86\\Debug\\net48\\CitechMcp.Server.exe.
No direct .dbf access, no COM scripting, no assembly references.
The only local file written here is preview.png (base64 decode of the MCP
image content block returned by preview_graphics_page) plus logs.

Resumable: if BoolDemoLive already exists (previous run stopped part-way),
DBF provisioning steps are verified via query_variable_tags and skipped when
already present; a pre-existing graphics page skips place/bind. Fresh-run
behavior is unchanged. Builder project-mismatch on page create is retried
(server launches Builder and selects the project asynchronously).

Modes:
  python drive_mcp.py              full build (create..compile)
  python drive_mcp.py packcompile  pack + compile only (for when the graphics
                                   lanes have already run and Studio — relaunched
                                   as a side effect of Builder attach — must be
                                   closed first so Pack's Studio Lockout passes)
"""
import base64
import json
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
SERVER_EXE = os.path.join(REPO, "src", "CitechMcp.Server", "bin", "x86", "Debug", "net48", "CitechMcp.Server.exe")
PREVIEW_PNG = os.path.join(HERE, "preview.png")
STDERR_LOG = os.path.join(HERE, "server-stderr.log")

CLUSTER = "Cluster1"
COMPUTER = "DemoComputer"
BOARD = "ModbusBoard"
PORT = "ModbusPort"
IO_DEVICE = "PLC01"
PAGE_NAME = "BoolDemo"
EQUIPMENT = ["Plant", "Plant.Area1", "Plant.Area1.Pump01"]
WANT_TAGS = {"Bool_PumpRun", "Real_TankLevel", "Real_Pressure"}


class McpClient:
    def __init__(self, exe):
        self._stderr_f = open(STDERR_LOG, "w", encoding="utf-8")
        self.proc = subprocess.Popen(
            [exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=self._stderr_f, text=True, encoding="utf-8", bufsize=1)
        self._next_id = 1

    def send(self, obj):
        self.proc.stdin.write(json.dumps(obj) + "\n")
        self.proc.stdin.flush()

    def recv(self):
        line = self.proc.stdout.readline()
        if not line:
            raise RuntimeError("server closed stdout (see %s tail)" % STDERR_LOG)
        return json.loads(line)

    def request(self, method, params):
        rid = self._next_id
        self._next_id += 1
        self.send({"jsonrpc": "2.0", "id": rid, "method": method, "params": params})
        while True:
            msg = self.recv()
            if msg.get("id") == rid:
                if "error" in msg:
                    raise RuntimeError("%s JSON-RPC error: %s" % (method, msg["error"]))
                return msg.get("result", {})

    def notify(self, method, params=None):
        self.send({"jsonrpc": "2.0", "method": method, "params": params or {}})

    def call_tool(self, name, arguments):
        result = self.request("tools/call", {"name": name, "arguments": arguments})
        envelope, image = {}, None
        for block in result.get("content", []):
            if block.get("type") == "text":
                try:
                    envelope = json.loads(block.get("text", "{}"))
                except json.JSONDecodeError:
                    envelope = {"raw_text": block.get("text", "")}
            elif block.get("type") == "image":
                image = block
        return result, envelope, image

    def close(self):
        try:
            self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=30)
        except Exception:
            self.proc.kill()
        self._stderr_f.close()


LOG = []


def log_step(label, ok, detail):
    line = "%s | ok=%s | %s" % (label, ok, detail)
    print(line, flush=True)
    LOG.append(line)


def brief(env):
    if env.get("ok"):
        data = env.get("data", {})
        keys = sorted(data.keys()) if isinstance(data, dict) else type(data).__name__
        return "data keys=%s warnings=%s" % (keys, env.get("warnings", []))
    err = env.get("error", {})
    return "ERROR code=%s message=%s details=%s" % (
        err.get("code"), err.get("message"), json.dumps(err.get("details"))[:600])


def err_code(env):
    return (env.get("error") or {}).get("code")


def decode_preview_data(raw, envelope_data):
    """Decode MCP image content block data to bytes.

    Expected lane: base64 string. Observed lane (ModelContextProtocol.Core
    2.4.1 stdio serialization): raw image bytes decoded as a UTF-8 string
    (lossy: invalid sequences became U+FFFD). For that lane, invert the
    UTF-8 decode char-by-char (valid sequences recover exactly; each U+FFFD
    consumed exactly one original byte in this capture — verified by total
    length arithmetic), zero-fill U+FFFD bytes, and repair only the BMP
    width/height header fields from the envelope's own width/height when
    they land on zero-filled bytes. Everything is logged; no pixel content
    is invented beyond zero-fill at corrupted positions.
    Returns (bytes, note).
    """
    import re
    import struct as _struct
    if isinstance(raw, list):
        return bytes(raw), "json byte array (%d bytes)" % len(raw)
    if isinstance(raw, str) and re.fullmatch(r"[A-Za-z0-9+/=]+", raw or ""):
        b = base64.b64decode(raw)
        return b, "base64 (%d bytes)" % len(b)
    # Lossy UTF-8-string lane.
    out = bytearray()
    bad = 0
    bad_pos = []
    for ch in raw:
        if ch == "\ufffd":
            bad += 1
            bad_pos.append(len(out))
            out.append(0)
        else:
            out.extend(ch.encode("utf-8"))
    note = ("wire data was a LOSSY UTF-8 string, not base64: recovered %d bytes, "
            "%d corrupted bytes zero-filled at offsets %s..." % (len(out), bad, bad_pos[:20]))
    if out[:2] == b"BM" and len(out) >= 26:
        w, h = envelope_data.get("width"), envelope_data.get("height")
        patched = []
        if isinstance(w, int) and any(p in bad_pos for p in (18, 19, 20, 21)):
            _struct.pack_into("<i", out, 18, w)
            patched.append("width=%d @18" % w)
        if isinstance(h, int) and any(p in bad_pos for p in (22, 23, 24, 25)):
            _struct.pack_into("<i", out, 22, h)
            patched.append("height=%d @22" % h)
        if patched:
            note += "; header repaired from envelope: " + ",".join(patched)
    return bytes(out), note


def main():
    if not os.path.exists(SERVER_EXE):
        print("SERVER EXE NOT FOUND: %s" % SERVER_EXE)
        return 2
    print("Server exe: %s" % SERVER_EXE, flush=True)
    client = McpClient(SERVER_EXE)
    try:
        init = client.request("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "bool-demo-driver", "version": "1.0"},
        })
        print("initialize result: %s" % json.dumps(init)[:500], flush=True)
        client.notify("notifications/initialized", {})

        tools_result = client.request("tools/list", {})
        names = [t.get("name") for t in tools_result.get("tools", [])]
        print("tools/list (%d): %s" % (len(names), ", ".join(names)), flush=True)

        def call(label, name, arguments):
            _, env, image = client.call_tool(name, arguments)
            log_step(label + " [" + name + "]", env.get("ok", False), brief(env))
            return env, image

        # 1. Environment diagnosis (Studio Lockout state recorded; abort only
        #    applies to a FRESH run — resume skips DBF writes when present).
        studio_running = False
        env, _ = call("step01 diagnose_environment", "diagnose_environment", {})
        if env.get("ok"):
            d = env.get("data", {})
            studio_running = bool(d.get("studio_running"))
            print("  citect_home=%s" % d.get("citect_home"), flush=True)
            print("  user_root=%s" % d.get("user_root"), flush=True)
            print("  studio_running=%s graphics_builder_running=%s lockout=%s version=%s"
                  % (d.get("studio_running"), d.get("graphics_builder_running"),
                     d.get("studio_lockout_active"), d.get("citect_version")), flush=True)
            print("  starters=%s" % d.get("starter_projects"), flush=True)

        # 2. Project: BoolDemoLive; suffix only if a DIFFERENT prior BoolDemoLive*
        #    is taken and ours is absent. Existing BoolDemoLive => resume mode.
        env, _ = call("step02 list_projects", "list_projects", {})
        project = "BoolDemoLive"
        resume = False
        if env.get("ok"):
            existing = {str(p.get("name", "")).lower() for p in env.get("data", {}).get("projects", [])}
            print("  registered projects: %s" % sorted(existing), flush=True)
            if project.lower() in existing:
                resume = True
                print("  RESUME mode: BoolDemoLive already registered.", flush=True)
            else:
                n = 1
                while project.lower() in existing:
                    n += 1
                    project = "BoolDemoLive%d" % n
                print("  chosen project_name=%s" % project, flush=True)

        mode = sys.argv[1] if len(sys.argv) > 1 else "full"
        if mode == "packcompile":
            # Pack + compile only (Studio must already be closed by the operator;
            # graphics lanes relaunch Studio, which would trip Pack's lockout).
            env, _ = call("step12 pack_project", "pack_project", {"project_name": project})
            if not env.get("ok"):
                print("FAILED at pack_project (code=%s)." % err_code(env))
                return 13
            print("  pack data: %s" % json.dumps(env.get("data", {}))[:1500], flush=True)
            env, _ = call("step13 compile_project", "compile_project", {
                "project_name": project, "pack_first": False})
            if not env.get("ok"):
                print("COMPILE TOOL ERROR (not a ran-and-failed compile). See log.")
                return 14
            d = env.get("data", {})
            print("  COMPILE success=%s pack_first=%s packed=%s" % (
                d.get("success"), d.get("pack_first"), d.get("packed")), flush=True)
            print("  COMPILE diagnostics: %s" % json.dumps(d.get("diagnostics", []), indent=1), flush=True)
            print("  COMPILE raw_text:\n%s" % d.get("raw_text", ""), flush=True)
            if d.get("success"):
                print("RESULT: COMPILE PASSED project=%s" % project, flush=True)
                return 0
            print("RESULT: COMPILE FAILED project=%s (diagnostics above; fix via MCP tools only)" % project, flush=True)
            return 15

        if not resume and studio_running:
            print("ABORT: Citect Studio is running before a fresh build (Studio Lockout). "
                  "Not killing anything; close Studio and re-run.")
            return 3
        if resume and studio_running:
            print("NOTE: Studio running during resume; DBF writes would lockout-fail, "
                  "so already-provisioned steps are verified read-only and skipped.", flush=True)

        tags_present = False
        if resume:
            env, _ = call("step02b query_variable_tags(precheck)", "query_variable_tags", {
                "project_name": project, "limit": 50})
            if env.get("ok"):
                have = {t.get("name") for t in env.get("data", {}).get("tags", [])}
                tags_present = WANT_TAGS.issubset(have)
                print("  preexisting tags=%s want_present=%s" % (sorted(have), tags_present), flush=True)

        if not resume:
            # 3. create_project (default starter)
            env, _ = call("step03 create_project", "create_project", {"project_name": project})
            if not env.get("ok"):
                print("FAILED at create_project (see log above). Stopping.")
                return 4
            print("  create data: %s" % json.dumps(env.get("data", {}))[:800], flush=True)

        if not (resume and tags_present):
            # 4. Standalone topology: Cluster1 / DemoComputer / localhost
            env, _ = call("step04 provision_standalone_topology", "provision_standalone_topology", {
                "project_name": project, "cluster_name": CLUSTER,
                "computer_name": COMPUTER, "dns_name": "localhost"})
            if not env.get("ok"):
                print("FAILED at provision_standalone_topology. Stopping.")
                return 5
            print("  topology data: %s" % json.dumps(env.get("data", {}))[:800], flush=True)

            # 5. Modbus TCP IO device. Port OPTIONS -I<ip> -P<port> -T (vendor TCPIP
            #    special-opt format); unit ADDR = slave id 1.
            env, _ = call("step05 provision_io_device(modbus_tcp)", "provision_io_device", {
                "project_name": project, "preset": "modbus_tcp",
                "io_device_name": IO_DEVICE, "computer_name": COMPUTER,
                "board_name": BOARD, "port_name": PORT,
                "port_overrides": {"OPTIONS": "-I127.0.0.1 -P1502 -T"},
                "unit_overrides": {"ADDR": "1"}})
            if not env.get("ok"):
                print("FAILED at provision_io_device. Stopping.")
                return 6
            print("  io data: %s" % json.dumps(env.get("data", {}))[:1000], flush=True)

            # 6. Equipment hierarchy Plant -> Plant.Area1 -> Plant.Area1.Pump01
            env, _ = call("step06 bulk_upsert_equipment", "bulk_upsert_equipment", {
                "project_name": project,
                "equipment": [{"name": n, "cluster": CLUSTER} for n in EQUIPMENT]})
            if not env.get("ok"):
                print("FAILED at bulk_upsert_equipment. Stopping.")
                return 7

            # 7. Variable tags. MODNET (1-indexed, Bin\\MODNET_1_1.DBF templates
            #    '0%U(1,...)' coils / '4%U(1,...)' holding; readme formats register
            #    40001 / 40101.1): ADDR = area digit + zero-padded number.
            env, _ = call("step07 bulk_upsert_variable_tags", "bulk_upsert_variable_tags", {
                "project_name": project,
                "tags": [
                    {"name": "Bool_PumpRun", "type": "DIGITAL", "address": "00001",
                     "io_device": IO_DEVICE, "cluster": CLUSTER,
                     "equipment": "Plant.Area1.Pump01", "item": "PumpRun",
                     "comment": "Coil 00001 PumpRun"},
                    {"name": "Real_TankLevel", "type": "REAL", "address": "40001",
                     "io_device": IO_DEVICE, "cluster": CLUSTER,
                     "equipment": "Plant.Area1.Pump01", "item": "TankLevel",
                     "comment": "Holding 40001-40002 TankLevel REAL",
                     "eng_units": "mm"},
                    {"name": "Real_Pressure", "type": "REAL", "address": "40003",
                     "io_device": IO_DEVICE, "cluster": CLUSTER,
                     "equipment": "Plant.Area1.Pump01", "item": "Pressure",
                     "comment": "Holding 40003-40004 Pressure REAL",
                     "eng_units": "kPa"},
                ]})
            if not env.get("ok"):
                print("FAILED at bulk_upsert_variable_tags. Stopping.")
                return 8
            print("  tags data: %s" % json.dumps(env.get("data", {}))[:800], flush=True)
        else:
            log_step("step04-07 provision (resume-skip, tags verified present)", True,
                     "topology/io-device/equipment/tags already provisioned by prior run")

        # 7b. Read back tags via MCP query (verification through the protocol).
        env, _ = call("step07b query_variable_tags", "query_variable_tags", {
            "project_name": project, "limit": 50})
        if env.get("ok"):
            for t in env.get("data", {}).get("tags", []):
                print("  TAG %s type=%s unit=%s addr=%s cluster=%s equip=%s item=%s src=%s"
                      % (t.get("name"), t.get("type"), t.get("io_device"), t.get("address"),
                         t.get("cluster"), t.get("equipment"), t.get("item"), t.get("source_project")), flush=True)

        # 8. Graphics page from explicit template form proven live in ticket #17.
        #    builder_project_mismatch retried (launch/select settles async).
        page_preexisted = False
        created = False
        for attempt in range(1, 9):
            env, _ = call("step08 create_graphics_page(tab_style_1.blank@HD1080) try%d" % attempt,
                          "create_graphics_page", {
                              "project_name": project, "page_name": PAGE_NAME,
                              "template_name": "tab_style_1.blank@HD1080"})
            if env.get("ok"):
                created = True
                break
            if err_code(env) == "builder_project_mismatch":
                print("  mismatch (attempt %d): waiting 8s for Builder project select to settle..." % attempt, flush=True)
                time.sleep(8)
                continue
            break
        if not created:
            if err_code(env) == "validation_failed" and "exist" in str((env.get("error") or {}).get("message", "")).lower():
                page_preexisted = True
                print("  page already exists (resume): continuing without recreate.", flush=True)
            else:
                print("  explicit template failed (%s); retrying style-only tab_style_1..." % err_code(env), flush=True)
                env, _ = call("step08b create_graphics_page(tab_style_1)", "create_graphics_page", {
                    "project_name": project, "page_name": PAGE_NAME,
                    "template_name": "tab_style_1"})
                if not env.get("ok") and err_code(env) == "validation_failed" \
                        and "exist" in str((env.get("error") or {}).get("message", "")).lower():
                    page_preexisted = True
                    print("  page already exists (resume): continuing without recreate.", flush=True)
                elif not env.get("ok"):
                    print("  style template failed; retrying blank page (documented fallback)", flush=True)
                    env, _ = call("step08c create_graphics_page(blank)", "create_graphics_page", {
                        "project_name": project, "page_name": PAGE_NAME})
                    if not env.get("ok"):
                        print("FAILED at create_graphics_page. Stopping.")
                        return 9
                    created = True
                else:
                    created = True
        if created:
            print("  page data: %s" % json.dumps(env.get("data", {}))[:800], flush=True)

        # 9. Primitives + bindings. On resume with a pre-existing page, inspect
        #    first: if objects already placed, skip place/bind (no duplicates).
        skip_place = False
        env, _ = call("step09pre inspect_graphics_page(pre-place)", "inspect_graphics_page", {
            "project_name": project, "page_name": PAGE_NAME})
        if env.get("ok"):
            objs = env.get("data", {}).get("objects", [])
            print("  pre-place objects: %s" % json.dumps(objs)[:800], flush=True)
            if page_preexisted and objs:
                skip_place = True
                print("  resume: page already built; skipping place/bind.", flush=True)

        if not skip_place:
            place_ops = [
                {"kind": "place_primitive", "primitive_type": "rectangle", "x": 100, "y": 100, "width": 200, "height": 80},
                {"kind": "place_primitive", "primitive_type": "text", "x": 100, "y": 200, "text": "Pump Run"},
                {"kind": "place_primitive", "primitive_type": "number_display", "x": 100, "y": 230},
                {"kind": "place_primitive", "primitive_type": "text", "x": 100, "y": 300, "text": "Tank Level"},
                {"kind": "place_primitive", "primitive_type": "number_display", "x": 100, "y": 330},
                {"kind": "place_primitive", "primitive_type": "text", "x": 100, "y": 400, "text": "Pressure"},
                {"kind": "place_primitive", "primitive_type": "number_display", "x": 100, "y": 430},
            ]
            env, _ = call("step09a mutate_graphics_page(place)", "mutate_graphics_page", {
                "project_name": project, "page_name": PAGE_NAME, "operations": place_ops})
            if not env.get("ok"):
                print("FAILED at mutate place batch. Stopping.")
                return 10
            applied = env.get("data", {}).get("applied", [])
            print("  applied: %s" % json.dumps(applied)[:1000], flush=True)
            ans = [row.get("an") for row in applied]
            rect_an, num_pump_an, num_tank_an, num_press_an = ans[0], ans[2], ans[4], ans[6]

            # Bind display_value on the Number objects (rectangle rejects
            # display_value live, ticket #17 Phase M evidence); fill rectangle.
            bind_ops = [
                {"kind": "set_properties", "an": rect_an, "properties": {"fill_color": 5}},
                {"kind": "set_properties", "an": num_pump_an, "properties": {"display_value": "Bool_PumpRun"}},
                {"kind": "set_properties", "an": num_tank_an, "properties": {"display_value": "Real_TankLevel"}},
                {"kind": "set_properties", "an": num_press_an, "properties": {"display_value": "Real_Pressure"}},
            ]
            env, _ = call("step09b mutate_graphics_page(bind display_value)", "mutate_graphics_page", {
                "project_name": project, "page_name": PAGE_NAME, "operations": bind_ops})
            if not env.get("ok"):
                print("FAILED at mutate bind batch. Stopping.")
                return 11
            print("  bind applied: %s warnings=%s" % (json.dumps(env.get("data", {}).get("applied"))[:600],
                                                      env.get("data", {}).get("warnings")), flush=True)

        # 10. Inspect page objects (AN / class list).
        env, _ = call("step10 inspect_graphics_page", "inspect_graphics_page", {
            "project_name": project, "page_name": PAGE_NAME})
        if env.get("ok"):
            d = env.get("data", {})
            print("  page=%s objects=%s" % (d.get("page_name"), json.dumps(d.get("objects", []))[:1500]), flush=True)

        # 11. Preview -> save image bytes to preview.png.
        env, image = call("step11 preview_graphics_page", "preview_graphics_page", {
            "project_name": project, "page_name": PAGE_NAME})
        if not env.get("ok"):
            print("FAILED at preview_graphics_page. Stopping.")
            return 12
        d = env.get("data", {})
        print("  preview data: %s" % json.dumps(d)[:600], flush=True)
        if image is None:
            print("FAILED: preview returned no image content block.")
            return 12
        raw = image.get("data", "")
        raw_bytes, decode_note = decode_preview_data(raw, d)
        print("  preview decode: %s" % decode_note, flush=True)
        with open(PREVIEW_PNG, "wb") as f:
            f.write(raw_bytes)
        bmp_copy = PREVIEW_PNG[:-4] + ".bmp"
        with open(bmp_copy, "wb") as f:
            f.write(raw_bytes)
        print("  SAVED preview: %s (+%s) size=%d mime=%s head=%s" % (
            PREVIEW_PNG, bmp_copy, len(raw_bytes), image.get("mimeType"), raw_bytes[:8]), flush=True)

        # 12. Pack (explicit). Studio Lockout may refuse while Studio runs.
        env, _ = call("step12 pack_project", "pack_project", {"project_name": project})
        if not env.get("ok"):
            print("FAILED at pack_project (code=%s). Stopping before compile." % err_code(env))
            return 13
        print("  pack data: %s" % json.dumps(env.get("data", {}))[:1200], flush=True)

        # 13. Compile (no implicit pack; already packed explicitly above).
        env, _ = call("step13 compile_project", "compile_project", {
            "project_name": project, "pack_first": False})
        if not env.get("ok"):
            print("COMPILE TOOL ERROR (not a ran-and-failed compile). See log.")
            return 14
        d = env.get("data", {})
        print("  COMPILE success=%s pack_first=%s packed=%s" % (
            d.get("success"), d.get("pack_first"), d.get("packed")), flush=True)
        print("  COMPILE diagnostics: %s" % json.dumps(d.get("diagnostics", []), indent=1), flush=True)
        print("  COMPILE raw_text:\n%s" % d.get("raw_text", ""), flush=True)
        if d.get("success"):
            print("RESULT: COMPILE PASSED project=%s" % project, flush=True)
            return 0
        print("RESULT: COMPILE FAILED project=%s (diagnostics above; fix via MCP tools only)" % project, flush=True)
        return 15
    finally:
        client.close()
        print("\n--- TOOL-CALL LOG SUMMARY ---", flush=True)
        for line in LOG:
            print(line, flush=True)


if __name__ == "__main__":
    sys.exit(main())
