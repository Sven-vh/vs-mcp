"""Threads/processes scenario: parallel stacks, per-thread evaluation, freeze/thaw, registers, modules, processes."""
from pathlib import Path
import re
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")
EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")
failures = []


def run(c, name, args=None, expect_error=None, expect=None):
    err, text = c.call(name, args or {})
    print(f"=== {name} {args or ''}{'  [ERROR]' if err else ''}")
    print(text)
    print()
    if expect_error is not None and err != expect_error:
        failures.append(f"{name} {args}: expected {'an error' if expect_error else 'success'}")
    for e in ([expect] if isinstance(expect, str) else expect or []):
        if e not in text:
            failures.append(f"{name} {args}: expected {e!r} in the result")
    return text


def check(ok, what):
    if not ok:
        failures.append(what)


sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})

    # Not debugging: clear errors; list_processes works anyway.
    run(c, "get_parallel_stacks", expect_error=True, expect="requires break mode")
    run(c, "get_modules", expect_error=True, expect="requires an active debugging session")
    run(c, "list_processes", {"filter": "devenv"}, expect_error=False, expect=["devenv.exe", "[this Visual Studio]", "debug_attach"])
    run(c, "list_processes", {"filter": "no_such_process_xyz"}, expect_error=False, expect="No local process matches")

    run(c, "bp_add", {"file": SRC, "line": 58})                               # *out = acc; in worker(), hit on a worker thread
    report = run(c, "debug_start", {"exe": EXE, "build": True}, expect="main.cpp:58")
    m = re.search(r"^Thread: (\d+)", report, re.M)
    check(m is not None, "debug_start: no 'Thread: <id>' line in the report")
    current = m.group(1) if m else "?"

    threads = run(c, "get_threads", expect_error=False, expect="thread_freeze")
    others = [l.split()[0] for l in threads.splitlines()[1:] if l.startswith("  ") and l.split() and l.split()[0].isdigit()]
    check(len(others) > 0, "get_threads: expected at least one non-current thread (main thread in join)")

    # Parallel stacks: the breaking worker's group is marked current and shows the source line.
    run(c, "get_parallel_stacks", expect_error=False, expect=["Parallel stacks:", "(current)", ">" + current, "main.cpp:58"])
    run(c, "get_parallel_stacks", {"max_frames": 2}, expect_error=False, expect="top 2 frames compared")

    # Evaluate in every thread; the original thread and frame must be restored afterwards.
    text = run(c, "evaluate_all_threads", {"expression": "id"}, expect_error=False, expect="> " + current)
    check(re.search(r"^> " + current + r".*= [12]\s*$", text, re.M) is not None, "evaluate_all_threads: current worker thread should show id = 1 or 2")
    run(c, "evaluate_all_threads", {"expression": "id", "frame": "source"}, expect_error=False, expect="topmost frame with source")
    run(c, "evaluate_all_threads", {}, expect_error=True, expect="'expression' is required")
    run(c, "evaluate_all_threads", {"expression": "id", "frame": "bottom"}, expect_error=True, expect="'frame' must be")
    run(c, "get_location", expect=["Thread: " + current, "main.cpp:58"])
    run(c, "evaluate", {"expression": "acc"}, expect_error=False)                # still in worker's scope

    # Freeze / thaw a non-current thread.
    if others:
        other = others[0]
        run(c, "thread_freeze", {"thread_id": int(other)}, expect_error=False, expect=["frozen:", "Frozen threads (1 of"])
        run(c, "get_threads", expect="[frozen]")
        run(c, "thread_freeze", {"thread_id": int(other)}, expect_error=False, expect="already frozen")
        run(c, "thread_freeze", {"thread_id": int(other), "frozen": False}, expect_error=False, expect=["thawed", "No threads are frozen"])
    run(c, "thread_freeze", {"thread_id": 999999}, expect_error=True, expect="No thread with id 999999")

    # Registers (x64 build), default set and specific names/expressions.
    run(c, "get_registers", expect_error=False, expect=["Registers (x64)", "rip=0x", "rsp=0x", "efl="])
    run(c, "get_registers", {"names": ["rax", "@rsp+8"]}, expect_error=False, expect=["rax=0x", "@rsp+8="])

    # Modules of the debuggee.
    run(c, "get_modules", {"filter": "ucrt"}, expect_error=False, expect=["ucrtbased.dll", "matching 'ucrt'", " 0x"])
    run(c, "get_modules", expect_error=False, expect=["playground.exe", "ntdll.dll"])
    run(c, "get_modules", {"filter": "no_such_module_xyz"}, expect_error=False, expect="(none match)")

    # The debuggee is listed and marked as being debugged.
    run(c, "list_processes", {"filter": "playground"}, expect_error=False, expect=["playground.exe", "[debugging]"])
finally:
    try:
        run(c, "debug_stop")
        run(c, "bp_remove", {"all": True})
    finally:
        c.close()

print("FAILURES:" if failures else "ALL CHECKS PASSED")
for f in failures:
    print("  " + f)
sys.exit(1 if failures else 0)
