using System;
using System.Diagnostics;
using System.IO;

namespace VsMcpDebugger.Server
{
    /// <summary>
    /// Copies the bundled VsMcpBridge.exe from the VSIX install folder (which changes on every
    /// update) to %LOCALAPPDATA%\VsMcpDebugger\bridge, a stable path MCP client configs can use.
    /// </summary>
    internal static class BridgeDeployer
    {
        public static readonly string StableDirectory = Path.Combine(PipeServer.DataDirectory, "bridge");

        public static string StableExePath => Path.Combine(StableDirectory, "VsMcpBridge.exe");

        public static string BundledDirectory =>
            Path.Combine(Path.GetDirectoryName(typeof(BridgeDeployer).Assembly.Location) ?? "", "bridge");

        /// <summary>
        /// Path agents should be configured with: the stable copy when it exists, otherwise the
        /// bundled one.
        /// </summary>
        public static string PreferredExePath
        {
            get
            {
                if (File.Exists(StableExePath))
                {
                    return StableExePath;
                }

                string bundled = Path.Combine(BundledDirectory, "VsMcpBridge.exe");
                return File.Exists(bundled) ? bundled : StableExePath;
            }
        }

        public static void DeployIfNeeded()
        {
            try
            {
                string bundledExe = Path.Combine(BundledDirectory, "VsMcpBridge.exe");
                if (!File.Exists(bundledExe))
                {
                    return;
                }

                Version bundled = GetVersion(bundledExe);
                Version existing = File.Exists(StableExePath) ? GetVersion(StableExePath) : null;
                if (existing != null && existing >= bundled)
                {
                    return;
                }

                Directory.CreateDirectory(StableDirectory);
                DeleteStaleCopies();
                foreach (string file in Directory.GetFiles(BundledDirectory))
                {
                    string target = Path.Combine(StableDirectory, Path.GetFileName(file));
                    if (File.Exists(target))
                    {
                        // A running Claude Code session keeps the exe locked, but Windows allows
                        // renaming a running exe: move it aside, the session keeps working from there.
                        File.Move(target, target + ".old-" + DateTime.Now.Ticks);
                    }

                    File.Copy(file, target);
                }

                McpActivityLog.Write("Bridge deployed to " + StableExePath);
            }
            catch (Exception ex)
            {
                // Typically: an agent session currently runs the old bridge and holds the file.
                McpActivityLog.Write("Bridge not updated (" + ex.Message + "). It will be retried on next start.");
            }
        }

        /// <summary>Removes copies moved aside by earlier updates once nothing runs them any more.</summary>
        private static void DeleteStaleCopies()
        {
            foreach (string old in Directory.GetFiles(StableDirectory, "*.old-*"))
            {
                try { File.Delete(old); } catch { }
            }
        }

        private static Version GetVersion(string path)
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        }
    }
}
