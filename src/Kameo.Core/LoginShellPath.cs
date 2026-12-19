namespace Kameo.Core
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Reads the PATH that the user's login shell sets up. Apps started from Finder, the Dock, a LaunchAgent, or a Linux
    /// desktop session do not run the shell's startup files, so their own PATH lacks folders such as <c>~/.local/bin</c>.
    /// </summary>
    public static class LoginShellPath
    {
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan _CacheDuration = TimeSpan.FromMinutes(5);
        private static readonly SemaphoreSlim _Gate = new SemaphoreSlim(1, 1);
        private const string _Marker = "__KAMEO_PATH__";
        private const int _MaximumOutput = 1024 * 1024;
        private static volatile string? _Cached;
        private static DateTimeOffset _CheckedUtc = DateTimeOffset.MinValue;

        /// <summary>The PATH from the last successful read, or null. Never starts a shell.</summary>
        public static string? Cached => _Cached;

        /// <summary>
        /// Returns the login shell's PATH, reusing a result for five minutes. Returns null on Windows, when the shell does not
        /// answer in time, and when this process has a controlling terminal: its environment already came from a shell, and
        /// an interactive child shell could take over that terminal.
        /// </summary>
        public static async Task<string?> GetAsync(CancellationToken cancellationToken)
        {
            if (OperatingSystem.IsWindows() || HasControllingTerminal()) return null;
            await _Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (DateTimeOffset.UtcNow - _CheckedUtc < _CacheDuration) return _Cached;
                string? shell = Shell();
                string? path = shell == null ? null : await ReadAsync(shell, Timeout, cancellationToken).ConfigureAwait(false);
                if (path != null) _Cached = path;
                _CheckedUtc = DateTimeOffset.UtcNow;
                return _Cached;
            }
            finally { _Gate.Release(); }
        }

        /// <summary>Runs one shell with its login and interactive startup files and reads the PATH it exports.</summary>
        internal static async Task<string?> ReadAsync(string shell, TimeSpan limit, CancellationToken cancellationToken)
        {
            ProcessStartInfo start = new ProcessStartInfo(shell)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            // Most PATH changes live in interactive files such as .zshrc. The inner sh prints PATH the same way for every
            // shell, including fish, whose own PATH variable is a list. Markers separate it from startup banners.
            foreach (string argument in new[] { "-i", "-l", "-c", "/bin/sh -c 'printf \"%s\" \"" + _Marker + "${PATH}" + _Marker + "\"'" }) start.ArgumentList.Add(argument);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            using Process process = new Process { StartInfo = start };
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception) { return null; }
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            try
            {
                process.StandardInput.Close();
                // Stop at the closing marker, not at end of file: a background process from a startup file can hold the pipe open.
                char[] buffer = new char[4096];
                StringBuilder output = new StringBuilder();
                int count;
                while (output.Length < _MaximumOutput && (count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) > 0)
                {
                    output.Append(buffer, 0, count);
                    string? path = Parse(output.ToString());
                    if (path != null) return path;
                }
                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
            catch (IOException) { return null; }
            finally
            {
                try { if (!process.WaitForExit(250)) process.Kill(true); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            }
        }

        private static string? Parse(string output)
        {
            int start = output.IndexOf(_Marker, StringComparison.Ordinal);
            if (start < 0) return null;
            start += _Marker.Length;
            int end = output.IndexOf(_Marker, start, StringComparison.Ordinal);
            return end > start ? output[start..end] : null;
        }

        private static string? Shell()
        {
            string? configured = Environment.GetEnvironmentVariable("SHELL");
            foreach (string? candidate in new[] { configured, OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/bash", "/bin/sh" })
                if (!string.IsNullOrEmpty(candidate) && Path.IsPathRooted(candidate) && File.Exists(candidate)) return candidate;
            return null;
        }

        private static bool HasControllingTerminal()
        {
            try
            {
                using Microsoft.Win32.SafeHandles.SafeFileHandle terminal = File.OpenHandle("/dev/tty", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }
}
