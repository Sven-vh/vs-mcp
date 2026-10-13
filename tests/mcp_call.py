"""Tiny MCP stdio client for exercising VsMcpBridge.exe the way Claude Code does.

  python mcp_call.py list                      -> tools/list (names only)
  python mcp_call.py vs_status
  python mcp_call.py bp_add '{"file": "main.cpp", "line": 15}'
  python mcp_call.py --seq "vs_status" "bp_list" ...   -> several calls in one session

Environment: VSMCP_BRIDGE overrides the bridge path; VSMCP_PID pins the VS instance.
"""
import json
import os
import subprocess
import sys

BRIDGE = os.environ.get("VSMCP_BRIDGE", os.path.join(os.environ["LOCALAPPDATA"], "VsMcpDebugger", "bridge", "VsMcpBridge.exe"))


class Client:
    def __init__(self):
        self.p = subprocess.Popen([BRIDGE], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8", bufsize=1)
        self.next_id = 0
        init = self.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "test", "version": "0"}})
        assert init["result"]["serverInfo"]["name"] == "vs-debugger", init
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}) + "\n")

    def request(self, method, params):
        self.next_id += 1
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": self.next_id, "method": method, "params": params}) + "\n")
        self.p.stdin.flush()
        while True:
            line = self.p.stdout.readline()
            if not line:
                raise RuntimeError("bridge exited")
            msg = json.loads(line)
            if msg.get("id") == self.next_id:
                return msg

    def call(self, name, args=None):
        msg = self.request("tools/call", {"name": name, "arguments": args or {}})
        if "error" in msg:
            return True, "JSON-RPC error: " + json.dumps(msg["error"])
        res = msg["result"]
        return res.get("isError", False), "\n".join(c["text"] for c in res["content"])

    def close(self):
        self.p.stdin.close()
        self.p.wait(10)


def parse(spec):
    name, _, rest = spec.partition(" ")
    return name, (json.loads(rest) if rest.strip() else {})


def main(argv):
    c = Client()
    try:
        if argv and argv[0] == "list":
            tools = c.request("tools/list", {})["result"]["tools"]
            print(len(tools), "tools:", ", ".join(t["name"] for t in tools))
            return
        if argv and argv[0] == "--seq":
            calls = [parse(s) for s in argv[1:]]
        else:
            calls = [(argv[0], json.loads(argv[1]) if len(argv) > 1 else {})]
        for name, args in calls:
            is_error, text = c.call(name, args)
            print(f"=== {name} {json.dumps(args) if args else ''}{'  [ERROR]' if is_error else ''}")
            print(text)
            print()
    finally:
        c.close()


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main(sys.argv[1:])
