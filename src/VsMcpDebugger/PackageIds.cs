using System;

namespace VsMcpDebugger
{
    /// <summary>
    /// GUIDs and command IDs shared between <c>VsMcpDebuggerPackage.vsct</c> and the C# code.
    /// Keep in sync with the &lt;Symbols&gt; section of the .vsct file.
    /// </summary>
    internal static class PackageIds
    {
        public const string Version = "0.1.0";

        public const string PackageGuidString = "5E3A9C21-7B4D-4F8E-A1C6-2D9B8E7F4A10";

        public const string CommandSetGuidString = "8C1F2A3B-4D5E-4F60-9A7B-1C2D3E4F5A6B";
        public static readonly Guid CommandSet = new Guid(CommandSetGuidString);

        public const int CmdIdShowWindow = 0x0100;
        public const int CmdIdShowWindowTools = 0x0101;
        public const int CmdIdToggleServer = 0x0102;
        public const int CmdIdOpenSettings = 0x0103;
        public const int CmdIdSetupClaude = 0x0104;
    }
}
