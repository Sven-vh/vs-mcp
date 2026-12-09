using System.Collections.Generic;
using System.Linq;

namespace VsMcpBridge
{
    /// <summary>
    /// MCP tool schemas. Names and argument names must match ToolRouter in the extension; tools in
    /// <see cref="LocalTools"/> are answered by the bridge itself.
    /// </summary>
    internal static class Tools
    {
        public static readonly HashSet<string> LocalTools = new HashSet<string> { "vs_list_instances", "vs_select_instance", "get_console_output" };

        private const string WaitDesc = "Wait for the debugger to break (breakpoint, step done, exception) or the program to end, then return the full state report. Default true.";
        private const string TimeoutDesc = "Seconds to wait when wait=true (default: the user's setting, normally 20). On timeout the program keeps running; use wait_for_break to keep waiting.";

        public const string Instructions =
@"Controls the Visual Studio 2022 debugger of a running VS instance (via the MCP Debugger extension).
Typical flow: vs_status -> bp_add(file, line) -> debug_start(mode='run' | 'step_over') -> read the returned report (location, source, locals, call stack) -> step_over / step_into / step_out / debug_continue -> evaluate / watch_add / set_variable -> debug_stop.
Execution tools (debug_start, debug_continue, step_*, run_to_line) wait until the debugger breaks or the program exits and return the state, so you do not need to poll.
Program output: get_console_output (the console window if the program has one, otherwise automatically the Visual Studio Output window's Debug pane). Any Output pane: get_output(pane='Debug' | 'Build'). Build errors: build / get_error_list.
A failed C++ assert shows an Abort/Retry/Ignore box; the report says so - answer with debuggee_dialog(action='click', button='Retry') to break at the assert.
Several VS instances: vs_list_instances / vs_select_instance. Visual Studio is shared with the user: do not stop their session or remove their breakpoints unless asked.";

        public static List<Dictionary<string, object>> All()
        {
            return new List<Dictionary<string, object>>
            {
                T("vs_list_instances", "List running Visual Studio instances that have the MCP Debugger extension: pid, open solution/folder, enabled state, and which one this session is connected to."),
                T("vs_select_instance", "Connect this session to a specific Visual Studio instance (pid from vs_list_instances).",
                    P("pid", "integer", "devenv.exe process id."), Req("pid")),
                T("vs_status", "Overview of the connected Visual Studio: open solution/folder, debugger state (not debugging / running / break + location), breakpoints, watches, permissions. Good first call."),

                T("build", "Build the solution (or, in Open Folder/CMake mode, Build All) and return success, errors and warnings. Not allowed while debugging.",
                    P("rebuild", "boolean", "Rebuild instead of incremental build."),
                    P("timeout_seconds", "integer", "Max seconds to wait for the build (default 600).")),
                T("get_error_list", "Read Visual Studio's Error List window (build + IntelliSense diagnostics).",
                    P("max", "integer", "Max entries (default 100)."),
                    P("errors_only", "boolean", "Only errors.")),

                T("debug_start", "Start debugging the startup project (solution) or the startup item selected in the toolbar (Open Folder/CMake). mode: run (F5, runs to the first breakpoint), step_over (F10, breaks at the entry point, e.g. the first line of main), step_into (F11), no_debug (Ctrl+F5). Builds the startup project/item first and reports compiler errors instead of launching. To debug a different CMake target without changing the user's selection, pass exe (e.g. <folder>/out/build/x64-Debug/bin/<target>.exe) plus build=true.",
                    P("mode", "string", "run | step_over | step_into | no_debug. Default run.", new[] { "run", "step_over", "step_into", "no_debug" }),
                    P("build", "boolean", "Override the 'build before start' setting. With exe, true builds the whole solution/folder first (default: no build)."),
                    P("wait", "boolean", WaitDesc),
                    P("timeout_seconds", "integer", TimeoutDesc),
                    P("exe", "string", "Optional: absolute path of an executable to launch under the debugger instead of the startup item."),
                    P("args", "string", "Command-line arguments (with exe)."),
                    P("cwd", "string", "Working directory (with exe; default: the exe's folder)."),
                    P("engine", "string", "Debug engine for exe: native (default, C/C++), managed (.NET Framework), coreclr (.NET).", new[] { "native", "managed", "coreclr" })),
                T("debug_attach", "Attach the debugger to a running local process.",
                    P("pid", "integer", "Process id."),
                    P("process_name", "string", "Process name, e.g. game.exe (must be unique)."),
                    P("wait", "boolean", "Wait for a break after attaching. Default false."),
                    P("timeout_seconds", "integer", TimeoutDesc)),
                T("debug_stop", "Stop debugging (terminates a launched program; Shift+F5).",
                    P("detach", "boolean", "Detach instead of terminating (the program keeps running).")),
                T("debug_restart", "Restart the debugging session (Ctrl+Shift+F5).",
                    P("wait", "boolean", WaitDesc), P("timeout_seconds", "integer", TimeoutDesc)),
                T("debug_break", "Pause the running program (Break All). Returns where each thread was; you may land in system code without source.",
                    P("timeout_seconds", "integer", "Seconds to wait for the pause (default 5+).")),
                T("debug_continue", "Continue execution (F5 while in break mode) until the next breakpoint, exception or program end.",
                    P("wait", "boolean", WaitDesc), P("timeout_seconds", "integer", TimeoutDesc)),
                T("step_over", "Step over the current line (F10). Requires break mode; to start debugging at the entry point use debug_start(mode=step_over).",
                    P("count", "integer", "Number of steps (default 1). Stops early if a breakpoint/exception interrupts."),
                    P("wait", "boolean", WaitDesc), P("timeout_seconds", "integer", TimeoutDesc)),
                T("step_into", "Step into the call on the current line (F11). Requires break mode.",
                    P("count", "integer", "Number of steps (default 1)."),
                    P("wait", "boolean", WaitDesc), P("timeout_seconds", "integer", TimeoutDesc)),
                T("step_out", "Run until the current function returns (Shift+F11).",
                    P("count", "integer", "Number of frames to step out of (default 1)."),
                    P("wait", "boolean", WaitDesc), P("timeout_seconds", "integer", TimeoutDesc)),
                T("run_to_line", "Run to a specific source line (Run To Cursor, Ctrl+F10). Works in break mode, or starts debugging when not debugging. If execution never reaches that line (e.g. it is already past it), the program runs on to the next breakpoint or exit.",
                    P("file", "string", "Source file: absolute, relative to the solution/folder, or a unique file name."),
                    P("line", "integer", "1-based line number."),
                    P("wait", "boolean", WaitDesc), P("timeout_seconds", "integer", TimeoutDesc), Req("file", "line")),
                T("set_next_statement", "Move the execution point (drag the yellow arrow, Set Next Statement Ctrl+Shift+F10) to another line of the current function without executing anything: go back to re-run code, or jump ahead to skip it. Give 'line' or 'offset'. Requires break mode and the top frame selected. Moves into another function or onto a function's opening line (prologue) are refused and undone, because they corrupt the stack. The report says the line actually reached (a line without code snaps to the nearest statement) and which lines will re-run or be skipped. Variables keep their current values: going back does not undo side effects, and skipping an initialization leaves the variable uninitialized.",
                    P("line", "integer", "1-based target line (absolute)."),
                    P("offset", "integer", "Instead of line: lines relative to the current one, e.g. -2 = two lines back, 3 = skip three lines."),
                    P("file", "string", "Source file of 'line' (default: the current frame's file). Only for functions whose code spans files."),
                    P("allow_unsafe", "boolean", "Keep a move that leaves the current function or breaks the call stack instead of undoing it (default false; expert use).")),
                T("wait_for_break", "Wait until the running program breaks or ends, then return the state report. Use after a timeout or wait=false.",
                    P("timeout_seconds", "integer", TimeoutDesc)),
                T("get_location", "Full state report: break reason, file:line, function, thread, source around the line, call stack top, locals, watches, new debug output."),

                T("bp_add", "Add a breakpoint at file+line (or on a function), or a data breakpoint (data=..., breaks when that memory changes). Supports conditions, hit counts, tracepoints (log_message), thread/process filters and groups. Replaces an existing breakpoint on the same line. File/function breakpoints can be set before debugging starts.",
                    P("file", "string", "Source file: absolute, relative to the solution/folder, or a unique file name."),
                    P("line", "integer", "1-based line number."),
                    P("function", "string", "Function name instead of file+line, e.g. sumArray or MyClass::Update. Stops at the opening brace, where C++ arguments may not be initialized yet: put conditions on arguments on a file+line breakpoint at the first statement instead."),
                    P("condition", "string", "Condition expression in the program's language, e.g. i == 3. Native code: $TID == 1234 limits it to one thread."),
                    P("condition_type", "string", "when_true (default) or when_changed.", new[] { "when_true", "when_changed" }),
                    P("hit_count", "integer", "Break only on this hit count."),
                    P("hit_count_type", "string", "equal (default), greater_or_equal, multiple.", new[] { "equal", "greater_or_equal", "multiple" }),
                    P("log_message", "string", "Make it a tracepoint: message written to the Debug output, e.g. \"i={i} total={total}\"."),
                    P("continue_execution", "boolean", "For tracepoints: keep running after logging (default true)."),
                    P("enabled", "boolean", "Default true."),
                    P("group", "string", "Put the breakpoint in a named group (e.g. \"physics\"), shown by bp_list; bp_set_enabled/bp_remove/bp_list(group=...) then act on the whole group at once."),
                    P("data", "string", "Data breakpoint instead of file/line/function: break right after the program changes this memory. A variable or member (p.x, watched at its address), an address expression (&inv.spawn, ptr) or an address (0x...). Native C/C++ only; must be set in break mode with the variable in scope; removed when debugging ends; at most 4 at a time (hardware). Find who overwrites a value."),
                    P("data_size", "integer", "Bytes watched by a data breakpoint: 1, 2, 4 or 8 (default: the size of the expression's type, at most 8)."),
                    P("filter", "string", "Only break in matching threads/processes (Visual Studio's breakpoint Filter): e.g. \"ThreadId = 1234\", \"ThreadName = worker\", \"ProcessId = 99\", \"ProcessName = game.exe\"; combine with &, ||, !. Thread ids from get_threads.")),
                T("bp_remove", "Remove breakpoint(s) by id (from bp_list), file(+line), function, group, or all=true.",
                    P("id", "integer", "1-based id from bp_list (ids shift after removal)."),
                    P("file", "string", "Source file."), P("line", "integer", "Line (omit to remove all in file)."),
                    P("function", "string", "Function breakpoint name."), P("all", "boolean", "Remove every breakpoint."),
                    P("group", "string", "Remove every breakpoint of this group (bp_add group=...).")),
                T("bp_set_enabled", "Enable or disable breakpoint(s) without removing them, e.g. a whole group at once (group=\"physics\").",
                    P("enabled", "boolean", "true to enable, false to disable."),
                    P("id", "integer", "Id from bp_list."), P("file", "string", "Source file."), P("line", "integer", "Line."),
                    P("function", "string", "Function breakpoint name."), P("all", "boolean", "All breakpoints."),
                    P("group", "string", "All breakpoints of this group."), Req("enabled")),
                T("bp_list", "List breakpoints with id, location (or data address), [group], condition, filter, hit count, enabled and bound state.",
                    P("group", "string", "Only breakpoints of this group (ids stay the global ones).")),

                // --- memory/exceptions (feature/bp-memory-tools)
                T("read_memory", "Read raw memory of the paused program (like the Memory window): a hex dump with 16 bytes per line \"address: bytes  |ascii|\", or typed values / a string. Use it to inspect buffers, struct layout, padding, corrupted memory, or bytes behind a pointer. Requires break mode.",
                    P("address", "string", "A number (0x... or decimal) or an expression: a pointer or array is read where it points (ptr, numbers, &inv.spawn); any other variable at its own address (p reads the bytes of p). For an integer that holds an address use (void*)value."),
                    P("size", "integer", "Bytes to read (default 256, max 4096). Unreadable pages end the read; the result says how many bytes were readable."),
                    P("format", "string", "hex (default), i8/u8/i16/u16/i32/u32/i64/u64/f32/f64 (values per 16-byte line), ascii or utf16 (a string up to the first NUL).",
                        new[] { "hex", "i8", "u8", "i16", "u16", "i32", "u32", "i64", "u64", "f32", "f64", "ascii", "utf16" }),
                    Req("address")),
                T("write_memory", "Write raw bytes into the paused program's memory, then read them back and show the result. Little-endian: the int 42 is \"2a 00 00 00\". For a single variable set_variable is simpler. Requires break mode.",
                    P("address", "string", "Same as read_memory: a number (0x...) or an expression (ptr, &var, array, or a variable = its own address)."),
                    P("bytes", "string", "Hex bytes, spaces optional: \"DE AD BE EF\", \"deadbeef\", \"0x2a 0 0 0\". At most 4096."),
                    Req("address", "bytes")),
                T("exception_settings", "Read or change which exceptions break the debugger when thrown (Visual Studio's Exception Settings window). Thrown exceptions that are caught normally do not stop the program; turn break_when_thrown on to stop right at the throw (first chance), then debug_continue. list: groups with counts; with group or name: the matching exceptions and their state. set: an exception (added to the list if missing, e.g. std::runtime_error) or a whole group.",
                    P("action", "string", "list (default) or set.", new[] { "list", "set" }),
                    P("group", "string", "Exception group, e.g. \"C++ Exceptions\", \"Common Language Runtime Exceptions\", \"Win32 Exceptions\" (aliases: c++, clr, win32). For list: only this group; for set: where name is looked up / added."),
                    P("name", "string", "list: only exceptions whose name contains this. set: an exact exception name (std::runtime_error, System.NullReferenceException, 0xC0000005 for Win32) or a group name (applies to every exception listed in the group)."),
                    P("break_when_thrown", "boolean", "For set: true = break when thrown, false = only break when unhandled (the default)."),
                    P("max", "integer", "For list: max exceptions shown (default 100).")),
                T("apply_code_changes", "Edit and Continue (Alt+F10): apply source edits to the paused program without restarting. Flow: while paused, edit and save the source file, call apply_code_changes, then step/continue to run the new code (the current function keeps running until left; set_next_statement can re-run lines). Reports success, 'nothing to apply', or the compile errors / rude-edit message. Requires break mode, a Debug build with Edit and Continue (C++: /ZI), and Hot Reload/Edit and Continue enabled in Tools > Options > Debugging.",
                    P("timeout_seconds", "integer", "Max seconds to wait for the changes to compile and apply (default 60).")),

                T("get_callstack", "Call stack of the current (or given) thread. '>' marks the selected frame.",
                    P("max_frames", "integer", "Default 50."), P("thread_id", "integer", "Thread id from get_threads (default: current).")),
                T("select_frame", "Make a call-stack frame current, so locals/evaluate/watches use that frame's scope (like double-clicking in the Call Stack window).",
                    P("index", "integer", "0 = top frame (from get_callstack)."), Req("index")),
                T("get_threads", "List threads with id, name and current location. '>' marks the current thread."),
                T("select_thread", "Switch the current thread.", P("thread_id", "integer", "Thread id from get_threads."), Req("thread_id")),
                T("get_locals", "Locals and arguments of the selected frame, with values and types; structs/arrays/containers expanded to depth.",
                    P("depth", "integer", "Expansion depth (default: setting, normally 1; 0 = top level only)."),
                    P("filter", "string", "Only names containing this text.")),
                T("evaluate", "Evaluate an expression in the selected frame (like QuickWatch), e.g. p.x * 2, numbers[2], *pp, vec.size(), arr,10 (C++ format specifiers work). Function calls in the expression run in the debuggee.",
                    P("expression", "string", "Expression in the program's language."),
                    P("depth", "integer", "Expansion depth for structured results."), Req("expression")),
                T("set_variable", "Assign a new value to a variable/member/element in the selected frame (like editing a value in Locals/Watch).",
                    P("expression", "string", "Assignable expression, e.g. p.x or numbers[2]."),
                    P("value", "string", "New value as an expression, e.g. 42 or -1 or 'a'."), Req("expression", "value")),

                T("watch_add", "Add expressions to the agent watch list. Watches are evaluated in every break report and in watch_list, and shown in the VS 'MCP Debugger' window.",
                    P("expressions", "array", "Expressions to watch.", null, new Dictionary<string, object> { ["type"] = "string" }),
                    P("expression", "string", "A single expression (alternative to expressions).")),
                T("watch_remove", "Remove watches by expression, 1-based index, or all=true.",
                    P("expression", "string", "Exact expression."), P("index", "integer", "1-based index from watch_list."), P("all", "boolean", "Clear the list.")),
                T("watch_list", "Evaluate and list all watches (values in break mode only).",
                    P("depth", "integer", "Expansion depth.")),

                T("get_output", "Read a Visual Studio Output window pane: 'Debug' (OutputDebugString, exceptions, exit codes, tracepoints) or 'Build', etc. Unknown pane names list the available ones.",
                    P("pane", "string", "Pane name, default Debug."),
                    P("tail_lines", "integer", "Return only the last N lines (default 200; 0 = all)."),
                    P("since_last", "boolean", "Only text added since the previous get_output call for this pane."),
                    P("filter_noise", "boolean", "Hide module load/unload and thread exit lines (default: on for Debug)."),
                    P("contains", "string", "Only lines containing this text.")),
                T("get_console_output", "Read what the debugged program printed. Console programs: the console window text (stdout/stderr, printf / std::cout), also after exit while Visual Studio keeps the window open. No console (GUI/windowed program, or the window already closed): automatically falls back to the Visual Studio Output window's Debug pane (OutputDebugString, tracepoints, exceptions, exit code) and says so - printf of a program without a console is not captured anywhere.",
                    P("tail_lines", "integer", "Last N lines (default 100; 0 = whole buffer).")),
                T("get_events", "Debugger event log: breaks, exceptions (first-chance and unhandled), session start/end with exit codes, builds. Poll with since=last_seq while the program runs.",
                    P("since", "integer", "Only events after this sequence number."),
                    P("max", "integer", "Max events (default 100).")),
                T("debuggee_dialog", "List or click buttons of message boxes shown by the debugged program (e.g. a failed C++ assert: Abort/Retry/Ignore; Retry breaks into the debugger) or by Visual Studio itself (target=vs).",
                    P("action", "string", "get (default), click (press a button), or close (like the window's X; also works for Visual Studio's own WPF dialogs).", new[] { "get", "click", "close" }),
                    P("button", "string", "Button text for click, e.g. Retry, Ignore, Abort, OK, Yes, No."),
                    P("target", "string", "debuggee (default) or vs.", new[] { "debuggee", "vs" }),
                    P("wait", "boolean", "After clicking in the debuggee, wait for the resulting break (default true)."),
                    P("timeout_seconds", "integer", TimeoutDesc)),
                T("vs_execute_command", "Run any Visual Studio command by name, e.g. Debug.Exceptions, Build.RebuildSolution, Debug.DeleteAllBreakpoints, View.Output. Disabled unless the user enables 'Allow arbitrary VS commands'.",
                    P("command", "string", "Command name (as in Tools > Options > Keyboard)."),
                    P("args", "string", "Optional command arguments."), Req("command")),
            };
        }

        // ------------------------------------------------------------------ schema helpers

        private sealed class Required
        {
            public string[] Names;
        }

        private static Required Req(params string[] names) => new Required { Names = names };

        private static KeyValuePair<string, object> P(string name, string type, string description, string[] enumValues = null, Dictionary<string, object> items = null)
        {
            var schema = new Dictionary<string, object> { ["type"] = type, ["description"] = description };
            if (enumValues != null)
            {
                schema["enum"] = enumValues;
            }

            if (items != null)
            {
                schema["items"] = items;
            }

            return new KeyValuePair<string, object>(name, schema);
        }

        private static Dictionary<string, object> T(string name, string description, params object[] parts)
        {
            var props = new Dictionary<string, object>();
            string[] required = new string[0];
            foreach (object part in parts)
            {
                if (part is KeyValuePair<string, object> kv)
                {
                    props[kv.Key] = kv.Value;
                }
                else if (part is Required r)
                {
                    required = r.Names;
                }
            }

            var schema = new Dictionary<string, object> { ["type"] = "object", ["properties"] = props };
            if (required.Length > 0)
            {
                schema["required"] = required.ToArray();
            }

            return new Dictionary<string, object>
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema,
            };
        }
    }
}
