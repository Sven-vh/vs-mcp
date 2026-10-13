"""Main-path scenario: breakpoints, stepping, frames, threads, watches, set_variable, console, exit code."""
from pathlib import Path
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")

def run(c, name, args=None, show=True):
    err, text = c.call(name, args or {})
    print(f"=== {name} {args or ''}{'  [ERROR]' if err else ''}")
    if show:
        print(text)
    print()
    return text

sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})
    run(c, "watch_remove", {"all": True})
    run(c, "bp_add", {"file": SRC, "line": 48, "condition": "i == 3"})
    run(c, "bp_add", {"function": "factorial", "condition": "n == 2"})
    run(c, "bp_add", {"file": SRC, "line": 138, "hit_count": 5})
    run(c, "bp_add", {"file": SRC, "line": 58, "log_message": "worker {id} done acc={acc}"})
    run(c, "bp_list")
    run(c, "watch_add", {"expressions": ["total", "p.x", "sum"]})
    run(c, "debug_start", {"mode": "run"})                    # -> line 48, i == 3
    run(c, "step_over", {"count": 3})
    run(c, "step_out")                                         # back in main, line 112
    run(c, "step_over")                                        # line 113
    run(c, "set_variable", {"expression": "pp->x", "value": "1000"})
    run(c, "bp_set_enabled", {"function": "factorial", "enabled": False})
    run(c, "run_to_line", {"file": SRC, "line": 122})          # forward: inv and message are initialized
    run(c, "get_locals", {"depth": 1, "filter": "inv"})
    run(c, "evaluate", {"expression": "inv.counts", "depth": 2})
    run(c, "evaluate", {"expression": "inv.slots.size() * 10"})
    run(c, "debug_continue")                                   # -> line 138, 5th hit
    run(c, "get_callstack", {"max_frames": 8})
    run(c, "select_frame", {"index": 1})
    run(c, "select_frame", {"index": 0})
    run(c, "get_threads")
    run(c, "get_console_output", {"tail_lines": 10})
    run(c, "get_output", {"pane": "Debug", "contains": "worker"})
    run(c, "bp_list")
    run(c, "debug_continue")                                   # -> program end
    run(c, "get_events", {"max": 30})
    run(c, "get_console_output", {"tail_lines": 5})
finally:
    c.close()
