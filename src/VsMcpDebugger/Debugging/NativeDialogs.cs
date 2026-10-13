using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace VsMcpDebugger.Debugging
{
    /// <summary>
    /// Finds and operates Win32 dialog boxes (window class #32770) owned by a process: the CRT's
    /// "Debug Assertion Failed! Abort/Retry/Ignore" box, abort() messages, MessageBox calls, and
    /// Visual Studio's own modal prompts. Safe to call from any thread.
    /// </summary>
    internal static class NativeDialogs
    {
        internal sealed class DialogInfo
        {
            public IntPtr Handle;
            public string Title = "";
            public readonly List<string> Texts = new List<string>();
            public readonly List<KeyValuePair<string, IntPtr>> Buttons = new List<KeyValuePair<string, IntPtr>>();
            public readonly List<string> UiaButtons = new List<string>();

            public string Describe()
            {
                var sb = new StringBuilder();
                sb.Append("[").Append(Title).Append("]");
                string text = string.Join(" | ", Texts.Where(t => t.Length > 0)).Replace("\r", "").Replace("\n\n", "\n");
                if (text.Length > 0)
                {
                    sb.Append("\n  ").Append(text.Replace("\n", "\n  "));
                }

                List<string> buttons = Buttons.Select(b => b.Key).Concat(UiaButtons).Distinct().ToList();
                if (buttons.Count > 0)
                {
                    sb.Append("\n  Buttons: ").Append(string.Join(", ", buttons));
                }

                return sb.ToString();
            }
        }

        public static List<DialogInfo> FindDialogs(int processId)
        {
            var result = new List<DialogInfo>();
            if (processId <= 0)
            {
                return result;
            }

            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == (uint)processId && IsWindowVisible(hwnd) && GetClass(hwnd) == "#32770")
                {
                    result.Add(Describe(hwnd));
                }

                return true;
            }, IntPtr.Zero);

            return result;
        }

        /// <summary>
        /// Title of the window that disabled <paramref name="mainWindow"/> (i.e. an open modal
        /// dialog of any technology, WPF included), or null when the main window is enabled.
        /// </summary>
        public static string FindModalBlocker(int processId, IntPtr mainWindow) =>
            FindModalBlocker(processId, mainWindow, out _);

        public static string FindModalBlocker(int processId, IntPtr mainWindow, out IntPtr handle)
        {
            handle = IntPtr.Zero;
            if (mainWindow == IntPtr.Zero || IsWindowEnabled(mainWindow))
            {
                return null;
            }

            string title = null;
            IntPtr found = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == (uint)processId && hwnd != mainWindow && IsWindowVisible(hwnd) && IsWindowEnabled(hwnd))
                {
                    string t = GetText(hwnd);
                    if (t.Length > 0)
                    {
                        title = t;
                        found = hwnd;
                        return false;
                    }
                }

                return true;
            }, IntPtr.Zero);

            handle = found;
            return title ?? "(untitled modal window)";
        }

        /// <summary>Asks a window to close, as its title-bar X button would (works for WPF windows too).</summary>
        public static void Close(IntPtr hwnd) => PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

        public static bool ClickButton(DialogInfo dialog, string buttonText, out string clicked)
        {
            clicked = null;
            string wanted = Normalize(buttonText);
            foreach (KeyValuePair<string, IntPtr> b in dialog.Buttons)
            {
                if (Normalize(b.Key) == wanted)
                {
                    int id = GetDlgCtrlID(b.Value);
                    // WM_COMMAND/BN_CLICKED to the dialog: what a real click produces, without
                    // needing the dialog to have focus.
                    PostMessage(dialog.Handle, WM_COMMAND, (IntPtr)(id & 0xFFFF), b.Value);
                    clicked = b.Key;
                    return true;
                }
            }

            return false;
        }

        // ------------------------------------------------------------------ UI Automation (WPF dialogs)

        /// <summary>
        /// Reads a window through UI Automation, which also sees WPF content (most of Visual Studio's
        /// own prompts). Runs on a separate MTA thread with a timeout: UIA must never be driven from
        /// the UI thread that owns the window, and a hung provider must not hang the caller.
        /// </summary>
        public static DialogInfo DescribeWithUia(IntPtr hwnd, int timeoutMs = 5000)
        {
            return OnWorkerThread(() =>
            {
                AutomationElement root = AutomationElement.FromHandle(hwnd);
                var info = new DialogInfo { Handle = hwnd, Title = root.Current.Name ?? "" };
                foreach (AutomationElement el in root.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                {
                    string name = (el.Current.Name ?? "").Trim();
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    ControlType type = el.Current.ControlType;
                    if (type == ControlType.Button)
                    {
                        if (name != "Close" && name != "Minimize" && name != "Maximize")
                        {
                            info.UiaButtons.Add(name);
                        }
                    }
                    else if (type == ControlType.CheckBox)
                    {
                        info.Texts.Add("[checkbox] " + name);
                    }
                    else if (type == ControlType.Text || type == ControlType.Edit || type == ControlType.Document || type == ControlType.Hyperlink)
                    {
                        if (!info.Texts.Contains(name))
                        {
                            info.Texts.Add(name);
                        }
                    }
                }

                // Drop the access-key labels inside buttons ("_Yes" for the Yes button).
                info.Texts.RemoveAll(t => info.UiaButtons.Any(b => Normalize(t.Replace("_", "")) == Normalize(b)));
                return info;
            }, timeoutMs);
        }

        public static string ClickWithUia(IntPtr hwnd, string buttonText, int timeoutMs = 5000)
        {
            string wanted = Normalize(buttonText);
            return OnWorkerThread(() =>
            {
                AutomationElement root = AutomationElement.FromHandle(hwnd);
                var isButton = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
                foreach (AutomationElement el in root.FindAll(TreeScope.Descendants, isButton))
                {
                    string name = el.Current.Name ?? "";
                    if (Normalize(name) == wanted && el.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
                    {
                        // Fire and forget: for a modal dialog in this process, Invoke only returns once
                        // the dialog's modal loop has ended, which can be long after the click.
                        var invoke = (InvokePattern)pattern;
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try { invoke.Invoke(); } catch { }
                        });
                        return name;
                    }
                }

                return null;
            }, timeoutMs);
        }

        private static T OnWorkerThread<T>(Func<T> work, int timeoutMs) where T : class
        {
            T result = null;
            var thread = new Thread(() =>
            {
                try
                {
                    result = work();
                }
                catch
                {
                }
            })
            {
                IsBackground = true,
                Name = "MCP Debugger UIA",
            };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            return thread.Join(timeoutMs) ? result : null;
        }

        public static bool IsEnabled(IntPtr hwnd) => IsWindowEnabled(hwnd);

        private static string Normalize(string s) => (s ?? "").Replace("&", "").Trim().ToLowerInvariant();

        private static DialogInfo Describe(IntPtr hwnd)
        {
            var info = new DialogInfo { Handle = hwnd, Title = GetText(hwnd) };
            EnumChildWindows(hwnd, (child, _) =>
            {
                string cls = GetClass(child);
                string text = GetText(child);
                if (cls == "Button")
                {
                    if (text.Length > 0 && IsWindowVisible(child))
                    {
                        info.Buttons.Add(new KeyValuePair<string, IntPtr>(text.Replace("&", ""), child));
                    }
                }
                else if (cls == "Static" || cls == "Edit" || cls == "RICHEDIT50W" || cls.StartsWith("DirectUIHWND", StringComparison.Ordinal))
                {
                    if (text.Length > 0)
                    {
                        info.Texts.Add(text);
                    }
                }

                return true;
            }, IntPtr.Zero);
            return info;
        }

        private static string GetClass(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string GetText(IntPtr hwnd)
        {
            int len = GetWindowTextLength(hwnd);
            if (len <= 0)
            {
                return "";
            }

            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private const uint WM_COMMAND = 0x0111;
        private const uint WM_CLOSE = 0x0010;

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
