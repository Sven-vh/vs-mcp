using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using VsMcpDebugger.Options;
using Task = System.Threading.Tasks.Task;

namespace VsMcpDebugger.Debugging
{
    internal sealed partial class DebuggerController
    {
        private enum WaitOutcome
        {
            Stopped,
            Timeout,
            DebuggeeDialog,
            VsDialog,
            NeverStarted,
        }

        private static readonly Dictionary<string, Guid> Engines = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase)
        {
            ["native"] = new Guid("3B476D35-A401-11D2-AAD4-00C04F990171"),
            ["managed"] = new Guid("FB0D4648-F776-4980-95F8-BB7F36EBC1EE"),
            ["coreclr"] = new Guid("2E36F1D4-B23C-435D-AB41-18E608940038"),
        };

        /// <summary>
        /// Runs a debugger action (Go, StepOver, ...) and optionally waits for the next break or
        /// session end. The action is queued to the UI thread rather than awaited inline: if Visual
        /// Studio answers it with a modal prompt, the action blocks inside that prompt, and the wait
        /// loop below (on the thread pool) can still notice and report the dialog.
        /// </summary>
        internal async Task<ToolResult> ExecuteAndWaitAsync(string what, Action<EnvDTE.Debugger> action, bool wait, int timeoutSeconds, Func<Task<ToolResult>> onVsDialog = null)
        {
            await _jtf.SwitchToMainThreadAsync();
            int stopSeq = _stopSeq;
            int runSeq = _runSeq;
            bool wasDesign = Dbg.CurrentMode == dbgDebugMode.dbgDesignMode;
            MarkDebugOutputForNewSession(wasDesign);

            await TaskScheduler.Default;
            JoinableTask actionTask = _jtf.RunAsync(async () =>
            {
                await _jtf.SwitchToMainThreadAsync();
                action(_dte.Debugger);
            });

            if (!wait)
            {
                // Give quick failures (bad state, COM errors) a chance to surface.
                await Task.WhenAny(actionTask.Task, Task.Delay(1500));
                if (actionTask.Task.IsFaulted)
                {
                    return ToolResult.Error(what + " failed: " + Unwrap(actionTask.Task.Exception).Message);
                }

                await _jtf.SwitchToMainThreadAsync();
                return ToolResult.Ok(what + " issued (not waiting).\n" + BuildStateReport(full: false) +
                                     "\nUse wait_for_break or get_events to follow progress.");
            }

            WaitOutcome outcome = await WaitForStopAsync(stopSeq, runSeq, timeoutSeconds, actionTask.Task);
            if (outcome == WaitOutcome.VsDialog && onVsDialog != null)
            {
                ToolResult handled = await onVsDialog();
                if (handled != null)
                {
                    return handled;
                }
            }

            if (actionTask.Task.IsFaulted)
            {
                return ToolResult.Error(what + " failed: " + Unwrap(actionTask.Task.Exception).Message);
            }

            return await DescribeOutcomeAsync(outcome, timeoutSeconds, what);
        }

        /// <summary>
        /// Open Folder (CMake) mode: F5 builds only the startup item, which is what we want, but when
        /// that build fails Visual Studio asks "There were build errors. Would you like to continue and
        /// run the last successful build?". This handler recognises that prompt, declines it (closing
        /// it = No, so nothing stale is launched) and reports the compiler errors instead.
        /// </summary>
        private Func<Task<ToolResult>> CreateF5BuildGuard(PaneCursor buildCursor)
        {
            return async () =>
            {
                await TaskScheduler.Default;
                string title = NativeDialogs.FindModalBlocker(_devenvPid, _mainWindow, out IntPtr hwnd);
                if (title == null || hwnd == IntPtr.Zero)
                {
                    return null;
                }

                // Wording differs by project system: "There were build errors. Would you like to continue
                // and run the last successful build?" / "Build failed. Do you want to continue debugging?"
                NativeDialogs.DialogInfo info = NativeDialogs.DescribeWithUia(hwnd);
                bool buildPrompt = info != null && info.Texts.Any(t =>
                    t.IndexOf("build error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    t.IndexOf("build failed", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!buildPrompt)
                {
                    return null;
                }

                if (NativeDialogs.ClickWithUia(hwnd, "No") == null)
                {
                    NativeDialogs.Close(hwnd);
                }

                for (int i = 0; i < 50 && !NativeDialogs.IsEnabled(_mainWindow); i++)
                {
                    await Task.Delay(100);
                }

                await _jtf.SwitchToMainThreadAsync();
                string text = SafeGet(() => GetPaneText("Build")) ?? "";
                BuildOutcome outcome = AnalyzeBuild(text.Substring(buildCursor.Resolve(text)), null, TimeSpan.Zero, 0, true);
                Events.Add("build", outcome.Summary);
                return ToolResult.Error("Not started: the build failed (declined Visual Studio's 'run the last successful build?' prompt).\n" +
                                        outcome.Report.Replace(" in 0.0s", ""));
            };
        }

        /// <summary>Summary of the build F5 just did in Open Folder mode, or null if it did not build.</summary>
        private string F5BuildSummary(PaneCursor buildCursor)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string text = SafeGet(() => GetPaneText("Build")) ?? "";
            string fresh = text.Substring(buildCursor.Resolve(text));
            if (!BuildFinishedLine.IsMatch(fresh))
            {
                return null;
            }

            return AnalyzeBuild(fresh, null, TimeSpan.Zero, 0, false).Summary.Replace(" in 0.0s", " (F5 build of the startup item)");
        }

        private async Task<WaitOutcome> WaitForStopAsync(int stopSeq, int runSeq, int timeoutSeconds, Task actionTask)
        {
            await TaskScheduler.Default;
            var sw = Stopwatch.StartNew();
            long nextDialogCheck = 600;
            long nextModeCheck = 2500;
            TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(0, timeoutSeconds));

            while (true)
            {
                if (_stopSeq != stopSeq)
                {
                    return WaitOutcome.Stopped;
                }

                if (actionTask != null && actionTask.IsFaulted)
                {
                    return WaitOutcome.Stopped;
                }

                if (sw.Elapsed >= timeout)
                {
                    return WaitOutcome.Timeout;
                }

                if (sw.ElapsedMilliseconds >= nextDialogCheck)
                {
                    nextDialogCheck += 1000;
                    if (McpSettings.Current.DetectDebuggeeDialogs && _runSeq != runSeq && NativeDialogs.FindDialogs(_debuggeePid).Count > 0)
                    {
                        return WaitOutcome.DebuggeeDialog;
                    }

                    if (NativeDialogs.FindModalBlocker(_devenvPid, _mainWindow) != null)
                    {
                        return WaitOutcome.VsDialog;
                    }
                }

                // Safety net for a command that never actually started execution (e.g. Go while
                // already broken was a no-op, or launch failed without raising an event).
                if (sw.ElapsedMilliseconds >= nextModeCheck && (actionTask == null || actionTask.IsCompleted))
                {
                    nextModeCheck += 2000;
                    await _jtf.SwitchToMainThreadAsync();
                    dbgDebugMode mode = Dbg.CurrentMode;
                    await TaskScheduler.Default;
                    if (_runSeq == runSeq && mode != dbgDebugMode.dbgRunMode && _stopSeq == stopSeq)
                    {
                        return WaitOutcome.NeverStarted;
                    }
                }

                await Task.Delay(50);
            }
        }

        private async Task<ToolResult> DescribeOutcomeAsync(WaitOutcome outcome, int timeoutSeconds, string what)
        {
            if (outcome == WaitOutcome.VsDialog)
            {
                await TaskScheduler.Default;
                string title = NativeDialogs.FindModalBlocker(_devenvPid, _mainWindow, out IntPtr modal);
                List<NativeDialogs.DialogInfo> dialogs = NativeDialogs.FindDialogs(_devenvPid);
                if (dialogs.Count == 0 && modal != IntPtr.Zero && NativeDialogs.DescribeWithUia(modal) is NativeDialogs.DialogInfo uia)
                {
                    dialogs.Add(uia);
                }

                var sb = new StringBuilder();
                sb.AppendLine("BLOCKED: Visual Studio is showing a modal dialog: \"" + title + "\".");
                foreach (NativeDialogs.DialogInfo d in dialogs)
                {
                    sb.AppendLine(d.Describe());
                }

                sb.Append("Answer it with debuggee_dialog(target=\"vs\", action=\"click\", button=...), or ask the user to.");
                return ToolResult.Ok(sb.ToString());
            }

            await _jtf.SwitchToMainThreadAsync();
            switch (outcome)
            {
                case WaitOutcome.DebuggeeDialog:
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("RUNNING, but the debuggee is showing a dialog box (it is waiting for an answer):");
                    foreach (NativeDialogs.DialogInfo d in NativeDialogs.FindDialogs(_debuggeePid))
                    {
                        sb.AppendLine(d.Describe());
                    }

                    sb.Append("For a failed assert or abort(), debuggee_dialog(action=\"click\", button=\"Retry\") breaks into the debugger at that line; \"Ignore\" continues, \"Abort\" terminates. " +
                              "Console programs print the assert message (expression, file, line) to stderr: see get_console_output.");
                    return ToolResult.Ok(sb.ToString());
                }

                case WaitOutcome.Timeout:
                    return ToolResult.Ok("No break within " + timeoutSeconds + "s.\n" + BuildStateReport(full: true) +
                                         "\nUse wait_for_break to keep waiting, debug_break to pause, or get_console_output to see program output.");

                case WaitOutcome.NeverStarted:
                    return ToolResult.Ok(what + " did not start execution.\n" + BuildStateReport(full: true));

                default:
                    // The "Exception thrown at ..." line can reach the Debug pane just after the break.
                    dbgEventReason reason = Dbg.CurrentMode == dbgDebugMode.dbgBreakMode ? Dbg.LastBreakReason : dbgEventReason.dbgEventReasonNone;
                    if (reason == dbgEventReason.dbgEventReasonExceptionThrown || reason == dbgEventReason.dbgEventReasonExceptionNotHandled)
                    {
                        for (int i = 0; i < 5 && FindLastExceptionLine() == null; i++)
                        {
                            await Task.Delay(100);
                            await _jtf.SwitchToMainThreadAsync();
                        }
                    }

                    if (Dbg.CurrentMode == dbgDebugMode.dbgDesignMode)
                    {
                        for (int i = 0; i < 20 && !RefreshExitCode(); i++)
                        {
                            await Task.Delay(100);
                            await _jtf.SwitchToMainThreadAsync();
                        }
                    }

                    return ToolResult.Ok(BuildStateReport(full: true));
            }
        }

        private static Exception Unwrap(Exception ex)
        {
            while (ex is AggregateException agg && agg.InnerException != null)
            {
                ex = agg.InnerException;
            }

            return ex;
        }

        // ------------------------------------------------------------------ start / stop

        internal async Task<ToolResult> StartAsync(string mode, bool? build, bool wait, int timeout, string exe, string args, string cwd, string engine)
        {
            await _jtf.SwitchToMainThreadAsync();
            mode = (mode ?? "run").Trim().ToLowerInvariant();
            dbgDebugMode current = Dbg.CurrentMode;

            if (current == dbgDebugMode.dbgRunMode)
            {
                return ToolResult.Error("Already debugging (running). Use debug_break, debug_stop or debug_restart.");
            }

            if (current == dbgDebugMode.dbgBreakMode)
            {
                if (mode == "run")
                {
                    return await ExecuteAndWaitAsync("Continue", d => d.Go(false), wait, timeout);
                }

                return ToolResult.Error("Already debugging (in break mode). Use debug_continue / step_* or debug_restart.");
            }

            string buildReport = null;
            bool doBuild = build ?? McpSettings.Current.BuildBeforeStart;
            bool usesF5Build = IsOpenFolder && string.IsNullOrEmpty(exe) && mode != "no_debug";

            // With exe, building is opt-in (build=true): the exe may not belong to this solution at all.
            if (!string.IsNullOrEmpty(exe) && build == true)
            {
                BuildOutcome outcome = await BuildCoreAsync(Math.Max(timeout, 600));
                if (outcome.Failed)
                {
                    return ToolResult.Error("Not started: the build failed.\n" + outcome.Report);
                }

                buildReport = outcome.Summary;
            }
            else if (doBuild && string.IsNullOrEmpty(exe) && mode != "no_debug" && !usesF5Build)
            {
                BuildOutcome outcome = await BuildCoreAsync(Math.Max(timeout, 600), startupOnly: true);
                if (outcome.Failed)
                {
                    return ToolResult.Error("Not started: the build failed.\n" + outcome.Report);
                }

                buildReport = outcome.Summary;
            }

            await _jtf.SwitchToMainThreadAsync();
            var buildCursor = new PaneCursor();
            buildCursor.Set(SafeGet(() => GetPaneText("Build")) ?? "");
            Func<Task<ToolResult>> guard = usesF5Build ? CreateF5BuildGuard(buildCursor) : null;
            ToolResult result;
            if (!string.IsNullOrEmpty(exe))
            {
                result = await LaunchExecutableAsync(exe, args, cwd, engine, mode, wait, timeout);
            }
            else
            {
                switch (mode)
                {
                    case "run":
                        result = await ExecuteAndWaitAsync("Start debugging (F5)", d => d.Go(false), wait, timeout, guard);
                        break;
                    case "step_over":
                        result = await ExecuteAndWaitAsync("Start with step over (F10)", d => d.StepOver(false), wait, timeout, guard);
                        break;
                    case "step_into":
                        result = await ExecuteAndWaitAsync("Start with step into (F11)", d => d.StepInto(false), wait, timeout, guard);
                        break;
                    case "no_debug":
                        _dte.ExecuteCommand("Debug.StartWithoutDebugging");
                        result = ToolResult.Ok("Started without debugging (Ctrl+F5). The debugger is not attached; breakpoints will not hit.");
                        break;
                    default:
                        return ToolResult.Error("Unknown mode '" + mode + "'. Use run, step_over, step_into or no_debug.");
                }
            }

            if (usesF5Build && !result.IsError)
            {
                await _jtf.SwitchToMainThreadAsync();
                buildReport = F5BuildSummary(buildCursor);
            }

            return buildReport == null || result.IsError ? result : ToolResult.Ok(buildReport + "\n" + result.Text);
        }

        private async Task<ToolResult> LaunchExecutableAsync(string exe, string args, string cwd, string engine, string mode, bool wait, int timeout)
        {
            await _jtf.SwitchToMainThreadAsync();
            string path = Path.GetFullPath(exe);
            if (!File.Exists(path))
            {
                return ToolResult.Error("Executable not found: " + path);
            }

            if (!Engines.TryGetValue(string.IsNullOrEmpty(engine) ? "native" : engine, out Guid engineGuid))
            {
                return ToolResult.Error("Unknown engine '" + engine + "'. Use native, managed or coreclr.");
            }

            var debugger = (IVsDebugger4)await _package.GetServiceAsync(typeof(SVsShellDebugger));
            await _jtf.SwitchToMainThreadAsync();
            if (debugger == null)
            {
                return ToolResult.Error("IVsDebugger4 is not available.");
            }

            string workDir = string.IsNullOrEmpty(cwd) ? Path.GetDirectoryName(path) : cwd;
            var target = new VsDebugTargetInfo4
            {
                dlo = (uint)DEBUG_LAUNCH_OPERATION.DLO_CreateProcess,
                bstrExe = path,
                bstrArg = args ?? "",
                bstrCurDir = workDir,
                guidLaunchDebugEngine = engineGuid,
            };

            // A pending step request is the only way to make a raw launch stop at the entry point:
            // put a one-shot breakpoint on main/wmain when the agent asked for step semantics.
            var temporary = new List<Breakpoint>();
            if (mode == "step_over" || mode == "step_into")
            {
                foreach (string fn in new[] { "main", "wmain", "WinMain", "wWinMain" })
                {
                    try
                    {
                        foreach (Breakpoint b in Dbg.Breakpoints.Add(Function: fn))
                        {
                            temporary.Add(b);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            ToolResult result = await ExecuteAndWaitAsync(
                "Launch " + Path.GetFileName(path),
                _ =>
                {
                    var results = new VsDebugTargetProcessInfo[1];
                    debugger.LaunchDebugTargets4(1, new[] { target }, results);
                },
                wait,
                timeout);

            await _jtf.SwitchToMainThreadAsync();
            foreach (Breakpoint b in temporary)
            {
                try { b.Delete(); } catch { }
            }

            return result;
        }

        internal async Task<ToolResult> AttachAsync(int? pid, string name, bool wait, int timeout)
        {
            await _jtf.SwitchToMainThreadAsync();
            var candidates = new List<EnvDTE.Process>();
            foreach (EnvDTE.Process p in Dbg.LocalProcesses)
            {
                string pname = Path.GetFileName(SafeGet(() => p.Name) ?? "");
                if ((pid.HasValue && p.ProcessID == pid.Value) ||
                    (!pid.HasValue && !string.IsNullOrEmpty(name) &&
                     (pname.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                      Path.GetFileNameWithoutExtension(pname).Equals(name, StringComparison.OrdinalIgnoreCase))))
                {
                    candidates.Add(p);
                }
            }

            if (candidates.Count == 0)
            {
                return ToolResult.Error("No local process matches " + (pid.HasValue ? "pid " + pid : "'" + name + "'") + ".");
            }

            if (candidates.Count > 1)
            {
                return ToolResult.Error("Several processes match '" + name + "'; pass pid instead:\n" +
                    string.Join("\n", candidates.Select(c => "  pid " + c.ProcessID + "  " + c.Name)));
            }

            EnvDTE.Process target = candidates[0];
            target.Attach();
            CaptureDebuggee();
            if (!wait)
            {
                return ToolResult.Ok("Attached to " + Path.GetFileName(target.Name) + " (pid " + target.ProcessID + ").\n" + BuildStateReport(full: false));
            }

            return await WaitForBreakAsync(timeout);
        }

        internal async Task<ToolResult> StopAsync(bool detach)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (Dbg.CurrentMode == dbgDebugMode.dbgDesignMode)
            {
                return ToolResult.Ok("Not debugging; nothing to stop.");
            }

            int seq = _stopSeq;
            if (detach)
            {
                Dbg.DetachAll();
            }
            else
            {
                Dbg.Stop(false);
            }

            await WaitForStopAsync(seq, _runSeq - 1, 15, null);
            await _jtf.SwitchToMainThreadAsync();
            return ToolResult.Ok((detach ? "Detached." : "Stopped.") + "\n" + BuildStateReport(full: false));
        }

        internal async Task<ToolResult> RestartAsync(bool wait, int timeout)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (Dbg.CurrentMode == dbgDebugMode.dbgDesignMode)
            {
                return await StartAsync("run", null, wait, timeout, null, null, null, null);
            }

            return await ExecuteAndWaitAsync("Restart", _ => _dte.ExecuteCommand("Debug.Restart"), wait, timeout);
        }

        internal async Task<ToolResult> BreakAsync(int timeout)
        {
            await _jtf.SwitchToMainThreadAsync();
            dbgDebugMode mode = Dbg.CurrentMode;
            if (mode == dbgDebugMode.dbgBreakMode)
            {
                return ToolResult.Ok("Already in break mode.\n" + BuildStateReport(full: true));
            }

            if (mode == dbgDebugMode.dbgDesignMode)
            {
                return ToolResult.Error("Not debugging.");
            }

            ToolResult r = await ExecuteAndWaitAsync("Break all", d => d.Break(false), true, Math.Max(timeout, 5));
            await _jtf.SwitchToMainThreadAsync();
            if (Dbg.CurrentMode == dbgDebugMode.dbgBreakMode && SafeGet(() => (Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2)?.FileName)?.Length == 0)
            {
                return ToolResult.Ok(r.Text + "\nHint: execution was paused inside code without source (e.g. Sleep or a system DLL). " +
                                     "Use get_threads + select_thread, get_callstack + select_frame, or step_out to get back to your code.");
            }

            return r;
        }

        internal Task<ToolResult> ContinueAsync(bool wait, int timeout) =>
            ResumeAsync("Continue", d => d.Go(false), wait, timeout);

        internal async Task<ToolResult> StepAsync(string kind, int count, bool wait, int timeout)
        {
            count = Math.Max(1, Math.Min(count, 1000));
            Action<EnvDTE.Debugger> step;
            switch (kind)
            {
                case "over": step = d => d.StepOver(false); break;
                case "into": step = d => d.StepInto(false); break;
                case "out": step = d => d.StepOut(false); break;
                default: throw new ToolException("Unknown step kind " + kind);
            }

            await _jtf.SwitchToMainThreadAsync();
            if (Dbg.CurrentMode == dbgDebugMode.dbgDesignMode)
            {
                // Deliberately not F10/F11's "start debugging": if a session ended unexpectedly, an
                // agent's next step would silently relaunch the program.
                return ToolResult.Error("Not debugging" + (_lastSessionEnd != null ? " (" + _lastSessionEnd + ")" : "") +
                                        ". To start and stop at the entry point use debug_start(mode=\"step_over\").");
            }

            ToolResult result = null;
            for (int i = 0; i < count; i++)
            {
                bool last = i == count - 1;
                result = await ResumeAsync("Step " + kind, step, wait || !last, timeout, quiet: !last);
                await _jtf.SwitchToMainThreadAsync();
                if (result.IsError || Dbg.CurrentMode != dbgDebugMode.dbgBreakMode)
                {
                    break;
                }

                // Stop a multi-step early when something other than the step itself happened.
                if (!last && Dbg.LastBreakReason != dbgEventReason.dbgEventReasonStep)
                {
                    await _jtf.SwitchToMainThreadAsync();
                    result = ToolResult.Ok("Stopped after " + (i + 1) + " of " + count + " steps:\n" + BuildStateReport(full: true));
                    break;
                }
            }

            if (kind == "out" && result != null && !result.IsError && result.Text.StartsWith("STATE", StringComparison.Ordinal))
            {
                await _jtf.SwitchToMainThreadAsync();
                string returned = Dbg.CurrentMode == dbgDebugMode.dbgBreakMode ? ReturnValueLine() : null;
                if (returned != null)
                {
                    result = ToolResult.Ok(returned + "\n" + result.Text);
                }
            }

            if (count > 1 && result != null && !result.IsError && result.Text.StartsWith("STATE", StringComparison.Ordinal))
            {
                return ToolResult.Ok("(" + count + " steps)\n" + result.Text);
            }

            return result;
        }

        private async Task<ToolResult> ResumeAsync(string what, Action<EnvDTE.Debugger> action, bool wait, int timeout, bool quiet = false)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, what);
            if (quiet)
            {
                int seq = _stopSeq;
                int runSeq = _runSeq;
                await TaskScheduler.Default;
                JoinableTask t = _jtf.RunAsync(async () =>
                {
                    await _jtf.SwitchToMainThreadAsync();
                    action(_dte.Debugger);
                });
                WaitOutcome outcome = await WaitForStopAsync(seq, runSeq, timeout, t.Task);
                if (t.Task.IsFaulted)
                {
                    return ToolResult.Error(what + " failed: " + Unwrap(t.Task.Exception).Message);
                }

                return outcome == WaitOutcome.Stopped ? ToolResult.Ok("") : await DescribeOutcomeAsync(outcome, timeout, what);
            }

            return await ExecuteAndWaitAsync(what, action, wait, timeout);
        }

        internal async Task<ToolResult> RunToLineAsync(string file, int line, bool wait, int timeout)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (Dbg.CurrentMode == dbgDebugMode.dbgRunMode)
            {
                return ToolResult.Error("The program is running; pause it first (debug_break) or set a breakpoint with bp_add.");
            }

            string path = ResolveSourcePath(file);
            Func<Task<ToolResult>> guard = null;
            if (Dbg.CurrentMode == dbgDebugMode.dbgDesignMode)
            {
                if (IsOpenFolder)
                {
                    var buildCursor = new PaneCursor();
                    buildCursor.Set(SafeGet(() => GetPaneText("Build")) ?? "");
                    guard = CreateF5BuildGuard(buildCursor);
                }
                else if (McpSettings.Current.BuildBeforeStart)
                {
                    BuildOutcome outcome = await BuildCoreAsync(600, startupOnly: true);
                    if (outcome.Failed)
                    {
                        return ToolResult.Error("Not started: the build failed.\n" + outcome.Report);
                    }

                    await _jtf.SwitchToMainThreadAsync();
                }
            }

            MoveCaret(path, line);
            return await ExecuteAndWaitAsync("Run to " + Path.GetFileName(path) + ":" + line, d => d.RunToCursor(false), wait, timeout, guard);
        }

        /// <summary>
        /// Drags the yellow arrow: moves the top frame's instruction pointer to another line without
        /// executing anything. EnvDTE's SetNextStatement does no checks of its own (unlike dragging in
        /// the editor): it happily moves into another function, onto a function's prologue, or applies
        /// a caller frame's line to the top frame, all of which leave a corrupt stack. So the move is
        /// verified afterwards - same function, and the caller frame (= return address / stack layout)
        /// unchanged - and reverted when it is not safe, unless <paramref name="allowUnsafe"/>.
        /// </summary>
        internal async Task<ToolResult> SetNextStatementAsync(string file, int? line, int? offset, bool allowUnsafe)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "set_next_statement");
            if (line.HasValue == offset.HasValue)
            {
                return ToolResult.Error("Pass either 'line' (absolute target line) or 'offset' (relative to the current line: -3 goes back three lines, 2 skips two lines).");
            }

            EnvDTE.Thread thread = Dbg.CurrentThread;
            if (thread == null)
            {
                return ToolResult.Error("No current thread.");
            }

            int frameIndex = CurrentFrameIndex(thread);
            if (frameIndex > 0)
            {
                return ToolResult.Error("Frame #" + frameIndex + " is selected, not the top frame #0 (select_frame, or Visual Studio picked the first frame with source). " +
                                        "Only the top frame's next statement can be moved - Visual Studio would apply the line to the top frame and corrupt the stack. " +
                                        "Call select_frame(index=0) first; if frame #0 has no source, step_out until your code is on top.");
            }

            var frame = Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2;
            string fromFile = SafeGet(() => frame?.FileName) ?? "";
            int fromLine = (int)(SafeGet(() => frame?.LineNumber) ?? 0);
            string fromFunction = SafeGet(() => frame?.FunctionName) ?? "";
            if (fromFile.Length == 0 || fromLine <= 0)
            {
                return ToolResult.Error("The current frame has no source location (e.g. it is inside a system DLL); step_out until you are back in your own code.");
            }

            string path;
            int target;
            if (offset.HasValue)
            {
                if (!string.IsNullOrEmpty(file))
                {
                    return ToolResult.Error("'file' cannot be combined with 'offset' (an offset is relative to the current line).");
                }

                path = fromFile;
                target = fromLine + offset.Value;
            }
            else
            {
                path = string.IsNullOrEmpty(file) ? fromFile : ResolveSourcePath(file);
                target = line.Value;
            }

            if (target < 1)
            {
                return ToolResult.Error("Target line " + target + " is before the start of the file.");
            }

            string fromText = Path.GetFileName(fromFile) + ":" + fromLine;
            string targetText = Path.GetFileName(path) + ":" + target;
            string caller = CallerIdentity(thread);
            try
            {
                MoveCaret(path, target);
                Dbg.SetNextStatement();
            }
            catch (COMException ex)
            {
                return ToolResult.Error("Visual Studio could not move the next statement to " + targetText + ": " + ex.Message +
                                        "\nThe next statement is still " + fromText + ".");
            }

            var now = Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2;
            string toFile = SafeGet(() => now?.FileName) ?? "";
            int toLine = (int)(SafeGet(() => now?.LineNumber) ?? 0);
            string toFunction = SafeGet(() => now?.FunctionName) ?? "";
            bool sameFunction = toFunction == fromFunction && SamePath(toFile, fromFile);
            bool stackIntact = CallerIdentity(Dbg.CurrentThread) == caller;

            string problem = null;
            if (!sameFunction)
            {
                problem = targetText + " is in " + (toFunction.Length > 0 ? toFunction : "another function") + ", not in the current function " + fromFunction +
                          ". The stack frame would still be " + fromFunction + "'s, so locals, arguments and the return address would be garbage.";
            }
            else if (!stackIntact)
            {
                problem = targetText + (toLine != target ? " (resolved to line " + toLine + ")" : "") + " breaks the call stack: it is most likely the function's opening line (its prologue), " +
                          "which would set up the stack frame a second time. Use the first statement inside the function instead.";
            }

            if (problem != null && !allowUnsafe)
            {
                bool restored = false;
                try
                {
                    MoveCaret(fromFile, fromLine);
                    Dbg.SetNextStatement();
                    var back = Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2;
                    restored = SafeGet(() => back?.FunctionName) == fromFunction &&
                               (int)(SafeGet(() => back?.LineNumber) ?? 0) == fromLine &&
                               CallerIdentity(Dbg.CurrentThread) == caller;
                }
                catch (COMException)
                {
                }

                return ToolResult.Error("Refused: " + problem + "\n" +
                                        (restored
                                            ? "The next statement was put back at " + fromText + "; nothing was executed. (allow_unsafe=true forces the move.)"
                                            : "WARNING: the original position " + fromText + " could not be restored exactly; the program state may be invalid - consider debug_restart.") +
                                        "\n" + BuildStateReport(full: false));
            }

            var sb = new StringBuilder();
            sb.Append("Next statement moved from ").Append(fromText).Append(" to ").Append(Path.GetFileName(toFile)).Append(':').Append(toLine);
            if (toLine != target || !SamePath(toFile, path))
            {
                sb.Append(" (line ").Append(target).Append(" has no code of its own; Visual Studio picked the nearest statement)");
            }

            sb.Append(". Nothing was executed.");
            if (sameFunction && toLine < fromLine)
            {
                sb.Append(" Moved back: lines ").Append(toLine).Append('-').Append(fromLine - 1).Append(" will run again on the next step/continue.");
            }
            else if (sameFunction && toLine > fromLine)
            {
                sb.Append(" Moved forward: lines ").Append(fromLine).Append('-').Append(toLine - 1).Append(" are skipped.");
            }

            if (problem != null)
            {
                sb.Append("\nWARNING (allow_unsafe): ").Append(problem);
            }

            return ToolResult.Ok(sb.Append('\n').Append(BuildStateReport(full: false)).ToString());
        }

        /// <summary>Identity of the caller frame (#1): if a move changes it, the stack no longer unwinds the same way.</summary>
        private static string CallerIdentity(EnvDTE.Thread thread)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            StackFrames frames = SafeGet(() => thread?.StackFrames);
            if (frames == null || SafeGet(() => frames.Count) < 2)
            {
                return "";
            }

            return DescribeFrame(SafeGet(() => frames.Item(2)));
        }

        private void MoveCaret(string path, int line)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Window window = _dte.ItemOperations.OpenFile(path, EnvDTE.Constants.vsViewKindTextView);
            window.Activate();
            var selection = (TextSelection)window.Document.Selection;
            selection.GotoLine(line, false);
        }

        internal async Task<ToolResult> WaitForBreakAsync(int timeout)
        {
            await _jtf.SwitchToMainThreadAsync();
            dbgDebugMode mode = Dbg.CurrentMode;
            if (mode == dbgDebugMode.dbgBreakMode)
            {
                return ToolResult.Ok("Already in break mode.\n" + BuildStateReport(full: true));
            }

            if (mode == dbgDebugMode.dbgDesignMode)
            {
                return ToolResult.Ok(BuildStateReport(full: true));
            }

            int seq = _stopSeq;
            WaitOutcome outcome = await WaitForStopAsync(seq, _runSeq - 1, timeout, null);
            return await DescribeOutcomeAsync(outcome, timeout, "Wait");
        }

        // ------------------------------------------------------------------ dialogs

        internal async Task<ToolResult> DialogAsync(string target, string action, string button, bool wait, int timeout)
        {
            await TaskScheduler.Default; // UI Automation below must not run on the UI thread
            bool vs = string.Equals(target, "vs", StringComparison.OrdinalIgnoreCase);
            int pid = vs ? _devenvPid : _debuggeePid;
            if (pid <= 0)
            {
                return ToolResult.Error("No debuggee process is known yet.");
            }

            List<NativeDialogs.DialogInfo> dialogs = NativeDialogs.FindDialogs(pid);
            if (string.IsNullOrEmpty(action) || action.Equals("get", StringComparison.OrdinalIgnoreCase) || action.Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                if (dialogs.Count == 0)
                {
                    IntPtr modalHandle = IntPtr.Zero;
                    string modal = vs ? NativeDialogs.FindModalBlocker(_devenvPid, _mainWindow, out modalHandle) : null;
                    if (modal != null && modalHandle != IntPtr.Zero && NativeDialogs.DescribeWithUia(modalHandle) is NativeDialogs.DialogInfo uia)
                    {
                        return ToolResult.Ok(uia.Describe());
                    }

                    return ToolResult.Ok(modal != null
                        ? "Visual Studio has a modal window open (\"" + modal + "\") whose contents could not be read; try action=close."
                        : "No dialog boxes are open in " + (vs ? "Visual Studio" : "the debuggee") + ".");
                }

                return ToolResult.Ok(string.Join("\n", dialogs.Select(d => d.Describe())));
            }

            bool close = action.Equals("close", StringComparison.OrdinalIgnoreCase);
            if (!close && !action.Equals("click", StringComparison.OrdinalIgnoreCase))
            {
                return ToolResult.Error("action must be 'get', 'click' or 'close'.");
            }

            if (!McpSettings.Current.AllowDialogInteraction)
            {
                return ToolResult.Error("Operating dialogs is disabled (Tools > Options > MCP Debugger > Allow clicking debuggee dialogs).");
            }

            if (close)
            {
                if (dialogs.Count > 0)
                {
                    NativeDialogs.Close(dialogs[0].Handle);
                    return ToolResult.Ok("Sent close to [" + dialogs[0].Title + "] (same as its X button).");
                }

                IntPtr modalHandle = IntPtr.Zero;
                string modal = vs ? NativeDialogs.FindModalBlocker(_devenvPid, _mainWindow, out modalHandle) : null;
                if (modal != null && modalHandle != IntPtr.Zero)
                {
                    NativeDialogs.Close(modalHandle);
                    return ToolResult.Ok("Sent close to Visual Studio window \"" + modal + "\" (same as its X button).");
                }

                return ToolResult.Error("No dialog to close.");
            }

            if (string.IsNullOrEmpty(button))
            {
                return ToolResult.Error("'button' is required for action=click.");
            }

            await _jtf.SwitchToMainThreadAsync();
            int stopSeq = _stopSeq;
            int runSeq = _runSeq - 1;
            foreach (NativeDialogs.DialogInfo d in dialogs)
            {
                if (NativeDialogs.ClickButton(d, button, out string clicked))
                {
                    if (vs || !wait)
                    {
                        return ToolResult.Ok("Clicked '" + clicked + "' on [" + d.Title + "].");
                    }

                    WaitOutcome outcome = await WaitForStopAsync(stopSeq, runSeq, timeout, null);
                    ToolResult r = await DescribeOutcomeAsync(outcome, timeout, "Dialog");
                    return ToolResult.Ok("Clicked '" + clicked + "' on [" + d.Title + "].\n" + r.Text);
                }
            }

            if (vs)
            {
                IntPtr modalHandle = IntPtr.Zero;
                string modal = NativeDialogs.FindModalBlocker(_devenvPid, _mainWindow, out modalHandle);
                if (modal != null && modalHandle != IntPtr.Zero)
                {
                    string clicked = NativeDialogs.ClickWithUia(modalHandle, button);
                    if (clicked != null)
                    {
                        return ToolResult.Ok("Clicked '" + clicked + "' on Visual Studio window \"" + modal + "\".");
                    }

                    NativeDialogs.DialogInfo uia = NativeDialogs.DescribeWithUia(modalHandle);
                    return ToolResult.Error("No button '" + button + "' on \"" + modal + "\"." + (uia != null ? "\n" + uia.Describe() : ""));
                }
            }

            return ToolResult.Error("No button '" + button + "' found. Open dialogs:\n" + string.Join("\n", dialogs.Select(x => x.Describe())));
        }

        internal async Task<ToolResult> DebuggeeInfoAsync()
        {
            await _jtf.SwitchToMainThreadAsync();
            CaptureDebuggee();
            var sb = new StringBuilder();
            sb.Append("{\"pid\":").Append(_debuggeePid)
              .Append(",\"name\":\"").Append((_debuggeeName ?? "").Replace("\\", "\\\\").Replace("\"", "\\\""))
              .Append("\",\"devenvPid\":").Append(_devenvPid)
              .Append(",\"mode\":\"").Append(Dbg.CurrentMode.ToString().Replace("dbg", "").Replace("Mode", "").ToLowerInvariant())
              .Append("\"}");
            return ToolResult.Ok(sb.ToString());
        }
    }
}
