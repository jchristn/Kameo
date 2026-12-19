namespace Kameo.Core
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Text;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>Resolves native commands and npm Windows shims without passing user arguments through cmd.exe.</summary>
    public static class ExecutableResolver
    {
        // Matches the shim's real invocation: a %dp0%-rooted .exe/.js target immediately before the "%*" argument
        // forwarder. Anchoring on "%*" skips the "IF EXIST \"%dp0%\node.exe\"" probe that modern npm .cmd shims emit
        // first, which would otherwise resolve the harness to node.exe. Resolve() routes .js/.cjs/.mjs through node.
        private static readonly Regex _NpmScript = new Regex("\"%~?dp0%?[\\\\/]?([^\"]+\\.(?:exe|js|cjs|mjs))\"\\s*%\\*", RegexOptions.IgnoreCase);

        private const string _NotFound = "The harness executable was not found on PATH, in your login shell's PATH, or in the usual install folders. Install it, or set its executable path in the profile.";

        // Where the harness installers and common package managers put commands, relative to the home directory.
        private static readonly string[] _HomeDirectories = OperatingSystem.IsWindows()
            ? new[] { ".local/bin", "AppData/Roaming/npm", "AppData/Local/pnpm", "AppData/Local/Volta/bin", "scoop/shims", ".bun/bin", ".dotnet/tools" }
            : new[] { ".local/bin", "bin", ".npm-global/bin", ".volta/bin", ".bun/bin", "Library/pnpm", ".local/share/pnpm", ".local/share/mise/shims", ".asdf/shims", ".cargo/bin", ".dotnet/tools" };
        private static readonly string[] _SystemDirectories = { "/opt/homebrew/bin", "/usr/local/bin", "/home/linuxbrew/.linuxbrew/bin", "/snap/bin" };

        /// <summary>
        /// Resolves a child command using this process's PATH, then the login shell's PATH and the usual install folders.
        /// When the wider search is needed, the child also receives that PATH so it can find its own tools, such as node.
        /// </summary>
        /// <exception cref="FileNotFoundException">The command is in none of those places.</exception>
        public static Task<ProcessStartInfo> ResolveAsync(ProcessStartInfo start, CancellationToken cancellationToken) =>
            ResolveAsync(start, SearchDirectories(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), LoginShellPath.GetAsync, cancellationToken);

        internal static async Task<ProcessStartInfo> ResolveAsync(ProcessStartInfo start, IReadOnlyList<string> directories, string home, Func<CancellationToken, Task<string?>> shellPath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(start);
            string? found = Find(start.FileName, directories);
            if (found != null && InterpreterFound(found, directories)) return Resolve(start, directories);
            // A missing absolute path cannot be helped by a wider search.
            if (found == null && HasDirectory(start.FileName)) throw new FileNotFoundException(_NotFound);
            List<string> extended = new List<string>();
            HashSet<string> seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            // The shell's order comes first so Kameo picks the same copy as the user's terminal.
            AddDirectories(extended, seen, await shellPath(cancellationToken).ConfigureAwait(false));
            foreach (string directory in directories) if (seen.Add(directory)) extended.Add(directory);
            foreach (string directory in CommonDirectories(home)) if (Directory.Exists(directory) && seen.Add(directory)) extended.Add(directory);
            ProcessStartInfo resolved = Resolve(start, extended);
            resolved.Environment["PATH"] = string.Join(Path.PathSeparator, extended);
            return resolved;
        }

        /// <summary>Resolves a child command using only this process's PATH. JavaScript entries are run with node and separate argument values.</summary>
        public static ProcessStartInfo Resolve(ProcessStartInfo start) => Resolve(start, SearchDirectories());

        private static ProcessStartInfo Resolve(ProcessStartInfo start, IReadOnlyList<string> directories)
        {
            ArgumentNullException.ThrowIfNull(start);
            string resolved = Find(start.FileName, directories) ?? throw new FileNotFoundException(_NotFound);
            string extension = Path.GetExtension(resolved);
            if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                Match match = _NpmScript.Match(File.ReadAllText(resolved));
                if (!match.Success) throw new InvalidOperationException("This batch launcher is not an npm shim. Set the profile executable to its .exe or JavaScript entry point.");
                resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(resolved)!, match.Groups[1].Value));
                if (!File.Exists(resolved)) throw new FileNotFoundException("The npm launcher's target executable is missing.");
                extension = Path.GetExtension(resolved);
            }
            if (extension is ".js" or ".cjs" or ".mjs")
            {
                start.FileName = Find("node", directories) ?? throw new FileNotFoundException("Node.js is required to launch this harness.");
                start.ArgumentList.Insert(0, resolved);
            }
            else start.FileName = resolved;
            return start;
        }

        /// <summary>Finds an executable by absolute path or PATH, including standard Windows extensions.</summary>
        public static string? Find(string command) => Find(command, SearchDirectories());

        private static string? Find(string command, IReadOnlyList<string> directories)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(command);
            if (Path.IsPathRooted(command)) return File.Exists(command) ? command : null;
            if (HasDirectory(command))
                return File.Exists(command) ? Path.GetFullPath(command) : null;
            // On Windows the npm global bin holds both a .cmd shim and an extensionless sh script; the sh script is not a
            // runnable PE. Probe real Windows extensions first so a bare "claude" resolves to claude.cmd, not the sh file.
            string[] extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
            foreach (string directory in directories)
                foreach (string extension in extensions)
                {
                    string path = Path.Combine(directory, command + extension);
                    if (File.Exists(path)) return path;
                }
            return null;
        }

        // Lists the process PATH directories first, then on Windows the persisted user and machine PATH. A desktop
        // session launched before an installer appended to PATH keeps a stale process copy, so a harness the user can
        // already run from a new terminal is still resolved. Each directory is visited once, in order.
        private static List<string> SearchDirectories()
        {
            List<string> directories = new List<string>();
            HashSet<string> seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            string?[] sources = OperatingSystem.IsWindows()
                ? new[] { Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User), Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) }
                : new[] { Environment.GetEnvironmentVariable("PATH") };
            foreach (string? source in sources) AddDirectories(directories, seen, source);
            return directories;
        }

        private static void AddDirectories(List<string> directories, HashSet<string> seen, string? path)
        {
            foreach (string directory in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = directory.Trim('"');
                if (trimmed.Length > 0 && seen.Add(trimmed)) directories.Add(trimmed);
            }
        }

        private static IEnumerable<string> CommonDirectories(string home)
        {
            if (home.Length > 0)
                foreach (string directory in _HomeDirectories) yield return Path.GetFullPath(Path.Combine(home, directory));
            if (OperatingSystem.IsWindows()) yield break;
            foreach (string directory in _SystemDirectories) yield return directory;
        }

        private static bool HasDirectory(string command) =>
            Path.IsPathRooted(command) || command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar);

        // npm installs commands as "#!/usr/bin/env node" scripts, which fail to start when node is not on the child's PATH.
        private static bool InterpreterFound(string path, IReadOnlyList<string> directories)
        {
            if (Path.GetExtension(path).ToLowerInvariant() is ".js" or ".cjs" or ".mjs") return Find("node", directories) != null;
            if (OperatingSystem.IsWindows()) return true;
            byte[] buffer = new byte[256];
            int count;
            try { using FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); count = file.ReadAtLeast(buffer, buffer.Length, false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
            string line = Encoding.ASCII.GetString(buffer, 0, count).Split('\n')[0].TrimEnd('\r');
            const string prefix = "#!/usr/bin/env ";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return true;
            string[] words = line[prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string? interpreter = Array.Find(words, word => !word.StartsWith('-') && !word.Contains('='));
            return interpreter == null || Find(interpreter, directories) != null;
        }
    }
}
