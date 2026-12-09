"""Latency + output-size benchmark of common agent calls (run against a VS instance with the example open).

  VSMCP_PID=<exp pid> VSMCP_BRIDGE=../artifacts/bridge/VsMcpBridge.exe python bench.py
"""
from pathlib import Path
import sys
import time
from mcp_call import Client

EXAMPLE = Path(__file__).resolve().parent.parent / "example"
SRC = str(EXAMPLE / "playground" / "main.cpp")
EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")
rows = []


def timed(c, name, args=None, label=None):
    t = time.perf_counter()
    err, text = c.call(name, args or {})
    ms = (time.perf_counter() - t) * 1000
    rows.append((label or name, ms, len(text), err))
    return text


sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    timed(c, "debug_stop")
    timed(c, "bp_remove", {"all": True})
    timed(c, "vs_status")
    timed(c, "bp_add", {"file": SRC, "line": 112})
    timed(c, "debug_start", {"exe": EXE, "build": False}, "debug_start->bp")
    timed(c, "step_over", {}, "step_over #1")
    timed(c, "step_over", {}, "step_over #2")
    timed(c, "step_over", {"count": 5}, "step_over count=5")
    timed(c, "get_location")
    timed(c, "get_locals", {"depth": 1})
    timed(c, "evaluate", {"expression": "p.x"})
    timed(c, "evaluate", {"expression": "inv", "depth": 2}, "evaluate inv depth2")
    timed(c, "get_callstack")
    timed(c, "get_threads")
    timed(c, "bp_list")
    timed(c, "get_output", {"pane": "Debug", "tail_lines": 20})
    timed(c, "debug_continue", {}, "continue->exit")
finally:
    c.close()

total_ms = sum(r[1] for r in rows)
total_chars = sum(r[2] for r in rows)
for label, ms, chars, err in rows:
    print(f"{label:24s} {ms:8.0f} ms {chars:7d} chars{'  ERR' if err else ''}")
print(f"{'TOTAL':24s} {total_ms:8.0f} ms {total_chars:7d} chars")
