using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Stopwatch = System.Diagnostics.Stopwatch;
using Task = System.Threading.Tasks.Task;

namespace VsMcpDebugger.Debugging
{
    internal sealed partial class DebuggerController
    {
        private static readonly Regex DiagnosticLine = new Regex(
            @"(^|\s)(?<loc>[A-Za-z]:\\[^:()]+\(\d+(,\d+)?\))?\s*:?\s*(fatal )?(?<kind>error|warning)\s+(?<code>[A-Z]+\d+)\s*:",
            RegexOptions.Compiled);

        // Folder (CMake) builds report completion only in the Build pane text.
        private static readonly Regex BuildFinishedLine = new Regex(
            @"(Build All (succeeded|failed)|Rebuild All (succeeded|failed)|Build (succeeded|failed)\.|=+ Build: \d+ succeeded, \d+ failed|=+ Rebuild All: \d+ succeeded, \d+ failed)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex BuildFailedLine = new Regex(
            @"(Build All failed|Rebuild All failed|Build failed\.|=+ (Re)?[Bb]uild( All)?: \d+ succeeded, [1-9]\d* failed)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        internal sealed class BuildOutcome
        {
            public bool Failed;
            public string Summary = "";
            public string Report = "";
        }

        internal async Task<ToolResult> BuildAsync(int timeoutSeconds, bool rebuild)
        {
            BuildOutcome outcome = await BuildCoreAsync(timeoutSeconds, rebuild, startupOnly: false);
            return outcome.Failed ? ToolResult.Error(outcome.Report) : ToolResult.Ok(outcome.Report);
        }

        /// <summary>
        /// Builds and waits. <paramref name="startupOnly"/> (used before debugging a solution) builds
        /// only the startup project(s) and their dependencies, like F5 does, so an unrelated broken
        /// project does not block debugging. Open Folder mode always builds everything here; before
        /// debugging a folder, F5's own build is used instead (see StartAsync).
        /// </summary>
        internal async Task<BuildOutcome> BuildCoreAsync(int timeoutSeconds, bool rebuild = false, bool startupOnly = false)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (Dbg.CurrentMode != dbgDebugMode.dbgDesignMode)
            {
                return new BuildOutcome { Failed = true, Report = "Cannot build while debugging. Stop the session first (debug_stop)." };
            }

            bool openFolder = IsOpenFolder;
            var cursor = new PaneCursor();
            if (openFolder)
            {
                // Open Folder raises no DTE build events, so completion is read from the Build pane.
                // VS clears the pane when a build starts; an identical log (e.g. "ninja: no work to do")
                // would then be indistinguishable from the previous one. Clearing it first makes every
                // line after this point new.
                try
                {
                    FindPane("Build")?.Clear();
                }
                catch
                {
                }
            }

            cursor.Set(SafeGet(() => GetPaneText("Build")) ?? "");
            var sw = Stopwatch.StartNew();

            var projects = new List<string>();
            if (!openFolder && startupOnly && !rebuild)
            {
                if (SafeGet(() => _dte.Solution.SolutionBuild.StartupProjects) is object[] startup)
                {
                    projects.AddRange(startup.OfType<string>());
                }
            }

            bool timedOut = false;
            if (projects.Count > 0)
            {
                string config = SafeGet(() => _dte.Solution.SolutionBuild.ActiveConfiguration.Name) ?? "";
                foreach (string project in projects)
                {
                    int seq = _buildDoneSeq;
                    await _jtf.SwitchToMainThreadAsync();
                    _dte.Solution.SolutionBuild.BuildProject(config, project, false);
                    timedOut |= !await WaitForBuildDoneAsync(seq, cursor, false, timeoutSeconds, sw);
                }
            }
            else
            {
                int seq = _buildDoneSeq;
                string command = rebuild || openFolder ? (rebuild ? "Build.RebuildSolution" : "Build.BuildSolution") : null;
                if (command != null && !await WaitForCommandAvailableAsync(command, Math.Min(timeoutSeconds, 120)))
                {
                    return new BuildOutcome
                    {
                        Failed = true,
                        Summary = "BUILD NOT STARTED: " + command + " is unavailable.",
                        Report = "BUILD NOT STARTED: Visual Studio does not offer " + command + " right now" +
                                 (openFolder ? " - CMake is probably still configuring (Output window, CMake pane). Try again when it is done." : "."),
                    };
                }

                await _jtf.SwitchToMainThreadAsync();
                if (openFolder)
                {
                    // Not Build.BuildAll: invoked through DTE that one also runs a C++ Build Insights
                    // trace and opens an .etl document per build. BuildSolution is the same Build All
                    // without that.
                    _dte.ExecuteCommand(rebuild ? "Build.RebuildSolution" : "Build.BuildSolution");
                }
                else if (rebuild)
                {
                    _dte.ExecuteCommand("Build.RebuildSolution");
                }
                else
                {
                    _dte.Solution.SolutionBuild.Build(false);
                }

                timedOut = !await WaitForBuildDoneAsync(seq, cursor, openFolder, timeoutSeconds, sw);
            }

            await _jtf.SwitchToMainThreadAsync();
            string text = SafeGet(() => GetPaneText("Build")) ?? "";
            string output = text.Substring(cursor.Resolve(text));
            bool? solutionFailed = openFolder ? (bool?)null : SafeGet(() => _dte.Solution.SolutionBuild.LastBuildInfo) != 0;
            BuildOutcome outcome = AnalyzeBuild(output, solutionFailed, sw.Elapsed, timedOut ? timeoutSeconds : 0, true);
            Events.Add("build", outcome.Summary);
            return outcome;
        }

        /// <summary>
        /// Waits until a VS command can run. Right after a CMake folder opens, the build commands stay
        /// unavailable until configuration finishes, and invoking them fails with a bare E_FAIL.
        /// </summary>
        private async Task<bool> WaitForCommandAvailableAsync(string name, int timeoutSeconds)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                await _jtf.SwitchToMainThreadAsync();
                bool available = SafeGet(() => _dte.Commands.Item(name).IsAvailable);
                if (available)
                {
                    return true;
                }

                if (sw.Elapsed.TotalSeconds >= timeoutSeconds)
                {
                    return false;
                }

                await TaskScheduler.Default;
                await Task.Delay(500);
            }
        }

        private async Task<bool> WaitForBuildDoneAsync(int doneSeq, PaneCursor cursor, bool watchPane, int timeoutSeconds, Stopwatch sw)
        {
            await TaskScheduler.Default;
            long started = sw.ElapsedMilliseconds;
            while (true)
            {
                await Task.Delay(250);
                if (_buildDoneSeq != doneSeq && !_buildInProgress)
                {
                    return true;
                }

                if (sw.Elapsed.TotalSeconds > timeoutSeconds)
                {
                    return false;
                }

                if (watchPane && sw.ElapsedMilliseconds - started > 1000)
                {
                    await _jtf.SwitchToMainThreadAsync();
                    string text = SafeGet(() => GetPaneText("Build")) ?? "";
                    await TaskScheduler.Default;
                    if (BuildFinishedLine.IsMatch(text.Substring(cursor.Resolve(text))))
                    {
                        return true;
                    }
                }
            }
        }

        /// <summary>Turns Build pane text into a verdict, the diagnostics, and (on failure) the tail of the log.</summary>
        private static BuildOutcome AnalyzeBuild(string output, bool? solutionFailed, TimeSpan elapsed, int timedOutAfter, bool includeTail)
        {
            List<string> lines = SplitLines(output).ToList();
            List<string> errors = lines.Where(l => DiagnosticLine.IsMatch(l) && DiagnosticLine.Match(l).Groups["kind"].Value == "error").Distinct().ToList();
            List<string> warnings = lines.Where(l => DiagnosticLine.IsMatch(l) && DiagnosticLine.Match(l).Groups["kind"].Value == "warning").Distinct().ToList();

            bool failed = timedOutAfter > 0 || BuildFailedLine.IsMatch(output) || errors.Count > 0 || solutionFailed == true;

            var sb = new StringBuilder();
            string verdict = timedOutAfter > 0 ? "BUILD TIMED OUT after " + timedOutAfter + "s (still building?)" : failed ? "BUILD FAILED" : "BUILD SUCCEEDED";
            string summary = verdict + " in " + elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s: " +
                             errors.Count + " error(s), " + warnings.Count + " warning(s).";
            sb.AppendLine(summary);
            // The first errors are the ones to fix (later ones are often follow-ups); warnings matter
            // less while the build fails. The rest is one get_error_list call away.
            const int maxErrors = 25;
            int maxWarnings = errors.Count > 0 ? 5 : 15;
            foreach (string e in errors.Take(maxErrors))
            {
                sb.Append("  ").AppendLine(e.Trim());
            }

            if (errors.Count > maxErrors)
            {
                sb.AppendLine("  ... " + (errors.Count - maxErrors) + " more error(s) (get_error_list)");
            }

            foreach (string w in warnings.Take(maxWarnings))
            {
                sb.Append("  ").AppendLine(w.Trim());
            }

            if (warnings.Count > maxWarnings)
            {
                sb.AppendLine("  ... " + (warnings.Count - maxWarnings) + " more warning(s)");
            }

            // The log tail only helps when no diagnostic could be parsed (linker/CMake/ninja failures).
            if (includeTail && (timedOutAfter > 0 || (failed && errors.Count == 0)))
            {
                const int tail = 30;
                sb.AppendLine("Build output (last " + Math.Min(tail, lines.Count) + " of " + lines.Count + " lines):");
                foreach (string l in lines.Skip(Math.Max(0, lines.Count - tail)))
                {
                    sb.Append("  ").AppendLine(l);
                }
            }

            return new BuildOutcome { Failed = failed, Summary = summary, Report = sb.ToString().TrimEnd() };
        }
    }
}
