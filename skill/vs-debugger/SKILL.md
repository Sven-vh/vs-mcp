---
name: vs-debugger
description: Drive the user's running Visual Studio (2022 or 2026) debugger through the vs-debugger MCP tools (mcp__vs-debugger__*) - set breakpoints, start/step/continue, inspect locals, call stack, threads and watches, evaluate or change variables, read Output/console text, build and read compiler errors. Use whenever a bug should be investigated at runtime in a C/C++/.NET program the user has open in Visual Studio, when the user mentions the VS debugger, breakpoints, stepping, F5/F10/F11, locals, watches or a crash/assert, or asks to "attach" to Visual Studio. Also covers setup and troubleshooting when the tools are missing or cannot connect.
---

# Visual Studio debugger over MCP

The **MCP Debugger** extension runs inside the user's Visual Studio (2022 or 2026) and exposes the debugger to
agents. Claude Code reaches it through the stdio bridge registered as MCP server **`vs-debugger`**
(tools appear as `mcp__vs-debugger__<tool>`). Source, docs and releases: https://github.com/Sven-vh/VsMcpDebugger

Visual Studio is the user's live IDE. Be a polite guest: do not stop their session, delete their
breakpoints, or change program state unless the task needs it; clean up the breakpoints/watches you
added when done (`bp_remove` by id/file:line, `watch_remove all=true`).

## 1. Connect

1. Call `vs_status`. It names the VS instance, the open solution/folder, the debugger state
   (NOT DEBUGGING / RUNNING / BREAK + location), breakpoints, watches and permissions.
2. If it fails, read the message - it says what to do:
   - *No Visual Studio instance with the MCP Debugger extension is running* -> ask the user to start VS
     (the extension autoloads; if VS is running, the extension may not be installed - see step 4).
   - *MCP Debugger is disabled* -> the user turned it off: Tools > MCP Debugger: Enabled, or the
     checkbox in View > Other Windows > MCP Debugger. Ask them; never work around it.
   - *Not permitted: the user has turned off '...'* -> a permission in Tools > Options > MCP Debugger.
3. Several VS instances: `vs_list_instances`, then `vs_select_instance(pid)`. The bridge auto-picks the
   instance whose folder contains the current working directory.
4. Not installed / tools missing (no `mcp__vs-debugger__*`)? Follow "For AI agents > Installing it for your
   user" in the README at https://github.com/Sven-vh/VsMcpDebugger - in short: ask the user to close Visual Studio, then
   `Invoke-WebRequest https://github.com/Sven-vh/VsMcpDebugger/releases/latest/download/Install-VsMcpDebugger.ps1 -OutFile $env:TEMP\Install-VsMcpDebugger.ps1 -UseBasicParsing` and
   `powershell -ExecutionPolicy Bypass -File $env:TEMP\Install-VsMcpDebugger.ps1` (`-SkipVsix` keeps VS open).
   Registered but tools missing: start a new Claude Code session or `/mcp`; check `claude mcp get vs-debugger`.

## 2. Typical session

```
vs_status
bp_add(file="projects/foo/main.cpp", line=48, condition="i == 3")   # relative to the open folder, or absolute
debug_start(mode="run")        # F5: builds the startup project/item, runs to the first breakpoint
                               # mode="step_over" = F10: stop at the first line of main
-> read the report: STATE, Location, Source (-> marks the line), Call stack, Locals, Watch, New debug output
step_over / step_into / step_out (count=N)   |   debug_continue   |   run_to_line(file, line)
set_next_statement(offset=-3) / (line=60)   # drag the yellow arrow: re-run or skip code, nothing executes
get_locals(depth=1) / evaluate("p.x * 2") / watch_add(["total", "data[i]"]) / set_variable("total", "0")
get_callstack -> select_frame(index) to inspect a caller's locals; get_threads -> select_thread(id)
bp_add(data="p.x") (who changes it?) / read_memory("buf", size=64) / exception_settings(action="set", ...)
debug_stop                     # when finished; then remove your breakpoints/watches
```

Every execution tool **waits** for the next break / program end (default ~20 s, `timeout_seconds` to
change) and returns the state, so no polling is needed. On timeout the program keeps running:
`wait_for_break`, `debug_break` (pause), or `get_events(since=N)`.

### Work efficiently (fewer calls, fewer tokens)

Every tool call is a full round trip for you; the debugger itself answers in milliseconds. So:

- **`batch`** whenever you know the next steps: `batch(calls=[{tool:"bp_add",args:{file,line}},
  {tool:"debug_start"}, {tool:"evaluate",args:{expressions:["i","total"]}}])`. Intermediate execution
  steps report briefly; it stops at the first error or when execution needs attention (exception,
  dialog, program exit, timeout) and then shows the current state.
- **`step_until`** instead of repeated step_over + evaluate: `step_until(until="total > 100",
  trace=["i","total"])` or `step_until(line=60)` returns one trace line per step (line, function
  changes, changed values). For thousands of iterations use a conditional breakpoint or a tracepoint
  (`bp_add(log_message="i={i}")` + `get_output(pane="Debug")`) instead.
- **`evaluate(expressions=[...])`** reads many values in one call.
- Stop reports are **deltas** by default (`report="auto"`): `Locals changed (N unchanged, not shown)`
  lists only values that changed since the last report you saw (with `(was ...)`), and
  `Call stack: unchanged` means only the line moved. Pass `report="full"` when you need everything
  again, `report="brief"` when only the location matters. Runtime/CRT frames are collapsed into
  `[external code, N frames]`; paths are relative to the open solution/folder.

## 3. Reading results

- `STATE: BREAK (breakpoint | step complete | exception thrown | unhandled exception | paused)`.
- `STATE: NOT DEBUGGING ... exited with code N` - the program finished; the exit code is reported.
- `Debugging ABORTED: the debugger worker process (msvsmon.exe) crashed` - rare; just restart.
- Locals in break reports are one line each (VS's summary like `{x=3 y=4}`); expand with
  `get_locals(depth=1..3)` or `evaluate(expr, depth=2)`. Values of uninitialized memory are shown but
  never expanded (`[not expanded: unreadable or uninitialized memory]`) - expanding garbage can crash
  the debugger.
- **What the program printed**: `get_console_output`. Console programs: the console window text
  (printf, std::cout, assert messages). No console - a GUI/windowed program, or the window already
  closed - and it automatically returns the Visual Studio **Output window (Debug pane)** instead, with a
  note saying so. That pane always exists while debugging and holds OutputDebugString, tracepoints,
  exceptions and the exit code; printf of a program without a console is not captured anywhere (log via
  OutputDebugString or tracepoints instead). With VS's "Automatically close the console when debugging
  stops" on, console text is gone once the program exits: read it while paused (e.g. a breakpoint on the
  last line of `main`).
  **OutputDebugString**, tracepoints, first-chance exceptions, exit codes: `get_output(pane="Debug")`.
  Build log: `get_output(pane="Build")`; diagnostics: `get_error_list`.

## 4. Edge cases worth knowing

- **Failed C++ assert / abort()**: the program shows an *Abort/Retry/Ignore* box and the tool reports
  `RUNNING, but the debuggee is showing a dialog box`. `debuggee_dialog(action="click", button="Retry")`
  breaks into the debugger at the failing line (report shows the assert line; frames above are CRT).
- **Visual Studio prompts** (`BLOCKED: Visual Studio is showing a modal dialog`): the report includes the
  dialog's text and buttons; answer with `debuggee_dialog(target="vs", action="click", button="No")` or
  `action="close"`, or ask the user. Build-error prompts are answered automatically (No) and the compiler
  errors are returned instead.
- **Build errors**: `debug_start` never launches a stale binary; it returns `Not started: the build
  failed` with `file(line): error Cxxxx: ...` lines. Fix the code and call `debug_start` again.
- **Anchor on code, not line numbers**: `bp_add(file, text="total += data[i]")`, also for `run_to_line`,
  `set_next_statement` and `step_until(text=...)`. The unique line containing the snippet is used
  (whitespace-insensitive); if it occurs several times the error lists the lines - add `line` as a hint and
  the nearest match wins. Use this after editing a file, when line numbers have shifted.
- **Function breakpoints** (`bp_add(function="factorial")`) stop at the opening brace, where C++
  arguments are not yet stored - a condition on an argument there never matches. Use file + line of the
  first statement for conditions.
- **Tracepoints**: `bp_add(file, line, log_message="i={i} total={total}")` logs to the Debug pane without
  stopping.
- **Breakpoint groups**: `bp_add(..., group="physics")`, then `bp_set_enabled(group="physics", enabled=false)`,
  `bp_list(group="physics")`, `bp_remove(group="physics")` act on the whole set at once.
- **Thread/process filter**: `bp_add(file, line, filter="ThreadId = 1234")` (also `ThreadName = worker`,
  `ProcessId = 99`; ids from `get_threads`). Native alternative: `condition="$TID == 1234"`.
- **Data breakpoints** (who overwrites this value?): while paused with the variable in scope,
  `bp_add(data="p.x")` (or `data="&inv.spawn"`, `data="0x..."`, `data_size=1|2|4|8`; default = the type's
  size, at most 8), then `debug_continue`: it breaks right after the write and the report says `Data: p.x = 153 (was 3)`. Native C/C++ only, at most 4
  (hardware), gone when debugging ends.
- **Raw memory**: `read_memory(address="numbers", size=64)` hex dump (`format="i32"|"f32"|"u64"|"ascii"|"utf16"|...`);
  a pointer/array is read where it points, other variables at their own address, `0x...` as is.
  `write_memory(address="&p.x", bytes="2a 00 00 00")` (little-endian) writes and reads back.
- **Break on a thrown exception** (even if caught): `exception_settings(action="set", name="std::runtime_error",
  break_when_thrown=true)` (added to the list if missing) or `name="C++ Exceptions"` for every listed one;
  then `debug_continue` stops at the throw. `exception_settings()` lists groups, `group=`/`name=` filter.
  Set it back to false when done - the setting is the user's.
- **Edit and Continue**: while paused, edit + save the source, `apply_code_changes()`, then step/continue.
  Needs a Debug build with /ZI (C++) and Hot Reload enabled; errors/rude edits are reported.
- `step_over`/`step_into` require break mode (they do not silently start a new session); start with
  `debug_start(mode="step_over")`.
- `run_to_line` to a line that never executes runs on to the next breakpoint or program exit.
- **Moving the yellow arrow** (`set_next_statement`): `offset=-N` goes back to re-run lines, `offset=N` or
  `line=L` jumps ahead to skip them; nothing executes until the next step/continue. Only within the current
  function and with the top frame selected (`select_frame(0)`). Moves into another function or onto the
  function's opening line (prologue) are refused and undone - they would corrupt the stack. The report gives
  the line actually reached (a line without code snaps to the nearest statement). Going back does not undo
  side effects (variables keep their values: reset them with `set_variable` if needed); skipping an
  initialization leaves that variable uninitialized.
- **Open Folder / CMake** (e.g. a test-suite folder with one target per sub-folder): `debug_start` debugs
  the *startup item selected in the VS toolbar* and builds only that target. To debug another target
  without touching the user's selection: `debug_start(exe="<folder>/out/build/x64-Debug/bin/<target>.exe",
  args="...", build=true)`. The selection cannot be changed through the tools - ask the user if needed.
- Paused inside system code (no source) after `debug_break`: `get_callstack`, then `select_frame` on the
  first frame in the user's code, or `step_out`.
- Attach to an already running process: `debug_attach(process_name="game.exe")` or `pid=`; finish with
  `debug_stop(detach=true)` to leave it running.
- **Multithreading**: `get_parallel_stacks` groups all threads by identical call stacks (what is every thread
  doing? deadlocks, worker pools); `evaluate_all_threads("expr")` evaluates one expression in each thread's top
  frame (`frame="source"` = topmost frame with source; the current thread/frame is restored);
  `thread_freeze(thread_id)` / `thread_freeze(thread_id, frozen=false)` keeps a thread suspended while the others
  run (isolate a race) - never freeze the thread you are stepping, and thaw what you froze.
- **Low level**: `get_registers()` (native frames only; `names=["xmm0","@rsp+8"]` for specific ones),
  `get_modules(filter="ucrt")` (which DLLs/paths are loaded, base + size), `list_processes(filter="game")` to
  find a pid for `debug_attach`.
- `vs_execute_command` (any VS command, e.g. `Debug.Exceptions`) is off unless the user enabled it.

## 5. All tools

Session: `vs_status`, `vs_list_instances`, `vs_select_instance`, `get_events`.
Build: `build`, `get_error_list`.
Execution: `debug_start`, `debug_attach`, `debug_stop`, `debug_restart`, `debug_break`, `debug_continue`,
`step_over`, `step_into`, `step_out`, `step_until`, `run_to_line`, `set_next_statement`, `wait_for_break`, `get_location`. Batching: `batch`.
Breakpoints: `bp_add` (also groups, filters, data breakpoints), `bp_remove`, `bp_set_enabled`, `bp_list`,
`exception_settings`.
Inspection: `get_callstack`, `select_frame`, `get_threads`, `select_thread`, `get_locals`, `evaluate`,
`set_variable`, `watch_add`, `watch_remove`, `watch_list`.
Threads/processes: `thread_freeze`, `get_parallel_stacks`, `evaluate_all_threads`, `get_registers`, `get_modules`,
`list_processes`.
`set_variable`, `watch_add`, `watch_remove`, `watch_list`. Memory: `read_memory`, `write_memory`.
Edit and Continue: `apply_code_changes`.
Output: `get_output`, `get_console_output`. Dialogs: `debuggee_dialog`. Escape hatch: `vs_execute_command`.
