"""set_next_statement scenario: move the yellow arrow back and forward, and the moves that must be refused."""
from pathlib import Path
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
    if expect and expect not in text:
        failures.append(f"{name} {args}: expected {expect!r} in the result")
    return text


sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})
    run(c, "bp_add", {"file": SRC, "line": 48, "condition": "i == 3"})
    run(c, "debug_start", {"exe": EXE, "build": True}, expect="main.cpp:48")             # i == 3, total == 60

    # Back: re-run the function body from its first statement.
    run(c, "set_next_statement", {"offset": -2}, expect_error=False, expect="to main.cpp:46")
    run(c, "step_over")                                                       # total = 0 executed again
    run(c, "evaluate", {"expression": "total"}, expect="= 0")

    # Refused: another function, the prologue, a blank line that snaps onto the prologue.
    run(c, "set_next_statement", {"line": 41}, expect_error=True, expect="put back at main.cpp:47")
    run(c, "set_next_statement", {"line": 45}, expect_error=True, expect="prologue")
    run(c, "set_next_statement", {"line": 44}, expect_error=True, expect="put back at main.cpp:47")
    run(c, "get_callstack", {"max_frames": 2}, expect="main.cpp:112  in main")

    # Forward: skip the loop entirely, so sumArray returns 0.
    run(c, "set_next_statement", {"line": 50}, expect_error=False, expect="lines 47-49 are skipped")
    run(c, "step_out")
    run(c, "step_over")                                                       # sum = 0 assigned
    run(c, "evaluate", {"expression": "sum"}, expect="= 0")

    # Caller frame selected (main:114, frame #1 = invoke_main): refused instead of corrupting the stack.
    run(c, "select_frame", {"index": 1})
    run(c, "set_next_statement", {"line": 113}, expect_error=True, expect="Frame #1 is selected")
    run(c, "select_frame", {"index": 0})

    # Argument errors.
    run(c, "set_next_statement", {}, expect_error=True, expect="either 'line'")
    run(c, "set_next_statement", {"line": 1, "offset": 1}, expect_error=True, expect="either 'line'")
    run(c, "set_next_statement", {"offset": 1, "file": SRC}, expect_error=True, expect="cannot be combined")
    run(c, "get_callstack", {"max_frames": 3})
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
