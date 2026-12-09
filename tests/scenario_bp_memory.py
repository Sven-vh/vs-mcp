"""Breakpoint groups/filters/data breakpoints, read_memory/write_memory, exception_settings, apply_code_changes."""
from pathlib import Path
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")
EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")
failures = []


def run(c, name, args=None, expect_error=None, expect=None, expect_not=None):
    """expect: a substring, or a tuple of alternatives (any one must be present)."""
    err, text = c.call(name, args or {})
    print(f"=== {name} {args or ''}{'  [ERROR]' if err else ''}")
    print(text)
    print()
    if expect_error is not None and err != expect_error:
        failures.append(f"{name} {args}: expected {'an error' if expect_error else 'success'}")
    if expect:
        options = expect if isinstance(expect, tuple) else (expect,)
        if not any(o in text for o in options):
            failures.append(f"{name} {args}: expected {' or '.join(repr(o) for o in options)} in the result")
    if expect_not and expect_not in text:
        failures.append(f"{name} {args}: did not expect {expect_not!r} in the result")
    return text


sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})

    # --- groups and filters (no debugging needed)
    run(c, "bp_add", {"file": SRC, "line": 112, "group": "main"}, expect_error=False, expect="[group: main]")
    run(c, "bp_add", {"file": SRC, "line": 48, "group": "physics"}, expect_error=False, expect="[group: physics]")
    run(c, "bp_add", {"file": SRC, "line": 58, "group": "physics", "filter": "ThreadName = worker"},
        expect_error=False, expect="filter: ThreadName")
    run(c, "bp_list", {"group": "physics"}, expect="main.cpp:58", expect_not="main.cpp:112")
    run(c, "bp_set_enabled", {"group": "physics", "enabled": False}, expect_error=False, expect="Disabled 2 breakpoint(s)")
    run(c, "bp_list", {}, expect="[off]")
    run(c, "bp_remove", {"group": "physics"}, expect_error=False, expect="Removed 2 breakpoint(s)")
    run(c, "bp_list", {"group": "physics"}, expect="No breakpoints in group")
    run(c, "bp_remove", {"group": "nosuchgroup"}, expect_error=True, expect="Groups: main")
    run(c, "bp_list", {}, expect="[group: main]")

    # Data breakpoints need a paused program.
    run(c, "bp_add", {"data": "p.x"}, expect_error=True, expect="break mode")

    run(c, "debug_start", {"exe": EXE, "build": True}, expect="main.cpp:112")

    # --- memory at line 112: numbers = { 10, 20, 30, 40, 50 }
    run(c, "read_memory", {"address": "numbers", "size": 20}, expect_error=False, expect="0a 00 00 00 14 00 00 00")
    run(c, "read_memory", {"address": "numbers", "size": 20, "format": "i32"}, expect_error=False, expect="10 20 30 40 50")
    run(c, "read_memory", {"address": "&numbers[1]", "size": 4, "format": "u32"}, expect_error=False, expect=": 20")
    run(c, "read_memory", {"address": "p", "size": 8, "format": "i32"}, expect_error=False, expect="3 4")
    run(c, "read_memory", {"address": "0x0", "size": 16}, expect_error=True, expect="not readable")
    run(c, "read_memory", {"address": "numbers", "format": "bogus"}, expect_error=True, expect="Unknown format")

    # --- data breakpoint: pp->x += sum (line 113) changes p.x
    run(c, "bp_add", {"data": "p.x", "group": "data"}, expect_error=False, expect=("p.x @ 0x", "data "))
    run(c, "bp_list", {"group": "data"}, expect="4 bytes")
    run(c, "debug_continue", expect=("main.cpp:113", "main.cpp:114"))
    run(c, "evaluate", {"expression": "p.x"}, expect="= 153")
    run(c, "bp_remove", {"group": "data"}, expect_error=False, expect="Removed 1 breakpoint(s)")

    # --- write_memory, seen by the debugger's evaluator; then restore numbers[0]
    run(c, "write_memory", {"address": "numbers", "bytes": "2A 00 00 00"}, expect_error=False, expect="2a 00 00 00 14 00 00 00")
    run(c, "evaluate", {"expression": "numbers[0]"}, expect="= 42")
    run(c, "write_memory", {"address": "&numbers[0]", "bytes": "0a000000"}, expect_error=False)
    run(c, "evaluate", {"expression": "numbers[0]"}, expect="= 10")
    run(c, "write_memory", {"address": "numbers", "bytes": "xyz"}, expect_error=True, expect="must be hex")

    # --- exception settings: break when the caught std::runtime_error in mayThrow(5) is thrown
    run(c, "exception_settings", {}, expect_error=False, expect="C++ Exceptions")
    run(c, "exception_settings", {"action": "set", "name": "C++ Exceptions", "break_when_thrown": True},
        expect_error=False, expect="break when thrown = on")
    # Types not listed in the group follow its '<All ... not in this list>' default: add this one explicitly.
    run(c, "exception_settings", {"action": "set", "name": "std::runtime_error", "group": "C++ Exceptions", "break_when_thrown": True},
        expect_error=False, expect="std::runtime_error")
    run(c, "exception_settings", {"group": "C++ Exceptions", "name": "runtime_error"}, expect="[x] std::runtime_error")
    run(c, "debug_continue", expect="mayThrow")
    run(c, "get_callstack", {"max_frames": 8}, expect="main.cpp:62")
    run(c, "exception_settings", {"action": "set", "name": "C++ Exceptions", "break_when_thrown": False},
        expect_error=False, expect="break when thrown = off")
    run(c, "exception_settings", {"group": "C++ Exceptions", "name": "runtime_error"}, expect="[ ] std::runtime_error")
    run(c, "exception_settings", {"action": "set", "break_when_thrown": True}, expect_error=True, expect="needs name")

    # --- Edit and Continue with nothing edited: must report, not crash
    run(c, "apply_code_changes", {}, expect_error=False)
    run(c, "get_location")
finally:
    try:
        c.call("exception_settings", {"action": "set", "name": "C++ Exceptions", "break_when_thrown": False})
        run(c, "debug_stop")
        run(c, "bp_remove", {"all": True})
    finally:
        c.close()

print("FAILURES:" if failures else "ALL CHECKS PASSED")
for f in failures:
    print("  " + f)
sys.exit(1 if failures else 0)
