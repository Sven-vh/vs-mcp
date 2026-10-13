"""Edge cases: assert dialog, access violation, unhandled C++ exception, endless loop + pause, exit code, deep stack."""
from pathlib import Path
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")

def run(c, name, args=None, filt=None):
    err, text = c.call(name, args or {})
    print(f"=== {name} {args or ''}{'  [ERROR]' if err else ''}")
    lines = text.splitlines()
    if filt:
        lines = [l for l in lines if any(f in l for f in filt)]
    print("\n".join(lines))
    print()
    return text

KEY = ["STATE", "Location", "Exception", "RUNNING", "BLOCKED", "[", "Buttons", "Clicked", "ended", "exited", "Hint", "ERROR", "No break", "Stopped", "->", "keepGoing", "ticks", "#0", "frames"]

sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})
    run(c, "watch_remove", {"all": True})

    print("############ assert")
    run(c, "debug_start", {"exe": EXE, "args": "assert", "timeout_seconds": 20}, KEY)
    run(c, "debuggee_dialog", {})
    run(c, "debuggee_dialog", {"action": "click", "button": "Retry"}, KEY)
    run(c, "get_callstack", {"max_frames": 8})
    run(c, "debug_stop")

    print("############ crash")
    run(c, "debug_start", {"exe": EXE, "args": "crash"}, KEY)
    run(c, "debug_stop")

    print("############ throw")
    run(c, "debug_start", {"exe": EXE, "args": "throw"}, KEY)
    run(c, "get_events", {"max": 6})
    run(c, "debug_stop")

    print("############ spin")
    run(c, "debug_start", {"exe": EXE, "args": "spin", "timeout_seconds": 3}, KEY)
    run(c, "debug_break", {}, KEY)
    run(c, "get_threads")
    print(run(c, "get_callstack", {"max_frames": 12}))
    run(c, "debug_stop")

    print("############ exit3")
    run(c, "debug_start", {"exe": EXE, "args": "exit3"}, KEY)

    print("############ deep + step_over mode via exe")
    run(c, "bp_add", {"function": "depth", "condition": "level == 0"})
    run(c, "debug_start", {"exe": EXE, "args": "deep"}, KEY)
    run(c, "get_callstack", {"max_frames": 5})
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})
finally:
    c.close()
