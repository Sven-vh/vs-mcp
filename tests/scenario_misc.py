"""Threads, console while paused, attach/detach, wait=false + wait_for_break, permission gate."""
from pathlib import Path
import subprocess
import sys
import time
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")
EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")

def run(c, name, args=None, keep=None):
    err, text = c.call(name, args or {})
    lines = text.splitlines()
    if keep:
        lines = [l for l in lines if any(k in l for k in keep)]
    print(f"=== {name} {args or ''}{'  [ERROR]' if err else ''}\n" + "\n".join(lines) + "\n")
    return text

sys.stdout.reconfigure(encoding="utf-8")
c = Client()
try:
    run(c, "bp_remove", {"all": True})
    run(c, "bp_add", {"file": SRC, "line": 58})
    run(c, "debug_start", {"wait": False})
    run(c, "wait_for_break", {"timeout_seconds": 30}, ["STATE", "Location", "Thread", "id (", "acc ("])
    threads = run(c, "get_threads")
    run(c, "get_console_output", {"tail_lines": 5})
    other = [l.split()[0] for l in threads.splitlines()[1:] if l.startswith("  ") and l.split()[0].isdigit()]
    if other:
        run(c, "select_thread", {"thread_id": int(other[0])}, ["STATE", "Location", "Thread"])
    run(c, "debug_continue", {}, ["STATE", "Location", "Thread", "id ("])
    run(c, "bp_list")
    run(c, "debug_stop")
    run(c, "bp_remove", {"all": True})

    print("############ attach")
    proc = subprocess.Popen([EXE, "spin"], creationflags=subprocess.CREATE_NEW_CONSOLE)
    time.sleep(1.5)
    run(c, "debug_attach", {"process_name": "mcp_debugger.exe"}, ["Attached", "STATE", "ERROR", "pid"])
    run(c, "debug_break", {}, ["STATE", "Location", "ticks"])
    run(c, "get_callstack", {"max_frames": 8}, [">", "runMode"])
    run(c, "set_variable", {"expression": "keepGoing", "value": "false"})
    run(c, "debug_continue", {"timeout_seconds": 10}, ["STATE", "ended", "exited"])
    try:
        print("spin process exit code:", proc.wait(5))
    except subprocess.TimeoutExpired:
        proc.kill()
        print("spin process still running -> killed")

    print("############ permission gate")
    run(c, "vs_execute_command", {"command": "View.Output"})
finally:
    c.close()
