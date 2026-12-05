namespace Kameo.Desktop
{
    using System;
    using Kameo.Core;

    /// <summary>
    /// The tray's Start at Login setting. It reads and writes the same per-user entry as the run-at-startup scripts, and
    /// reports an installer's machine-wide registration, which only uninstalling removes, without changing it.
    /// </summary>
    internal sealed class LoginStartup
    {
        private readonly string? _Platform;
        private readonly string? _UserHome;
        private readonly string? _SystemRoot;
        private readonly string? _Executable;
        private readonly string _Root;

        /// <summary>Creates the setting for a platform, home, and executable. Null values use the current process and user.</summary>
        /// <param name="platform">windows, macos, or linux; null where Start at Login is not offered.</param>
        /// <param name="userHome">The user's home directory, or null for the current user.</param>
        /// <param name="systemRoot">The file system root searched for installer entries, or null for the real system.</param>
        /// <param name="executable">The desktop executable to start, or null when it is unknown.</param>
        /// <param name="root">The Kameo data directory, passed on as KAMEO_HOME.</param>
        internal LoginStartup(string? platform, string? userHome, string? systemRoot, string? executable, string root)
        {
            _Platform = platform;
            _UserHome = userHome;
            _SystemRoot = systemRoot;
            _Executable = executable;
            _Root = root;
        }

        /// <summary>The setting for this process: its platform and executable (an AppImage's own file rather than its mount).</summary>
        /// <param name="root">The Kameo data directory.</param>
        /// <returns>The setting.</returns>
        internal static LoginStartup ForCurrentProcess(string root)
        {
            string? appImage = Environment.GetEnvironmentVariable("APPIMAGE");
            return new LoginStartup(StartupRegistration.DesktopPlatform(), null, null,
                string.IsNullOrEmpty(appImage) ? Environment.ProcessPath : appImage, root);
        }

        /// <summary>Whether the tray offers Start at Login.</summary>
        internal bool IsSupported => _Platform != null && !string.IsNullOrEmpty(_Executable);

        /// <summary>Whether an installer registered Kameo to start at login.</summary>
        internal bool IsInstallerManaged => _Platform != null && StartupRegistration.IsInstallerManaged(_Platform, _SystemRoot);

        /// <summary>Whether Kameo starts at login, through either the per-user entry or an installer.</summary>
        internal bool IsEnabled => _Platform != null && (IsInstallerManaged || StartupRegistration.IsInstalled(_Platform, _UserHome));

        /// <summary>Adds or removes the per-user startup entry.</summary>
        /// <param name="enabled">True to start Kameo in the tray at login.</param>
        internal void Set(bool enabled)
        {
            if (!IsSupported) throw new InvalidOperationException("Start at Login is not available here.");
            if (enabled) StartupRegistration.Install(_Platform!, _Executable!, _Root, _UserHome);
            else StartupRegistration.Remove(_Platform!, _UserHome);
        }
    }
}
