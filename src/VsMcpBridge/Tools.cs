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

        /// <summary>Tools whose stop report can be shaped with 'report'.</summary>
        private static readonly HashSet<string> ReportTools = new HashSet<string>
        {
            "debug_start", "debug_restart", "debug_continue", "step_over", "step_into", "step_out", "run_to_line",
            "wait_for_break", "get_location", "debuggee_dialog", "debug_break", "step_until",
        };

        /// <summary>Loaded up front by Claude Code even with tool search on (saves a search round trip on first use).</summary>
        private static readonly HashSet<string> AlwaysLoad = new HashSet<string>
        {
            "vs_status", "bp_add", "debug_start", "step_over", "step_into", "debug_continue", "evaluate", "batch",
        };

        private const string ReportDesc = "Stop report detail: auto (default) = only what changed since the last report (changed locals/watches, call stack only when it changed); full = everything; brief = location + current line only.";

        private static List<Dictionary<string, object>> _all;

        public static List<Dictionary<string, object>> All()
        {
            if (_all != null)
            {
                return _all;
            }

            List<Dictionary<string, object>> tools = Defined();
            tools.AddRange(Extra());
            foreach (Dictionary<string, object> tool in tools)
            {
                string name = (string)tool["name"];
                var props = (Dictionary<string, object>)((Dictionary<string, object>)tool["inputSchema"])["properties"];
                if (ReportTools.Contains(name) && !props.ContainsKey("report"))
                {
                    KeyValuePair<string, object> report = P("report", "string", ReportDesc, new[] { "auto", "full", "brief" });
                    props[report.Key] = report.Value;
                }

                if (AlwaysLoad.Contains(name))
                {
                    tool["_meta"] = new Dictionary<string, object> { ["anthropic/alwaysLoad"] = true };
                }
            }

            return _all = tools;
        }

        public static bool HasReport(string tool) => ReportTools.Contains(tool);

        /// <summary>Agent-efficiency tools (batching, stepping with a trace).</summary>
        private static IEnumerable<Dictionary<string, object>> Extra()
        {
            var callItem = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = new Dictionary<string, object>
                {
                    ["tool"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Tool name, e.g. bp_add, step_over, evaluate." },
                    ["args"] = new Dictionary<string, object> { ["type"] = "object", ["description"] = "That tool's arguments." },
                },
                ["required"] = new[] { "tool" },
            };
            yield return T("batch", "Run several vs-debugger tools in ONE call, in order - use it whenever you already know the next few steps (set breakpoints + start, step + evaluate, stop + clean up). " +
                                    "Execution steps before the last return a brief report (location + line); the last returns the normal report. Stops early at an error (stop_on_error) or when execution needs attention " +
                                    "(exception, dialog, program exit, timeout) and then appends the current state. Example calls: [{\"tool\":\"bp_add\",\"args\":{\"file\":\"main.cpp\",\"line\":48}},{\"tool\":\"debug_start\"},{\"tool\":\"evaluate\",\"args\":{\"expressions\":[\"i\",\"total\"]}}]",
                P("calls", "array", "Steps: objects {\"tool\": name, \"args\": {...}}.", items: callItem),
                P("stop_on_error", "boolean", "Stop at the first failing step (default true)."), Req("calls"));

            yield return T("step_until", "Step repeatedly (F10/F11) until a condition becomes true or a line is reached, and return a compact trace of the path: one line per step with the line number, the function when it changes, and the 'trace' expressions whose values changed. " +
                                         "Replaces dozens of step_over + evaluate calls, e.g. step_until(until=\"total > 100\", trace=[\"i\", \"total\"]). Also stops at breakpoints, exceptions and program exit. Each step costs ~0.1-0.3 s: for thousands of iterations prefer a conditional breakpoint (bp_add condition) or a tracepoint (log_message).",
                P("until", "string", "Stop when this expression is true (non-zero), re-evaluated after every step in the then-current frame."),
                P("line", "integer", "Stop when this line is reached (in 'file', default the current file)."),
                P("file", "string", "File of 'line'."),
                P("trace", "array", "Expressions to record at every step (only changes are printed).", items: new Dictionary<string, object> { ["type"] = "string" }),
                P("step", "string", "over (default, stays in the current function and its callers) or into (also enters called functions).", new[] { "over", "into" }),
                P("max_steps", "integer", "Safety limit (default 200, max 5000)."),
                P("timeout_seconds", "integer", "Max seconds per single step."));
        }

        private static List<Dictionary<string, object>> Defined()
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

                T("bp_add", "Add a breakpoint at file+line (or on a function). Supports conditions, hit counts and tracepoints (log_message). Replaces an existing breakpoint on the same line. Can be set before debugging starts.",
                    P("file", "string", "Source file: absolute, relative to the solution/folder, or a unique file name."),
                    P("line", "integer", "1-based line number."),
                    P("function", "string", "Function name instead of file+line, e.g. sumArray or MyClass::Update. Stops at the opening brace, where C++ arguments may not be initialized yet: put conditions on arguments on a file+line breakpoint at the first statement instead."),
                    P("condition", "string", "Condition expression in the program's language, e.g. i == 3."),
                    P("condition_type", "string", "when_true (default) or when_changed.", new[] { "when_true", "when_changed" }),
                    P("hit_count", "integer", "Break only on this hit count."),
                    P("hit_count_type", "string", "equal (default), greater_or_equal, multiple.", new[] { "equal", "greater_or_equal", "multiple" }),
                    P("log_message", "string", "Make it a tracepoint: message written to the Debug output, e.g. \"i={i} total={total}\"."),
                    P("continue_execution", "boolean", "For tracepoints: keep running after logging (default true)."),
                    P("enabled", "boolean", "Default true.")),
                T("bp_remove", "Remove breakpoint(s) by id (from bp_list), file(+line), function, or all=true.",
                    P("id", "integer", "1-based id from bp_list (ids shift after removal)."),
                    P("file", "string", "Source file."), P("line", "integer", "Line (omit to remove all in file)."),
                    P("function", "string", "Function breakpoint name."), P("all", "boolean", "Remove every breakpoint.")),
                T("bp_set_enabled", "Enable or disable breakpoint(s) without removing them.",
                    P("enabled", "boolean", "true to enable, false to disable."),
                    P("id", "integer", "Id from bp_list."), P("file", "string", "Source file."), P("line", "integer", "Line."),
                    P("function", "string", "Function breakpoint name."), P("all", "boolean", "All breakpoints."), Req("enabled")),
                T("bp_list", "List all breakpoints with id, location, condition, hit count, enabled and bound state."),

                T("get_callstack", "Call stack of the current (or given) thread. '>' marks the selected frame.",
                    P("max_frames", "integer", "Default 50."), P("thread_id", "integer", "Thread id from get_threads (default: current).")),
                T("select_frame", "Make a call-stack frame current, so locals/evaluate/watches use that frame's scope (like double-clicking in the Call Stack window).",
                    P("index", "integer", "0 = top frame (from get_callstack)."), Req("index")),
                T("get_threads", "List threads with id, name and current location. '>' marks the current thread."),
                T("select_thread", "Switch the current thread.", P("thread_id", "integer", "Thread id from get_threads."), Req("thread_id")),

                // --- threads/processes (feature/threads-tools)
                T("thread_freeze", "Freeze (or thaw) a thread so it stays suspended while the others run on debug_continue / steps, like Freeze/Thaw in the Threads window. Use it to isolate a race or deadlock: freeze the other threads, run one, then thaw. Frozen threads show [frozen] in get_threads. Requires break mode. Do not freeze the thread you are about to step.",
                    P("thread_id", "integer", "Thread id from get_threads."),
                    P("frozen", "boolean", "true = freeze (default), false = thaw."), Req("thread_id")),
                T("get_parallel_stacks", "All threads of the debugged process grouped by identical call stacks, like the Parallel Stacks window: per group the thread count, ids/names and the shared stack top-down (function + file:line; runs of frames without source collapsed to [external code]). Use it to see at a glance what every thread is doing (deadlocks, worker pools, who is at a breakpoint). Requires break mode.",
                    P("max_frames", "integer", "Frames read and compared per thread, from the top (default 12, max 100).")),
                T("evaluate_all_threads", "Evaluate one expression in every thread (top frame by default) and list the values per thread, e.g. a thread-local, a loop counter or 'this' of each worker. The current thread and frame are restored afterwards. Threads waiting in system code usually cannot see user variables in their top frame: use frame=\"source\". Requires break mode.",
                    P("expression", "string", "Expression in the program's language."),
                    P("frame", "string", "top (default) = each thread's top frame; source = each thread's topmost frame with source code.", new[] { "top", "source" }),
                    Req("expression")),
                T("get_registers", "CPU registers of the selected frame (native C/C++ only), in hex: x64 rax..r15 rip efl, or x86 eax..eip efl. Pass names for specific registers or register expressions, e.g. [\"xmm0\", \"rsp\", \"@rsp+8\"]. For a caller frame (select_frame) the values are as unwound for that frame. Requires break mode.",
                    P("names", "array", "Optional registers (without @) or expressions to evaluate instead of the default set.", null, new Dictionary<string, object> { ["type"] = "string" })),
                T("get_modules", "Modules (EXE/DLLs) loaded in the debugged process, in load order: name, base address, size, path. Use it to check which DLL version/path was loaded, whether a DLL is loaded at all, or which module an address belongs to (base <= address < base + size). Requires an active debugging session (local processes only).",
                    P("filter", "string", "Only modules whose name or path contains this text (case-insensitive), e.g. ucrt.")),
                T("list_processes", "Local processes that the debugger can attach to: pid, name, main window title, and whether they are already being debugged. Use it to find the pid for debug_attach. Works without a debugging session.",
                    P("filter", "string", "Only processes whose name or window title contains this text (case-insensitive), or with this pid.")),

                T("get_locals", "Locals and arguments of the selected frame, with values and types; structs/arrays/containers expanded to depth.",
                    P("depth", "integer", "Expansion depth (default: setting, normally 1; 0 = top level only)."),
                    P("filter", "string", "Only names containing this text.")),
                T("evaluate", "Evaluate one or more expressions in the selected frame (like QuickWatch), e.g. p.x * 2, numbers[2], *pp, vec.size(), arr,10 (C++ format specifiers work). Pass 'expressions' to read many values in one call. Function calls in the expression run in the debuggee.",
                    P("expression", "string", "Expression in the program's language."),
                    P("expressions", "array", "Several expressions at once, e.g. [\"i\", \"total\", \"data[i]\"] (instead of expression).", items: new Dictionary<string, object> { ["type"] = "string" }),
                    P("depth", "integer", "Expansion depth for structured results.")),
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
