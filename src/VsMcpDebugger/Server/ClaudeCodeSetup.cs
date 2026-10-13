using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VsMcpDebugger.Server
{
    /// <summary>
    /// One-click Claude Code integration: registers the bridge as the user-scope MCP server
    /// "vs-debugger" (through the claude CLI, so Claude Code's own config handling is used) and
    /// installs the bundled skill into %USERPROFILE%\.claude\skills\vs-debugger.
    /// Nothing here runs without the user asking (info bar button or the status window button),
    /// except refreshing a skill file this extension installed earlier.
    /// </summary>
    internal static class ClaudeCodeSetup
    {
        public const string ServerName = "vs-debugger";

        private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        private static readonly string ClaudeJson = Path.Combine(UserProfile, ".claude.json");
        private static readonly string ClaudeDir = Path.Combine(UserProfile, ".claude");
        private static readonly string SkillTarget = Path.Combine(ClaudeDir, "skills", "vs-debugger", "SKILL.md");

        public static string BundledSkill =>
            Path.Combine(Path.GetDirectoryName(typeof(ClaudeCodeSetup).Assembly.Location) ?? "", "skill", "vs-debugger", "SKILL.md");

        public static string ManualCommand =>
            "claude mcp add --scope user " + ServerName + " -- \"" + BridgeDeployer.PreferredExePath + "\"";

        /// <summary>Claude Code looks installed (CLI on PATH / usual locations, or its config folder exists).</summary>
        public static bool IsClaudeCodePresent => FindClaudeCli() != null || Directory.Exists(ClaudeDir) || File.Exists(ClaudeJson);

        /// <summary>vs-debugger is registered in user scope and points at an existing bridge exe.</summary>
        public static bool IsRegistered(out string registeredCommand)
        {
            registeredCommand = null;
            try
            {
                if (!File.Exists(ClaudeJson))
                {
                    return false;
                }

                JObject config = JObject.Parse(File.ReadAllText(ClaudeJson));
                if (!(config["mcpServers"]?[ServerName] is JObject server))
                {
                    return false;
                }

                registeredCommand = (string)server["command"];
                return !string.IsNullOrEmpty(registeredCommand) && File.Exists(registeredCommand);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsSkillInstalled => File.Exists(SkillTarget);

        /// <summary>Registers the MCP server and installs the skill. Returns a human-readable report.</summary>
        public static bool Run(out string report)
        {
            var sb = new StringBuilder();
            bool ok = true;

            BridgeDeployer.DeployIfNeeded();
            string bridge = BridgeDeployer.PreferredExePath;
            if (!File.Exists(bridge))
            {
                report = "The bridge executable is missing (" + bridge + "). Reinstall the extension.";
                return false;
            }

            string cli = FindClaudeCli();
            if (cli == null)
            {
                ok = false;
                sb.AppendLine("Claude Code CLI ('claude') not found on PATH. Install Claude Code, then run:");
                sb.AppendLine("  " + ManualCommand);
            }
            else
            {
                RunCli(cli, "mcp remove --scope user " + ServerName, out _);
                int code = RunCli(cli, "mcp add --scope user " + ServerName + " -- \"" + bridge + "\"", out string output);
                if (code == 0)
                {
                    sb.AppendLine("Registered MCP server '" + ServerName + "' for all your projects (user scope).");
                }
                else
                {
                    ok = false;
                    sb.AppendLine("'claude mcp add' failed (exit " + code + "): " + output.Trim());
                    sb.AppendLine("Run it yourself: " + ManualCommand);
                }
            }

            if (InstallSkill(force: true, out string skillMessage))
            {
                sb.AppendLine(skillMessage);
            }
            else
            {
                sb.AppendLine("Skill not installed: " + skillMessage);
            }

            sb.Append("Start a new Claude Code session (or run /mcp) to load the tools.");
            report = sb.ToString();
            return ok;
        }

        /// <summary>
        /// Copies the bundled SKILL.md. Without <paramref name="force"/> only an existing copy of our
        /// own skill is refreshed (keeps the skill in step with extension updates).
        /// </summary>
        public static bool InstallSkill(bool force, out string message)
        {
            try
            {
                string source = BundledSkill;
                if (!File.Exists(source))
                {
                    message = "bundled skill missing";
                    return false;
                }

                string content = File.ReadAllText(source);
                if (File.Exists(SkillTarget))
                {
                    string existing = File.ReadAllText(SkillTarget);
                    if (existing == content)
                    {
                        message = "Skill is up to date: " + SkillTarget;
                        return true;
                    }

                    if (!force && !existing.Contains("name: vs-debugger"))
                    {
                        message = "a different skill lives at " + SkillTarget;
                        return false;
                    }
                }
                else if (!force)
                {
                    message = "not installed";
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(SkillTarget));
                File.WriteAllText(SkillTarget, content, new UTF8Encoding(false));
                message = "Installed the Claude skill: " + SkillTarget;
                return true;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        public static string FindClaudeCli()
        {
            var candidates = new List<string>();
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(d => d.Trim().Length > 0))
            {
                candidates.Add(Path.Combine(dir.Trim(), "claude.exe"));
                candidates.Add(Path.Combine(dir.Trim(), "claude.cmd"));
            }

            candidates.Add(Path.Combine(UserProfile, ".local", "bin", "claude.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "claude", "claude.exe"));

            foreach (string c in candidates)
            {
                try
                {
                    if (File.Exists(c))
                    {
                        return c;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private static int RunCli(string cli, string arguments, out string output)
        {
            bool isCmd = cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo(
                isCmd ? "cmd.exe" : cli,
                isCmd ? "/c \"\"" + cli + "\" " + arguments + "\"" : arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                WorkingDirectory = UserProfile,
            };

            try
            {
                using (Process p = Process.Start(psi))
                {
                    p.StandardInput.Close();
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(60000))
                    {
                        try { p.Kill(); } catch { }
                        output = "timed out";
                        return -1;
                    }

                    output = (stdout + "\n" + stderr).Trim();
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                output = ex.Message;
                return -1;
            }
        }
    }
}
