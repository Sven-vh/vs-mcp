using System;

namespace VsMcpDebugger.Options
{
    /// <summary>
    /// Immutable snapshot of the user's settings. Swapped atomically by the options page, so the
    /// pipe threads can read <see cref="Current"/> without locking.
    /// </summary>
    internal sealed class McpSettings
    {
        public bool Enabled { get; set; } = true;
        public string InstanceLabel { get; set; } = "";
        public bool OfferClaudeSetup { get; set; } = true;

        public int DefaultWaitSeconds { get; set; } = 20;
        public int EvaluationTimeoutMs { get; set; } = 5000;
        public bool BuildBeforeStart { get; set; } = true;
        public bool DetectDebuggeeDialogs { get; set; } = true;

        public bool IncludeLocalsOnStop { get; set; } = true;
        public bool IncludeWatchesOnStop { get; set; } = true;
        public bool IncludeOutputOnStop { get; set; } = true;
        public bool IncludeCallStackOnStop { get; set; } = true;
        public int SourceContextLines { get; set; } = 3;
        public int StopReportDepth { get; set; } = 0;

        public int DefaultExpandDepth { get; set; } = 1;
        public int MaxChildren { get; set; } = 50;
        public int MaxValueLength { get; set; } = 1000;
        public int MaxOutputChars { get; set; } = 20000;
        public bool FilterDebugOutputNoise { get; set; } = true;

        public bool AllowExecutionControl { get; set; } = true;
        public bool AllowBuild { get; set; } = true;
        public bool AllowBreakpointEdits { get; set; } = true;
        public bool AllowModifyState { get; set; } = true;
        public bool AllowDialogInteraction { get; set; } = true;
        public bool AllowVsCommands { get; set; } = false;

        public bool LogToolCalls { get; set; } = true;
        public int MaxLogEntries { get; set; } = 500;

        private static McpSettings _current = new McpSettings();

        public static McpSettings Current => _current;

        /// <summary>Raised (on the UI thread) after <see cref="Current"/> was replaced.</summary>
        public static event EventHandler Changed;

        public static void Publish(McpSettings settings)
        {
            settings.Clamp();
            _current = settings;
            Changed?.Invoke(null, EventArgs.Empty);
        }

        private void Clamp()
        {
            DefaultWaitSeconds = Math.Max(0, Math.Min(DefaultWaitSeconds, 3600));
            EvaluationTimeoutMs = Math.Max(100, Math.Min(EvaluationTimeoutMs, 120000));
            SourceContextLines = Math.Max(0, Math.Min(SourceContextLines, 50));
            DefaultExpandDepth = Math.Max(0, Math.Min(DefaultExpandDepth, 10));
            StopReportDepth = Math.Max(0, Math.Min(StopReportDepth, 5));
            MaxChildren = Math.Max(1, Math.Min(MaxChildren, 10000));
            MaxValueLength = Math.Max(20, Math.Min(MaxValueLength, 100000));
            MaxOutputChars = Math.Max(500, Math.Min(MaxOutputChars, 2000000));
            MaxLogEntries = Math.Max(10, Math.Min(MaxLogEntries, 10000));
            InstanceLabel = InstanceLabel ?? "";
        }
    }
}
