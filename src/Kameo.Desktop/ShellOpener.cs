namespace Kameo.Desktop
{
    using System;
    using System.Diagnostics;

    /// <summary>Opens a web address in the default browser, or a folder in the platform file manager.</summary>
    internal static class ShellOpener
    {
        /// <summary>Opens a URL or folder with open on macOS, xdg-open on Linux, or the Windows shell.</summary>
        /// <param name="target">An absolute URL or folder path.</param>
        internal static void Open(string target)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(target);
            ProcessStartInfo info = OperatingSystem.IsWindows()
                ? new ProcessStartInfo(target) { UseShellExecute = true }
                : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
            if (!OperatingSystem.IsWindows()) info.ArgumentList.Add(target);
            using Process? process = Process.Start(info);
        }
    }
}
