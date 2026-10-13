using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace VsMcpDebugger.UI
{
    /// <summary>View &gt; Other Windows &gt; MCP Debugger: status, on/off switch, watches, activity log.</summary>
    [Guid(GuidString)]
    public sealed class McpToolWindow : ToolWindowPane
    {
        public const string GuidString = "2F6E8D4C-1A3B-4C5D-9E7F-6A8B0C2D4E1F";

        private readonly McpToolWindowControl _control;

        public McpToolWindow()
        {
            Caption = "MCP Debugger";
            _control = new McpToolWindowControl();
            Content = _control;
        }

        protected override void OnClose()
        {
            _control.Detach();
            base.OnClose();
        }
    }
}
