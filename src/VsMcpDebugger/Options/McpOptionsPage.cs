using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace VsMcpDebugger.Options
{
    /// <summary>
    /// Tools &gt; Options &gt; MCP Debugger &gt; General. Values persist per user. Every save or
    /// apply publishes a fresh <see cref="McpSettings"/> snapshot, which the pipe server and the
    /// debugger controller pick up immediately (no restart needed).
    /// </summary>
    [ComVisible(true)]
    [Guid("B7D4E2A1-3C5F-4A69-8E1D-9F2C7B6A5E43")]
    public sealed class McpOptionsPage : DialogPage
    {
        private const string CatServer = "1. Server";
        private const string CatBehavior = "2. Behavior";
        private const string CatStop = "3. Stop reports";
        private const string CatInspect = "4. Inspection limits";
        private const string CatPermissions = "5. Permissions";
        private const string CatLog = "6. Activity log";

        private static readonly McpSettings Defaults = new McpSettings();

        [Category(CatServer)]
        [DisplayName("Enabled")]
        [Description("Master switch. When off, the named pipe is closed and MCP clients cannot see or control this Visual Studio instance. Also available as Tools > MCP Debugger: Enabled and in the MCP Debugger window.")]
        public bool Enabled { get; set; } = Defaults.Enabled;

        [Category(CatServer)]
        [DisplayName("Instance label")]
        [Description("Optional name shown to agents in vs_list_instances, to tell several Visual Studio instances apart.")]
        public string InstanceLabel { get; set; } = Defaults.InstanceLabel;

        [Category(CatServer)]
        [DisplayName("Offer Claude Code setup")]
        [Description("At startup, when Claude Code is installed but not connected to this extension yet, show a bar offering to register the 'vs-debugger' MCP server and install its skill. The same setup is always available in View > Other Windows > MCP Debugger.")]
        public bool OfferClaudeSetup { get; set; } = Defaults.OfferClaudeSetup;

        [Category(CatBehavior)]
        [DisplayName("Default wait timeout (s)")]
        [Description("How long start/continue/step tools wait for the debugger to break or the program to exit before returning 'still running'. Agents can override per call. Default 20.")]
        public int DefaultWaitSeconds { get; set; } = Defaults.DefaultWaitSeconds;

        [Category(CatBehavior)]
        [DisplayName("Expression evaluation timeout (ms)")]
        [Description("Timeout passed to the expression evaluator for locals, watches and evaluate. Default 5000.")]
        public int EvaluationTimeoutMs { get; set; } = Defaults.EvaluationTimeoutMs;

        [Category(CatBehavior)]
        [DisplayName("Build before start")]
        [Description("When debug_start is called while not debugging, build first and report build errors instead of launching a stale binary (and instead of Visual Studio's 'there were build errors' prompt).")]
        public bool BuildBeforeStart { get; set; } = Defaults.BuildBeforeStart;

        [Category(CatBehavior)]
        [DisplayName("Detect debuggee dialogs")]
        [Description("While waiting for a break, watch for message boxes shown by the debugged process (for example a failed C++ assert: Abort/Retry/Ignore) and report them, so the agent can respond with debuggee_dialog.")]
        public bool DetectDebuggeeDialogs { get; set; } = Defaults.DetectDebuggeeDialogs;

        [Category(CatStop)]
        [DisplayName("Include locals")]
        [Description("Include the current frame's locals in the report returned when the debugger breaks.")]
        public bool IncludeLocalsOnStop { get; set; } = Defaults.IncludeLocalsOnStop;

        [Category(CatStop)]
        [DisplayName("Include watches")]
        [Description("Include the agent's watch expressions (watch_add) in the report returned when the debugger breaks.")]
        public bool IncludeWatchesOnStop { get; set; } = Defaults.IncludeWatchesOnStop;

        [Category(CatStop)]
        [DisplayName("Include new output")]
        [Description("Include new Debug output-pane text written since the previous report.")]
        public bool IncludeOutputOnStop { get; set; } = Defaults.IncludeOutputOnStop;

        [Category(CatStop)]
        [DisplayName("Include call stack")]
        [Description("Include the top few call-stack frames in the break report.")]
        public bool IncludeCallStackOnStop { get; set; } = Defaults.IncludeCallStackOnStop;

        [Category(CatStop)]
        [DisplayName("Source context lines")]
        [Description("Lines of source shown above and below the current line. 0 shows just the current line. Default 3.")]
        public int SourceContextLines { get; set; } = Defaults.SourceContextLines;

        [Category(CatStop)]
        [DisplayName("Locals/watch expand depth")]
        [Description("Expansion depth for locals and watches inside break reports. Default 0: one line per variable with Visual Studio's summary (e.g. {x=3 y=4}), like the collapsed Locals window. Agents call get_locals/evaluate with a depth for more.")]
        public int StopReportDepth { get; set; } = Defaults.StopReportDepth;

        [Category(CatInspect)]
        [DisplayName("Default expand depth")]
        [Description("How many levels of struct members / array elements are expanded for locals and watches when the agent does not specify. 0 = top level only. Default 1.")]
        public int DefaultExpandDepth { get; set; } = Defaults.DefaultExpandDepth;

        [Category(CatInspect)]
        [DisplayName("Max children per value")]
        [Description("Maximum members/elements listed per expanded value. Default 50.")]
        public int MaxChildren { get; set; } = Defaults.MaxChildren;

        [Category(CatInspect)]
        [DisplayName("Max value length")]
        [Description("Longer values are truncated. Default 1000 characters.")]
        public int MaxValueLength { get; set; } = Defaults.MaxValueLength;

        [Category(CatInspect)]
        [DisplayName("Max output characters")]
        [Description("Upper bound on text returned by output tools. Default 20000.")]
        public int MaxOutputChars { get; set; } = Defaults.MaxOutputChars;

        [Category(CatInspect)]
        [DisplayName("Filter debug output noise")]
        [Description("Hide 'Loaded/Unloaded module' and 'thread has exited' lines from Debug output returned to agents.")]
        public bool FilterDebugOutputNoise { get; set; } = Defaults.FilterDebugOutputNoise;

        [Category(CatPermissions)]
        [DisplayName("Allow execution control")]
        [Description("Allow agents to start, stop, restart, attach, pause, continue and step, and to apply code changes (Edit and Continue).")]
        public bool AllowExecutionControl { get; set; } = Defaults.AllowExecutionControl;

        [Category(CatPermissions)]
        [DisplayName("Allow build")]
        [Description("Allow agents to build the solution / folder.")]
        public bool AllowBuild { get; set; } = Defaults.AllowBuild;

        [Category(CatPermissions)]
        [DisplayName("Allow breakpoint edits")]
        [Description("Allow agents to add, remove, enable and disable breakpoints (including data breakpoints) and to change exception settings (break when thrown).")]
        public bool AllowBreakpointEdits { get; set; } = Defaults.AllowBreakpointEdits;

        [Category(CatPermissions)]
        [DisplayName("Allow modifying program state")]
        [Description("Allow set_variable, set_next_statement and write_memory. Note: evaluate can still call functions with side effects.")]
        public bool AllowModifyState { get; set; } = Defaults.AllowModifyState;

        [Category(CatPermissions)]
        [DisplayName("Allow clicking debuggee dialogs")]
        [Description("Allow debuggee_dialog to press buttons on message boxes shown by the debugged program (e.g. Retry on a failed assert).")]
        public bool AllowDialogInteraction { get; set; } = Defaults.AllowDialogInteraction;

        [Category(CatPermissions)]
        [DisplayName("Allow arbitrary VS commands")]
        [Description("Allow vs_execute_command to run any Visual Studio command (e.g. 'Debug.Exceptions', 'Build.RebuildSolution'). Powerful; off by default.")]
        public bool AllowVsCommands { get; set; } = Defaults.AllowVsCommands;

        [Category(CatLog)]
        [DisplayName("Log tool calls")]
        [Description("Show each agent request in the MCP Debugger window.")]
        public bool LogToolCalls { get; set; } = Defaults.LogToolCalls;

        [Category(CatLog)]
        [DisplayName("Max log entries")]
        [Description("Activity log entries kept in the MCP Debugger window. Default 500.")]
        public int MaxLogEntries { get; set; } = Defaults.MaxLogEntries;

        public override void LoadSettingsFromStorage()
        {
            base.LoadSettingsFromStorage();
            Push();
        }

        public override void SaveSettingsToStorage()
        {
            base.SaveSettingsToStorage();
            Push();
        }

        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);
            if (e.ApplyBehavior == ApplyKind.Apply)
            {
                Push();
            }
        }

        /// <summary>Used by the tool window and the Tools menu toggle.</summary>
        internal void SetEnabled(bool enabled)
        {
            Enabled = enabled;
            SaveSettingsToStorage();
        }

        private void Push()
        {
            var s = new McpSettings
            {
                Enabled = Enabled,
                InstanceLabel = InstanceLabel,
                OfferClaudeSetup = OfferClaudeSetup,
                DefaultWaitSeconds = DefaultWaitSeconds,
                EvaluationTimeoutMs = EvaluationTimeoutMs,
                BuildBeforeStart = BuildBeforeStart,
                DetectDebuggeeDialogs = DetectDebuggeeDialogs,
                IncludeLocalsOnStop = IncludeLocalsOnStop,
                IncludeWatchesOnStop = IncludeWatchesOnStop,
                IncludeOutputOnStop = IncludeOutputOnStop,
                IncludeCallStackOnStop = IncludeCallStackOnStop,
                SourceContextLines = SourceContextLines,
                StopReportDepth = StopReportDepth,
                DefaultExpandDepth = DefaultExpandDepth,
                MaxChildren = MaxChildren,
                MaxValueLength = MaxValueLength,
                MaxOutputChars = MaxOutputChars,
                FilterDebugOutputNoise = FilterDebugOutputNoise,
                AllowExecutionControl = AllowExecutionControl,
                AllowBuild = AllowBuild,
                AllowBreakpointEdits = AllowBreakpointEdits,
                AllowModifyState = AllowModifyState,
                AllowDialogInteraction = AllowDialogInteraction,
                AllowVsCommands = AllowVsCommands,
                LogToolCalls = LogToolCalls,
                MaxLogEntries = MaxLogEntries,
            };
            McpSettings.Publish(s);

            // Reflect clamping back into the page.
            DefaultWaitSeconds = s.DefaultWaitSeconds;
            EvaluationTimeoutMs = s.EvaluationTimeoutMs;
            SourceContextLines = s.SourceContextLines;
            DefaultExpandDepth = s.DefaultExpandDepth;
            StopReportDepth = s.StopReportDepth;
            MaxChildren = s.MaxChildren;
            MaxValueLength = s.MaxValueLength;
            MaxOutputChars = s.MaxOutputChars;
            MaxLogEntries = s.MaxLogEntries;
        }
    }
}
