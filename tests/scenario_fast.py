"""Agent-efficiency scenario: delta reports, multi-evaluate, batch, step_until with trace, step_out return value."""
from pathlib import Path
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")
EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")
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
    run(c, "watch_remove", {"all": True})

    # One round trip: breakpoint + start + values.
    run(c, "batch", {"calls": [
        {"tool": "bp_add", "args": {"file": SRC, "line": 46}},
        {"tool": "debug_start", "args": {"exe": EXE, "build": True}},
        {"tool": "evaluate", "args": {"expressions": ["count", "data[0]", "data[4]"]}},
    ]}, expect_error=False, expect=["[1] bp_add", "[2] debug_start", "playground/main.cpp:46", "data[4] (const int) = 50"])

    # Delta report: same frame -> stack unchanged, only changed locals.
    run(c, "get_location", {"report": "full"}, expect="Call stack (top):")
    run(c, "step_over", {}, expect=["Call stack: unchanged", "Locals changed"], absent="exe_common.inl")
    run(c, "step_over", {"report": "brief"}, expect="Location:", absent="Locals")

    # step_until with a trace: run the loop until total > 50.
    run(c, "step_until", {"until": "total > 50", "trace": ["i", "total"]},
        expect_error=False, expect=["condition 'total > 50' is true", "total=60"])
    run(c, "step_until", {"line": 50, "trace": ["total"]}, expect=["reached line 50", "total=150"])

    # step_out shows the return value.
    run(c, "step_out", {}, expect="Returned: 150")

    # Multi-evaluate with one bad expression: not an error overall.
    run(c, "evaluate", {"expressions": ["p.x", "nope_not_a_var"]}, expect_error=False, expect="p.x (int) = 3")

    # Batch stops when execution ends, and reports what was skipped.
    run(c, "bp_remove", {"all": True})
    run(c, "batch", {"calls": [
        {"tool": "debug_continue"},
        {"tool": "evaluate", "args": {"expression": "sum"}},
    ]}, expect=["BATCH STOPPED after 1 of 2", "Not run: evaluate"])

    # Errors stop a batch.
    run(c, "batch", {"calls": [{"tool": "step_over"}, {"tool": "vs_status"}]}, expect_error=True, expect="BATCH STOPPED")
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
