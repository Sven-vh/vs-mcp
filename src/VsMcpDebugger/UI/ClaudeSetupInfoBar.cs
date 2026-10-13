using System;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace VsMcpDebugger.UI
{
    /// <summary>
    /// The yellow bar under the main menu offering to connect Claude Code, shown at startup while
    /// Claude Code is installed but the vs-debugger MCP server is not registered yet.
    /// </summary>
    internal sealed class ClaudeSetupInfoBar : IVsInfoBarUIEvents
    {
        private static readonly InfoBarButton SetUpButton = new InfoBarButton("Set up Claude Code");
        private static readonly InfoBarHyperlink NeverLink = new InfoBarHyperlink("Don't ask again");

        private readonly VsMcpDebuggerPackage _package;
        private IVsInfoBarUIElement _element;
        private uint _cookie;

        public ClaudeSetupInfoBar(VsMcpDebuggerPackage package)
        {
            _package = package;
        }

        public async Task ShowAsync()
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var shell = await _package.GetServiceAsync(typeof(SVsShell)) as IVsShell;
            var factory = await _package.GetServiceAsync(typeof(SVsInfoBarUIFactory)) as IVsInfoBarUIFactory;
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (shell == null || factory == null ||
                shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out object hostObject) != 0 ||
                !(hostObject is IVsInfoBarHost host))
            {
                return;
            }

            var model = new InfoBarModel(
                new[]
                {
                    new InfoBarTextSpan("MCP Debugger: let Claude Code control this debugger? "),
                    new InfoBarTextSpan("Registers the 'vs-debugger' MCP server and installs its skill for all your projects."),
                },
                new IVsInfoBarActionItem[] { SetUpButton, NeverLink },
                KnownMonikers.StatusInformation,
                isCloseButtonVisible: true);

            _element = factory.CreateInfoBar(model);
            _element.Advise(this, out _cookie);
            host.AddInfoBar(_element);
        }

        public void OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ReferenceEquals(actionItem, SetUpButton))
            {
                infoBarUIElement.Close();
                _ = _package.JoinableTaskFactory.RunAsync(() => _package.RunClaudeSetupAsync(showResult: true));
            }
            else if (ReferenceEquals(actionItem, NeverLink))
            {
                _package.DisableClaudeSetupOffer();
                infoBarUIElement.Close();
            }
        }

        public void OnClosed(IVsInfoBarUIElement infoBarUIElement)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            infoBarUIElement.Unadvise(_cookie);
        }
    }
}
