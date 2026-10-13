using System;
using System.IO;
using System.Text;

namespace VsMcpBridge
{
    /// <summary>
    /// VsMcpBridge.exe                 stdio MCP server (what MCP clients launch)
    /// VsMcpBridge.exe --pid 1234      pin the session to one Visual Studio instance (or env VSMCP_PID)
    /// VsMcpBridge.exe --list          print the running instances and exit
    /// VsMcpBridge.exe --read-console  internal helper, see ConsoleReader
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length >= 3 && args[0] == "--read-console")
            {
                return ConsoleReader.RunHelper(int.Parse(args[1]), args[2]);
            }

            if (args.Length >= 1 && (args[0] == "--help" || args[0] == "-h" || args[0] == "/?"))
            {
                Console.Error.WriteLine("VsMcpBridge " + McpServer.Version + " - stdio MCP server for the Visual Studio MCP Debugger extension.");
                Console.Error.WriteLine("Usage: VsMcpBridge.exe [--pid <devenv pid>] | --list");
                return 0;
            }

            if (args.Length >= 1 && args[0] == "--list")
            {
                foreach (VsInstance i in VsConnection.DiscoverInstances())
                {
                    Console.WriteLine(i.Describe());
                }

                return 0;
            }

            int? pid = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--pid" && int.TryParse(args[i + 1], out int p))
                {
                    pid = p;
                }
            }

            if (pid == null && int.TryParse(Environment.GetEnvironmentVariable("VSMCP_PID"), out int envPid))
            {
                pid = envPid;
            }

            var utf8 = new UTF8Encoding(false);
            var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
            var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false };

            new McpServer(new VsConnection(pid), stdout).Run(stdin);
            return 0;
        }
    }
}
