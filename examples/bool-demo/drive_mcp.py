#!/usr/bin/env python3
"""Drive the CitechMCP server (stdio JSON-RPC) to build the BoolDemoLive project
in a single uninterrupted MCP pass (no external shell hacks, no Studio restarts).

Stdlib only: subprocess + newline-delimited JSON-RPC frames
(initialize -> notifications/initialized -> tools/list -> tools/call).

Workflow:
  1. diagnose_environment + list_projects
  2. create_project (BoolDemoLive)
  3. provision_standalone_topology (auto-reindexes written DBFs)
  4. provision_io_device (modbus_tcp -> 127.0.0.1:1502, unit 1; auto-reindexes)
  5. bulk_upsert_equipment (Plant -> Plant.Area1 -> Plant.Area1.Pump01; auto-reindexes)
  6. bulk_upsert_variable_tags (Bool_PumpRun, Real_TankLevel, Real_Pressure; auto-reindexes)
  7. create_graphics_page (style-only "tab_style_1" via .ctt fallback; cold-launch settles in-server)
  8. mutate_graphics_page (place primitives + bind display_value/fill_color)
  9. inspect_graphics_page + preview_graphics_page (clean base64 image block -> preview.bmp)
 10. compile_project (pack_first=False -> clean compile with zero F4019 & zero Studio Lockout)
"""
import base64
import json
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
SERVER_EXE = os.path.join(REPO, "src", "CitechMcp.Server", "bin", "x86", "Debug", "net48", "CitechMcp.Server.exe")
PREVIEW_BMP = os.path.join(HERE, "preview.bmp")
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
            raise RuntimeError("server closed stdout (see %s)" % STDERR_LOG)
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
            "clientInfo": {"name": "bool-demo-driver", "version": "2.0"},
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

        # 1. Environment diagnosis
        env, _ = call("step01 diagnose_environment", "diagnose_environment", {})
        studio_running = bool((env.get("data") or {}).get("studio_running")) if env.get("ok") else False

        # 2. Project selection (resumable if BoolDemoLive already exists)
        env, _ = call("step02 list_projects", "list_projects", {})
        project = "BoolDemoLive"
        existing = {str(p.get("name", "")).lower() for p in (env.get("data") or {}).get("projects", [])}
        resume = project.lower() in existing

        if not resume and studio_running:
            print("ABORT: Citect Studio is running before a fresh build (Studio Lockout). Close Studio and re-run.")
            return 3

        tags_present = False
        if resume:
            env, _ = call("step02b query_variable_tags", "query_variable_tags", {
                "project_name": project, "limit": 50})
            if env.get("ok"):
                have = {t.get("name") for t in env.get("data", {}).get("tags", [])}
                tags_present = WANT_TAGS.issubset(have)

        if not resume:
            env, _ = call("step03 create_project", "create_project", {"project_name": project})
            if not env.get("ok"):
                return 4

        if not (resume and tags_present):
            env, _ = call("step04 provision_standalone_topology", "provision_standalone_topology", {
                "project_name": project, "cluster_name": CLUSTER,
                "computer_name": COMPUTER, "dns_name": "localhost"})
            if not env.get("ok"):
                return 5

            env, _ = call("step05 provision_io_device", "provision_io_device", {
                "project_name": project, "preset": "modbus_tcp",
                "io_device_name": IO_DEVICE, "computer_name": COMPUTER,
                "board_name": BOARD, "port_name": PORT,
                "port_overrides": {"OPTIONS": "-I127.0.0.1 -P1502 -T"},
                "unit_overrides": {"ADDR": "1"}})
            if not env.get("ok"):
                return 6

            env, _ = call("step06 bulk_upsert_equipment", "bulk_upsert_equipment", {
                "project_name": project,
                "equipment": [{"name": n, "cluster": CLUSTER} for n in EQUIPMENT]})
            if not env.get("ok"):
                return 7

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
                return 8

        # 8. Graphics page (style-only tab_style_1 resolves via .ctt fallback;
        #    cold-launch ProjectSelect settles automatically inside the server)
        page_preexisted = False
        env, _ = call("step08 create_graphics_page", "create_graphics_page", {
            "project_name": project, "page_name": PAGE_NAME,
            "template_name": "tab_style_1"})
        if not env.get("ok"):
            if err_code(env) == "validation_failed" and "exist" in str((env.get("error") or {}).get("message", "")).lower():
                page_preexisted = True
            else:
                return 9

        # 9. Primitives + bindings
        skip_place = False
        env, _ = call("step09pre inspect_graphics_page", "inspect_graphics_page", {
            "project_name": project, "page_name": PAGE_NAME})
        if env.get("ok") and page_preexisted and env.get("data", {}).get("objects"):
            skip_place = True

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
                return 10
            ans = [row.get("an") for row in env.get("data", {}).get("applied", [])]
            rect_an, num_pump_an, num_tank_an, num_press_an = ans[0], ans[2], ans[4], ans[6]

            bind_ops = [
                {"kind": "set_properties", "an": rect_an, "properties": {"fill_color": 5}},
                {"kind": "set_properties", "an": num_pump_an, "properties": {"display_value": "Bool_PumpRun"}},
                {"kind": "set_properties", "an": num_tank_an, "properties": {"display_value": "Real_TankLevel"}},
                {"kind": "set_properties", "an": num_press_an, "properties": {"display_value": "Real_Pressure"}},
            ]
            env, _ = call("step09b mutate_graphics_page(bind)", "mutate_graphics_page", {
                "project_name": project, "page_name": PAGE_NAME, "operations": bind_ops})
            if not env.get("ok"):
                return 11

        # 10. Preview -> base64 decode to preview.bmp
        env, image = call("step10 preview_graphics_page", "preview_graphics_page", {
            "project_name": project, "page_name": PAGE_NAME})
        if not env.get("ok") or image is None:
            return 12
        raw_bytes = base64.b64decode(image.get("data", ""))
        with open(PREVIEW_BMP, "wb") as f:
            f.write(raw_bytes)
        print("  SAVED preview: %s (%d bytes, mime=%s)" % (PREVIEW_BMP, len(raw_bytes), image.get("mimeType")), flush=True)

        # 11. Compile directly in the same session (all DBF writes auto-reindexed;
        #     no Studio restart or post-graphics pack_project required!)
        env, _ = call("step11 compile_project", "compile_project", {
            "project_name": project, "pack_first": False})
        if not env.get("ok"):
            return 14
        d = env.get("data", {})
        print("  COMPILE success=%s diagnostics=%s" % (d.get("success"), d.get("diagnostics", [])), flush=True)
        return 0 if d.get("success") else 15
    finally:
        client.close()
        print("\n--- TOOL-CALL LOG SUMMARY ---", flush=True)
        for line in LOG:
            print(line, flush=True)


if __name__ == "__main__":
    sys.exit(main())
