"""Polish scenario: code-text anchors, relative paths, data breakpoint values, compact build output, thread line."""
from pathlib import Path
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")
EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")
ROOT = str(EXAMPLE)
failures = []


def run(c, name, args=None, expect_error=None, expect=None, absent=None):
    err, text = c.call(name, args or {})
    print(f"=== {name} {args or ''}{'  [ERROR]' if err else ''}  ({len(text)} chars)")
    print(text)
    print()
    if expect_error is not None and err != expect_error:
        failures.append(f"{name} {args}: expected {'an error' if expect_error else 'success'}")
    for e in ([expect] if isinstance(expect, str) else expect or []):
        if e not in text:
            failures.append(f"{name} {args}: expected {e!r} in the result")
    for a in ([absent] if isinstance(absent, str) else absent or []):
        if a in text:
            failures.append(f"{name} {args}: did not expect {a!r} in the result")
    return text


sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})

    # Anchors: unique text, ambiguous text (error lists the lines), ambiguous + line hint (nearest wins).
    run(c, "bp_add", {"file": SRC, "text": "pp->x += sum;"}, expect_error=False, expect="playground/main.cpp:113", absent=ROOT)
    run(c, "bp_add", {"file": SRC, "text": "return total;"}, expect_error=False, expect=":50")
    run(c, "bp_add", {"file": SRC, "text": "int32_t acc = 0;"}, expect_error=False, expect=":54")
    run(c, "bp_add", {"file": SRC, "text": "return 1;"}, expect_error=True, expect="occurs on")
    run(c, "bp_add", {"file": SRC, "text": "return 1;", "line": 100}, expect_error=False, expect=":101")
    run(c, "bp_add", {"file": SRC, "text": "no such code here"}, expect_error=True, expect="No line of")
    run(c, "bp_add", {"file": SRC, "text": "total   +=   data[i]"}, expect_error=False, expect=":48")  # whitespace-insensitive
    run(c, "bp_list", {}, absent=ROOT)
    run(c, "bp_remove", {"all": True})

    # Successful build: one summary line, no log tail.
    run(c, "build", {}, expect_error=False, expect="BUILD SUCCEEDED", absent="Build output (last")

    run(c, "bp_add", {"file": SRC, "text": "int32_t sum = sumArray(numbers, 5);"})
    run(c, "debug_start", {"exe": EXE}, expect=["main.cpp:112", "Thread: "])
    run(c, "step_over", {}, absent="Thread: ")                      # same thread: no thread line

    # Data breakpoint: the hit shows the new value and the old one.
    run(c, "bp_add", {"data": "p.x"}, expect_error=False)
    run(c, "debug_continue", {}, expect=["Data: p.x = 153", "(was 3)"])
    run(c, "bp_remove", {"all": True})

    # Text anchors for run_to_line and step_until.
    run(c, "run_to_line", {"file": SRC, "text": "inv.slots.push_back(sum);"}, expect="main.cpp:119")
    run(c, "step_until", {"text": "int32_t caught = 0;", "trace": ["message"]}, expect="reached line 122")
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
