namespace Kameo.Core
{
    using System.Collections.Generic;

    /// <summary>A browser that can open an address in a private window from its command line.</summary>
    internal sealed class PrivateBrowserApp
    {
        internal PrivateBrowserApp(string token, string macName, string windowsPath, IReadOnlyList<string> linuxCommands, string argument)
        {
            Token = token;
            MacName = macName;
            WindowsPath = windowsPath;
            LinuxCommands = linuxCommands;
            Argument = argument;
        }

        /// <summary>Text found in this browser's bundle identifier, desktop file and Windows program identifier.</summary>
        internal string Token { get; }

        /// <summary>The macOS application name.</summary>
        internal string MacName { get; }

        /// <summary>The executable below a Windows program folder.</summary>
        internal string WindowsPath { get; }

        /// <summary>Command names on Linux.</summary>
        internal IReadOnlyList<string> LinuxCommands { get; }

        /// <summary>The option that opens a private window.</summary>
        internal string Argument { get; }
    }
}
