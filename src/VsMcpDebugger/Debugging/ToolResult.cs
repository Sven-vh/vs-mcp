namespace VsMcpDebugger.Debugging
{
    internal sealed class ToolResult
    {
        private ToolResult(string text, bool isError)
        {
            Text = text ?? "";
            IsError = isError;
        }

        public string Text { get; }

        public bool IsError { get; }

        public static ToolResult Ok(string text) => new ToolResult(text, false);

        public static ToolResult Error(string text) => new ToolResult(text, true);
    }

    /// <summary>Thrown by handlers for expected, user-facing failures (bad arguments, wrong mode).</summary>
    internal sealed class ToolException : System.Exception
    {
        public ToolException(string message) : base(message)
        {
        }
    }
}
