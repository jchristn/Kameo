namespace Kameo.Core
{
    using System;
    using System.IO;
    using System.Runtime.Versioning;
    using System.Security;
    using System.Text;
    using Microsoft.Win32;

    /// <summary>Per-user startup registration for source builds. Does not require administrative privileges.</summary>
    public static class StartupRegistration
    {
        private const string BeginMarker = "# BEGIN KAMEO STARTUP";
        private const string EndMarker = "# END KAMEO STARTUP";

        /// <summary>The reverse-DNS identifier the installers use, matching <c>project.identifier</c> in publisher.json.</summary>
        public const string InstallerIdentifier = "ai.latticetech.kameo";

        /// <summary>The macOS LaunchAgent label the .pkg installs, matching <c>agent.label</c> in publisher.json.</summary>
        public const string InstallerLabel = InstallerIdentifier + ".agent";

        /// <summary>The Windows Run value the setup program writes, matching <c>agent.windowsName</c> in publisher.json.</summary>
        public const string InstallerWindowsName = "Kameo Agent";

        /// <summary>Registers the supplied desktop executable for the user's next desktop or WSL shell login.</summary>
        public static void Install(string platform, string executable, string root, string? userHome = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executable);
            if (!File.Exists(executable)) throw new FileNotFoundException("Build Kameo before registering startup.");
            string home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string path = RegistrationPath(platform, home);
            string content;
            switch (platform)
            {
                case "windows":
                    content = "@echo off\r\nsetlocal DisableDelayedExpansion\r\nset \"KAMEO_HOME=" + Batch(root) + "\"\r\nstart \"\" \"" + Batch(executable) + "\" --tray\r\n";
                    break;
                case "macos":
                    content = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\"><plist version=\"1.0\"><dict><key>Label</key><string>com.kameo.tray</string><key>ProgramArguments</key><array><string>" + SecurityElement.Escape(executable) + "</string><string>--tray</string></array><key>EnvironmentVariables</key><dict><key>KAMEO_HOME</key><string>" + SecurityElement.Escape(root) + "</string></dict><key>RunAtLoad</key><true/></dict></plist>";
                    break;
                case "linux":
                    content = "[Desktop Entry]\nType=Application\nName=Kameo\nComment=Agent credential profiles\nExec=env " + DesktopQuote("KAMEO_HOME=" + root) + " " + DesktopQuote(executable) + " --tray\nTerminal=false\nX-GNOME-Autostart-enabled=true\n";
                    break;
                case "wsl": case "wsl2":
                    string cli = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..", "cli", "kameo"));
                    content = "#!/bin/sh\nif [ -n \"${DISPLAY:-}${WAYLAND_DISPLAY:-}\" ] && ! KAMEO_HOME=" + Shell(root) + " " + Shell(cli) + " desktop-status >/dev/null 2>&1; then\n  KAMEO_HOME=" + Shell(root) + " nohup " + Shell(executable) + " --tray >/dev/null 2>&1 &\nfi\n";
                    foreach (string shellFile in new[] { ".bashrc", ".zshrc" })
                    {
                        string shellPath = Path.Combine(home, shellFile);
                        string original = File.Exists(shellPath) ? File.ReadAllText(shellPath) : "";
                        string block = BeginMarker + "\n[ ! -f " + Shell(path) + " ] || . " + Shell(path) + "\n" + EndMarker;
                        WriteConfig(shellPath, StripBlock(original).TrimEnd() + "\n\n" + block + "\n");
                    }
                    break;
                default: throw new ArgumentException("Unsupported startup platform.", nameof(platform));
            }
            WriteConfig(path, content);
        }

        /// <summary>Removes only Kameo's startup entry and managed WSL shell blocks.</summary>
        public static void Remove(string platform, string? userHome = null)
        {
            string home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string path = RegistrationPath(platform, home);
            PrivateFiles.CheckPath(path);
            if (File.Exists(path)) File.Delete(path);
            if (platform is "wsl" or "wsl2")
                foreach (string shellFile in new[] { ".bashrc", ".zshrc" })
                {
                    string shellPath = Path.Combine(home, shellFile);
                    if (File.Exists(shellPath)) WriteConfig(shellPath, StripBlock(File.ReadAllText(shellPath)));
                }
        }

        /// <summary>Whether Kameo's per-user startup entry exists.</summary>
        /// <param name="platform">windows, macos, linux, wsl, or wsl2.</param>
        /// <param name="userHome">The user's home directory, or null for the current user.</param>
        /// <returns>True when the entry exists.</returns>
        public static bool IsInstalled(string platform, string? userHome = null)
        {
            string home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return File.Exists(RegistrationPath(platform, home));
        }

        /// <summary>
        /// Whether an installer registered Kameo to start at login: the macOS .pkg LaunchAgent, the Linux package's autostart
        /// entry, or the Windows setup program's Run value. That registration is machine-wide and is removed by uninstalling.
        /// </summary>
        /// <param name="platform">windows, macos, or linux. Other platforms return false.</param>
        /// <param name="systemRoot">The file system root to search, or null for the real system (and, on Windows, the registry).</param>
        /// <returns>True when an installer's startup registration exists.</returns>
        public static bool IsInstallerManaged(string platform, string? systemRoot = null)
        {
            if (platform == "windows") return systemRoot == null && OperatingSystem.IsWindows() && WindowsRunValueExists();
            string? path = InstallerRegistrationPath(platform, systemRoot ?? "/");
            return path != null && File.Exists(path);
        }

        /// <summary>The file an installer writes to start Kameo at login, or null where the installer uses the registry or none.</summary>
        /// <param name="platform">macos or linux.</param>
        /// <param name="systemRoot">The file system root.</param>
        /// <returns>The path, or null.</returns>
        public static string? InstallerRegistrationPath(string platform, string systemRoot) => platform switch
        {
            "macos" => Path.Combine(systemRoot, "Library", "LaunchAgents", InstallerLabel + ".plist"),
            "linux" => Path.Combine(systemRoot, "etc", "xdg", "autostart", InstallerIdentifier + ".desktop"),
            _ => null
        };

        /// <summary>The startup platform of a desktop process: windows, macos, or linux. Null under WSL, where startup needs a shell.</summary>
        /// <returns>The platform name, or null.</returns>
        public static string? DesktopPlatform()
        {
            if (OperatingSystem.IsWindows()) return "windows";
            if (OperatingSystem.IsMacOS()) return "macos";
            if (!OperatingSystem.IsLinux()) return null;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WSL_DISTRO_NAME"))) return null;
            try
            {
                if (File.Exists("/proc/version") && File.ReadAllText("/proc/version").Contains("microsoft", StringComparison.OrdinalIgnoreCase)) return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return "linux";
        }

        /// <summary>Returns the per-user registration path, useful for diagnostics.</summary>
        public static string RegistrationPath(string platform, string home) => platform switch
        {
            "windows" => Path.Combine(home, "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs", "Startup", "Kameo.cmd"),
            "macos" => Path.Combine(home, "Library", "LaunchAgents", "com.kameo.tray.plist"),
            "linux" => Path.Combine(home, ".config", "autostart", "kameo.desktop"),
            "wsl" or "wsl2" => Path.Combine(home, ".config", "kameo", "startup.sh"),
            _ => throw new ArgumentException("Unsupported startup platform.", nameof(platform))
        };

        [SupportedOSPlatform("windows")]
        private static bool WindowsRunValueExists()
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey? run = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
                    if (run?.GetValue(InstallerWindowsName) != null) return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
            return false;
        }

        private static void WriteConfig(string path, string content)
        {
            // Shared configuration directories retain their existing permissions.
            PrivateFiles.CheckPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        private static string StripBlock(string content)
        {
            int start = content.IndexOf(BeginMarker, StringComparison.Ordinal);
            if (start < 0) return content;
            int end = content.IndexOf(EndMarker, start, StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException("The Kameo startup block is incomplete. Restore its END KAMEO STARTUP marker before retrying.");
            return content.Remove(start, end + EndMarker.Length - start);
        }
        private static string Shell(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        private static string Batch(string value)
        {
            if (value.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0) throw new ArgumentException("The startup path contains invalid characters.");
            return value.Replace("%", "%%", StringComparison.Ordinal);
        }
        private static string DesktopQuote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal) + "\"";
    }
}
