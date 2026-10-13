using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;
using VsMcpDebugger.Options;
using VsMcpDebugger.Server;

namespace VsMcpDebugger.UI
{
    public partial class McpToolWindowControl : UserControl
    {
        private VsMcpDebuggerPackage _package;

        public McpToolWindowControl()
        {
            InitializeComponent();
            McpActivityLog.Added += OnLogAdded;
            McpActivityLog.Cleared += OnLogCleared;
            McpSettings.Changed += OnAnyChange;

            foreach (string line in McpActivityLog.Snapshot())
            {
                LogList.Items.Add(line);
            }

            if (VsMcpDebuggerPackage.Instance != null)
            {
                Attach(VsMcpDebuggerPackage.Instance);
            }
            else
            {
                VsMcpDebuggerPackage.Ready += OnPackageReady;
            }

            Refresh();
        }

        private void OnPackageReady(object sender, EventArgs e)
        {
            VsMcpDebuggerPackage.Ready -= OnPackageReady;
            Dispatcher.BeginInvoke(new Action(() => Attach((VsMcpDebuggerPackage)sender)));
        }

        private void Attach(VsMcpDebuggerPackage package)
        {
            _package = package;
            _package.Server.StateChanged += OnAnyChange;
            _package.Debugger.StateChanged += OnAnyChange;
            _package.ClaudeSetupChanged += OnClaudeChange;
            Refresh();
            RefreshClaude();
        }

        private void OnClaudeChange(object sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(RefreshClaude));

        private void RefreshClaude()
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                bool registered = ClaudeCodeSetup.IsRegistered(out string command);
                string text = registered
                    ? "Claude Code: connected (MCP server 'vs-debugger'" + (ClaudeCodeSetup.IsSkillInstalled ? " + skill" : "") + ")"
                    : ClaudeCodeSetup.IsClaudeCodePresent
                        ? "Claude Code: not connected yet - click 'Set up Claude Code'"
                        : "Claude Code: not found (other MCP clients: run the bridge exe as a stdio server)";
                Dispatcher.BeginInvoke(new Action(() => ClaudeText.Text = text));
            });
        }

        internal void Detach()
        {
            McpActivityLog.Added -= OnLogAdded;
            McpActivityLog.Cleared -= OnLogCleared;
            McpSettings.Changed -= OnAnyChange;
            VsMcpDebuggerPackage.Ready -= OnPackageReady;
            if (_package != null)
            {
                _package.Server.StateChanged -= OnAnyChange;
                _package.Debugger.StateChanged -= OnAnyChange;
                _package.ClaudeSetupChanged -= OnClaudeChange;
            }
        }

        private void OnAnyChange(object sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(Refresh));

        private void Refresh()
        {
            McpSettings s = McpSettings.Current;
            EnabledBox.IsChecked = s.Enabled;
            BridgeText.Text = "Bridge: " + BridgeDeployer.PreferredExePath;

            if (_package == null)
            {
                StatusDot.Fill = Brushes.Gray;
                StatusText.Text = "Loading...";
                return;
            }

            PipeServer server = _package.Server;
            if (!s.Enabled)
            {
                StatusDot.Fill = Brushes.IndianRed;
                StatusText.Text = "Disabled - agents cannot connect to this Visual Studio instance.";
                PipeText.Text = "";
            }
            else
            {
                int clients = server.ClientCount;
                StatusDot.Fill = clients > 0 ? Brushes.LimeGreen : Brushes.Goldenrod;
                StatusText.Text = clients > 0 ? "Enabled - " + clients + " agent connection(s)" : "Enabled - waiting for an agent";
                PipeText.Text = "Pipe: \\\\.\\pipe\\" + server.PipeName;
            }

            DebugStateText.Text = _package.Debugger.StateSummary;

            WatchList.Items.Clear();
            string[] watches = _package.Debugger.LastWatchValues;
            if (watches.Length == 0)
            {
                WatchList.Items.Add("(none - agents add watches with watch_add)");
            }

            foreach (string w in watches)
            {
                WatchList.Items.Add(w);
            }
        }

        private void OnLogAdded(object sender, string line)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LogList.Items.Add(line);
                while (LogList.Items.Count > McpSettings.Current.MaxLogEntries)
                {
                    LogList.Items.RemoveAt(0);
                }

                LogList.ScrollIntoView(line);
                Refresh();
            }));
        }

        private void OnLogCleared(object sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(() => LogList.Items.Clear()));

        private void OnEnabledClick(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package?.SetEnabled(EnabledBox.IsChecked == true);
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package?.ShowSettings();
        }

        private void OnSetupClaudeClick(object sender, RoutedEventArgs e)
        {
            if (_package != null)
            {
                _ = _package.JoinableTaskFactory.RunAsync(() => _package.RunClaudeSetupAsync(showResult: true));
            }
        }

        private void OnCopySetupClick(object sender, RoutedEventArgs e)
        {
            string command = ClaudeCodeSetup.ManualCommand;
            try
            {
                Clipboard.SetText(command);
                McpActivityLog.Write("Copied: " + command);
            }
            catch (Exception ex)
            {
                McpActivityLog.Write("Clipboard unavailable (" + ex.Message + "). Command: " + command);
            }
        }

        private void OnClearClick(object sender, RoutedEventArgs e) => McpActivityLog.Clear();
    }
}
