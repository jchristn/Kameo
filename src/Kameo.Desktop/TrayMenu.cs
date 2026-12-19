namespace Kameo.Desktop
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Avalonia.Controls;
    using Kameo.Core;

    /// <summary>
    /// Builds the tray icon's native menu: a disabled version line, About and Manage Profiles..., for each harness a Lowest
    /// usage launcher (Claude Code, Codex, and Antigravity with two or more native logins) and a submenu per profile with Launch... and
    /// Use as default, Add Profile..., Start at Login, a Help submenu, and Quit. Every launch opens the launch options
    /// dialog, without the manager window unless a failure must be reported.
    /// </summary>
    internal sealed class TrayMenu
    {
        private readonly ProfileStore _Store;
        private readonly MainWindow _Window;
        private readonly Action _Show;
        private readonly Action _Quit;
        private readonly Action<string> _Open;
        private readonly LoginStartup _Startup;
        private string _Fingerprint = "";

        /// <summary>Creates a tray menu over a profile store and the manager window that reports launch failures.</summary>
        /// <param name="store">The local profile store.</param>
        /// <param name="window">The manager window used for launches, folder picking, and the About dialog.</param>
        /// <param name="show">Shows and activates the manager window.</param>
        /// <param name="quit">Quits the application.</param>
        /// <param name="open">Opens a URL or folder; null uses the platform shell.</param>
        /// <param name="startup">The Start at Login setting; null uses this process and user.</param>
        internal TrayMenu(ProfileStore store, MainWindow window, Action show, Action quit, Action<string>? open = null, LoginStartup? startup = null)
        {
            _Store = store;
            _Window = window;
            _Show = show;
            _Quit = quit;
            _Open = open ?? ShellOpener.Open;
            _Startup = startup ?? LoginStartup.ForCurrentProcess(store.Root);
        }

        /// <summary>The menu attached to the tray icon. It is updated in place and never replaced.</summary>
        internal NativeMenu Menu { get; } = new NativeMenu();

        /// <summary>Rebuilds the menu items when profile names, kinds, selections, or the Start at Login state changed.</summary>
        internal void Refresh()
        {
            IReadOnlyList<Profile> profiles = _Store.List();
            bool startupSupported = _Startup.IsSupported;
            bool startupManaged = startupSupported && _Startup.IsInstallerManaged;
            bool startupEnabled = startupSupported && _Startup.IsEnabled;
            string fingerprint = string.Join("|", profiles.Select(profile => profile.Id + profile.Name + profile.Kind + profile.IsActive))
                + "|startup:" + startupSupported + startupManaged + startupEnabled;
            if (Menu.Items.Count > 0 && fingerprint == _Fingerprint) return;
            _Fingerprint = fingerprint;
            Menu.Items.Clear();
            // The running version, like the Mux and Armada Harbor trays: a disabled first line.
            Menu.Add(new NativeMenuItem(VersionLine()) { IsEnabled = false });
            Menu.Add(new NativeMenuItemSeparator());
            Menu.Add(NativeMenus.Item("About Kameo", ShowAbout));
            Menu.Add(NativeMenus.Item("Manage Profiles...", _Show));
            Menu.Add(new NativeMenuItemSeparator());
            foreach (HarnessKind harness in HarnessCatalog.All)
            {
                NativeMenu choices = new NativeMenu();
                List<Profile> harnessProfiles = profiles.Where(profile => profile.Harness == harness).ToList();
                if (MainWindow.OffersLowestUsage(harness, harnessProfiles))
                {
                    choices.Add(NativeMenus.Item("Lowest usage...", () => _ = LaunchLowestAsync(harness, CancellationToken.None)));
                    choices.Add(new NativeMenuItemSeparator());
                }
                foreach (Profile profile in harnessProfiles)
                {
                    NativeMenuItem use = NativeMenus.Item("Use as default", () => Select(profile));
                    use.ToggleType = MenuItemToggleType.CheckBox;
                    use.IsChecked = profile.IsActive;
                    use.IsEnabled = !profile.IsActive;
                    NativeMenuItem item = NativeMenus.Submenu(NativeMenus.Escape(profile.Name),
                        NativeMenus.Item("Launch...", () => _ = LaunchAsync(profile.Id, CancellationToken.None)),
                        new NativeMenuItemSeparator(),
                        use);
                    // The tick marks the profile that kameo commands and other launch shortcuts use.
                    item.ToggleType = MenuItemToggleType.Radio;
                    item.IsChecked = profile.IsActive;
                    choices.Add(item);
                }
                if (harnessProfiles.Count == 0) choices.Add(new NativeMenuItem("No profiles yet") { IsEnabled = false });
                Menu.Add(new NativeMenuItem(HarnessCatalog.Name(harness)) { Menu = choices });
            }
            Menu.Add(NativeMenus.Item("Add Profile...", AddProfile));
            if (startupSupported)
            {
                Menu.Add(new NativeMenuItemSeparator());
                // An installer's registration is machine-wide and only uninstalling removes it, so the tray shows it without changing it.
                NativeMenuItem startup = NativeMenus.Item(startupManaged ? "Start at Login (set by installer)" : "Start at Login", () => SetStartup(!startupEnabled));
                startup.ToggleType = MenuItemToggleType.CheckBox;
                startup.IsChecked = startupEnabled;
                startup.IsEnabled = !startupManaged;
                Menu.Add(startup);
            }
            Menu.Add(new NativeMenuItemSeparator());
            Menu.Add(HelpMenu.Create(Open, _Store.Root, null));
            Menu.Add(new NativeMenuItemSeparator());
            Menu.Add(NativeMenus.Item("Quit Kameo", _Quit));
        }

        /// <summary>The tray's version line, such as "Kameo v1.0.0".</summary>
        /// <returns>The product name and version.</returns>
        internal static string VersionLine()
        {
            return "Kameo v" + ProductInfo.Version;
        }

        private void ShowAbout()
        {
            _Show();
            _Window.ShowAbout();
        }

        private void AddProfile()
        {
            _Show();
            _Window.AddProfile();
        }

        private void SetStartup(bool enabled)
        {
            try
            {
                _Startup.Set(enabled);
                Refresh();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                _Show();
                _Window.Report(enabled ? "Could not turn on Start at Login. Check access to your startup folder." : "Could not turn off Start at Login. Check access to your startup folder.");
            }
        }

        private void Open(string target)
        {
            try { _Open(target); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                _Show();
                _Window.Report("Could not open " + target + ".");
            }
        }

        private async Task LaunchAsync(string id, CancellationToken cancellationToken)
        {
            // Only the options dialog comes forward, even when the manager is open behind other apps. The manager is
            // shown only so a failure message is visible.
            if (!await _Window.LaunchProfileAsync(id, true, cancellationToken)) _Show();
        }

        private async Task LaunchLowestAsync(HarnessKind harness, CancellationToken cancellationToken)
        {
            if (!await _Window.LaunchLowestAsync(harness, true, cancellationToken)) _Show();
        }

        private void Select(Profile profile)
        {
            try
            {
                _Store.Select(profile.Id);
                _Window.Refresh();
                Refresh();
            }
            catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or Microsoft.Data.Sqlite.SqliteException)
            {
                _Show();
                _Window.Report("Could not select that profile. Refresh and try again.");
            }
        }
    }
}
