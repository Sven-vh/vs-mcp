using System;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json.Linq;
using VsMcpDebugger.Debugging;
using VsMcpDebugger.Options;
using VsMcpDebugger.Server;
using VsMcpDebugger.UI;
using Task = System.Threading.Tasks.Task;

namespace VsMcpDebugger
{
    /// <summary>
    /// Wires the debugger controller, the tool router and the named-pipe server together, and owns
    /// the enable/disable lifecycle. Loads in the background at shell start so agents can connect
    /// before the user opens anything.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("MCP Debugger", "Lets AI agents control the Visual Studio debugger over MCP", PackageIds.Version)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideOptionPage(typeof(McpOptionsPage), "MCP Debugger", "General", 0, 0, true)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
    // Tabbed with the Output window: it is a log/status view.
    [ProvideToolWindow(typeof(McpToolWindow), Style = VsDockStyle.Tabbed, Window = "{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}")]
    [Guid(PackageIds.PackageGuidString)]
    public sealed class VsMcpDebuggerPackage : AsyncPackage
    {
        private OleMenuCommand _toggleCommand;
        private string _rootSuffix = "";
        private string _vsVersion = "";
        private readonly DateTime _startedUtc = DateTime.UtcNow;

        internal static VsMcpDebuggerPackage Instance { get; private set; }

        /// <summary>Raised once the package is fully initialised (for tool windows restored early).</summary>
        internal static event EventHandler Ready;

        internal DebuggerController Debugger { get; private set; }

        internal PipeServer Server { get; private set; }

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            // Creating the page loads persisted settings and publishes them.
            var page = (McpOptionsPage)GetDialogPage(typeof(McpOptionsPage));
            page.LoadSettingsFromStorage();

            if (await GetServiceAsync(typeof(SVsAppCommandLine)) is IVsAppCommandLine cmdLine &&
                cmdLine.GetOption("rootsuffix", out int present, out string suffix) == VSConstants.S_OK && present != 0)
            {
                _rootSuffix = suffix ?? "";
            }

            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            try
            {
                _vsVersion = FileVersionInfo.GetVersionInfo(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName).ProductVersion;
                var dte = (DTE2)await GetServiceAsync(typeof(DTE));
                await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                _vsVersion = "Visual Studio " + dte.Edition + " " + _vsVersion;
            }
            catch
            {
            }

            Debugger = new DebuggerController(this);
            await Debugger.InitializeAsync();

            var router = new ToolRouter(Debugger, InstanceInfo);
            Server = new PipeServer(router.DispatchAsync);

            McpSettings.Changed += OnSettingsChanged;
            Debugger.SolutionChanged += (s, e) => _ = JoinableTaskFactory.RunAsync(async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                WriteDiscovery();
            });

            ApplyEnabled();
            await RegisterCommandsAsync();

            // Open Folder mode raises no DTE solution events, so poll cheaply for folder changes.
            _discoveryTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(3),
            };
            _discoveryTimer.Tick += (s, e) => WriteDiscoveryIfChanged();
            _discoveryTimer.Start();

            Instance = this;
            Ready?.Invoke(this, EventArgs.Empty);

            await Task.Run(() => BridgeDeployer.DeployIfNeeded());
            await OfferClaudeSetupAsync();
        }

        /// <summary>
        /// Installing the VSIX should be all a user has to do: when Claude Code is present but not
        /// connected yet, offer the one-click setup. When it is connected, keep the skill current.
        /// </summary>
        private async Task OfferClaudeSetupAsync()
        {
            bool registered = await Task.Run(() => ClaudeCodeSetup.IsRegistered(out _));
            if (registered)
            {
                await Task.Run(() =>
                {
                    if (ClaudeCodeSetup.InstallSkill(force: false, out string message) && message.StartsWith("Installed", StringComparison.Ordinal))
                    {
                        McpActivityLog.Write("Claude skill updated: " + message);
                    }
                });
                return;
            }

            if (McpSettings.Current.OfferClaudeSetup && await Task.Run(() => ClaudeCodeSetup.IsClaudeCodePresent))
            {
                await new ClaudeSetupInfoBar(this).ShowAsync();
            }
        }

        /// <summary>Registers the MCP server with Claude Code and installs the skill (info bar / status window).</summary>
        internal async Task RunClaudeSetupAsync(bool showResult)
        {
            McpActivityLog.Write("Setting up Claude Code...");
            string report = null;
            bool ok = await Task.Run(() => ClaudeCodeSetup.Run(out report));
            foreach (string line in report.Split('\n'))
            {
                McpActivityLog.Write(line.TrimEnd());
            }

            await JoinableTaskFactory.SwitchToMainThreadAsync();
            ClaudeSetupChanged?.Invoke(this, EventArgs.Empty);
            if (showResult)
            {
                VsShellUtilities.ShowMessageBox(
                    this,
                    report,
                    ok ? "MCP Debugger: Claude Code is set up" : "MCP Debugger: Claude Code setup incomplete",
                    ok ? OLEMSGICON.OLEMSGICON_INFO : OLEMSGICON.OLEMSGICON_WARNING,
                    OLEMSGBUTTON.OLEMSGBUTTON_OK,
                    OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        }

        /// <summary>Raised after a Claude Code setup attempt (the status window refreshes its line).</summary>
        internal event EventHandler ClaudeSetupChanged;

        internal void DisableClaudeSetupOffer()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var page = (McpOptionsPage)GetDialogPage(typeof(McpOptionsPage));
            page.OfferClaudeSetup = false;
            page.SaveSettingsToStorage();
        }

        internal string InstanceInfo()
        {
            McpSettings s = McpSettings.Current;
            return "MCP Debugger " + PackageIds.Version + " | " + _vsVersion +
                   " | devenv pid " + Debugger.DevenvPid +
                   (_rootSuffix.Length > 0 ? " | hive " + _rootSuffix : "") +
                   (s.InstanceLabel.Length > 0 ? " | label '" + s.InstanceLabel + "'" : "");
        }

        private void OnSettingsChanged(object sender, EventArgs e)
        {
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                ApplyEnabled();
            });
        }

        private void ApplyEnabled()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Server == null)
            {
                return;
            }

            if (McpSettings.Current.Enabled)
            {
                Server.Start();
            }
            else
            {
                Server.Stop();
            }

            if (_toggleCommand != null)
            {
                _toggleCommand.Checked = McpSettings.Current.Enabled;
            }

            WriteDiscovery();
        }

        private System.Windows.Threading.DispatcherTimer _discoveryTimer;
        private string _lastDiscoveryKey;

        private void WriteDiscoveryIfChanged()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Debugger != null && Debugger.SolutionPath + "|" + McpSettings.Current.Enabled + "|" + McpSettings.Current.InstanceLabel != _lastDiscoveryKey)
            {
                WriteDiscovery();
            }
        }

        private void WriteDiscovery()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Debugger == null)
            {
                return;
            }

            McpSettings s = McpSettings.Current;
            var info = new JObject
            {
                ["pid"] = Debugger.DevenvPid,
                ["pipe"] = Server.PipeName,
                ["enabled"] = s.Enabled,
                ["solution"] = Debugger.SolutionPath,
                ["solutionDir"] = Debugger.SolutionDirectory,
                ["label"] = s.InstanceLabel,
                ["vsVersion"] = _vsVersion,
                ["rootSuffix"] = _rootSuffix,
                ["extensionVersion"] = PackageIds.Version,
                ["startedUtc"] = _startedUtc.ToString("o"),
            };
            PipeServer.WriteDiscoveryFile(info);
            _lastDiscoveryKey = Debugger.SolutionPath + "|" + s.Enabled + "|" + s.InstanceLabel;
        }

        private async Task RegisterCommandsAsync()
        {
            if (!(await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands))
            {
                return;
            }

            foreach (int id in new[] { PackageIds.CmdIdShowWindow, PackageIds.CmdIdShowWindowTools })
            {
                commands.AddCommand(new OleMenuCommand((s, e) => ShowToolWindow(), new CommandID(PackageIds.CommandSet, id)));
            }

            _toggleCommand = new OleMenuCommand(
                (s, e) => SetEnabled(!McpSettings.Current.Enabled),
                new CommandID(PackageIds.CommandSet, PackageIds.CmdIdToggleServer))
            {
                Checked = McpSettings.Current.Enabled,
            };
            commands.AddCommand(_toggleCommand);

            commands.AddCommand(new OleMenuCommand((s, e) => ShowSettings(), new CommandID(PackageIds.CommandSet, PackageIds.CmdIdOpenSettings)));
            commands.AddCommand(new OleMenuCommand(
                (s, e) => _ = JoinableTaskFactory.RunAsync(() => RunClaudeSetupAsync(showResult: true)),
                new CommandID(PackageIds.CommandSet, PackageIds.CmdIdSetupClaude)));
        }

        internal void SetEnabled(bool enabled)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ((McpOptionsPage)GetDialogPage(typeof(McpOptionsPage))).SetEnabled(enabled);
        }

        internal void ShowSettings()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowOptionPage(typeof(McpOptionsPage));
        }

        internal void ShowToolWindow()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (FindToolWindow(typeof(McpToolWindow), 0, create: true) is McpToolWindow window && window.Frame != null)
            {
                ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).Show());
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                McpSettings.Changed -= OnSettingsChanged;
                _discoveryTimer?.Stop();
                Server?.Dispose();
                PipeServer.DeleteDiscoveryFile();
            }

            base.Dispose(disposing);
        }
    }
}
