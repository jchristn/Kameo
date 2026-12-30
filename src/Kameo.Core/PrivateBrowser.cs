namespace Kameo.Core
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Xml;
    using System.Xml.Linq;

    /// <summary>
    /// Opens provider sign-in pages in a private browser window, so an account the browser is already signed in to is not
    /// used by mistake. Uses the default browser when it supports this, otherwise another installed one. Safari does not.
    /// </summary>
    public static class PrivateBrowser
    {
        /// <summary>Set for a harness whose browser command is the Kameo CLI, so the CLI treats its argument as an address.</summary>
        public const string HelperVariable = "KAMEO_BROWSER_HELPER";

        private const string _Preference = "sign-in-private-window";

        internal static readonly IReadOnlyList<PrivateBrowserApp> Browsers = new[]
        {
            new PrivateBrowserApp("chrome", "Google Chrome", "Google/Chrome/Application/chrome.exe", new[] { "google-chrome", "google-chrome-stable" }, "--incognito"),
            new PrivateBrowserApp("edge", "Microsoft Edge", "Microsoft/Edge/Application/msedge.exe", new[] { "microsoft-edge", "microsoft-edge-stable" }, "--inprivate"),
            new PrivateBrowserApp("brave", "Brave Browser", "BraveSoftware/Brave-Browser/Application/brave.exe", new[] { "brave-browser", "brave" }, "--incognito"),
            new PrivateBrowserApp("firefox", "Firefox", "Mozilla Firefox/firefox.exe", new[] { "firefox" }, "--private-window"),
            new PrivateBrowserApp("vivaldi", "Vivaldi", "Vivaldi/Application/vivaldi.exe", new[] { "vivaldi", "vivaldi-stable" }, "--incognito"),
            new PrivateBrowserApp("chromium", "Chromium", "Chromium/Application/chrome.exe", new[] { "chromium", "chromium-browser" }, "--incognito")
        };

        /// <summary>Whether sign-ins use a private window. On unless turned off.</summary>
        /// <param name="store">The profile store holding the preference.</param>
        public static bool IsEnabled(ProfileStore store)
        {
            ArgumentNullException.ThrowIfNull(store);
            return store.Preference(_Preference) != "off";
        }

        /// <summary>Saves whether sign-ins use a private window.</summary>
        /// <param name="store">The profile store holding the preference.</param>
        /// <param name="enabled">False to use the browser's ordinary window.</param>
        public static void SetEnabled(ProfileStore store, bool enabled)
        {
            ArgumentNullException.ThrowIfNull(store);
            store.SetPreference(_Preference, enabled ? "on" : "off");
        }

        /// <summary>Whether an installed browser can open a private window.</summary>
        public static bool IsAvailable() => Browsers.Any(browser => Locate(browser) != null);

        /// <summary>Opens a sign-in address in a private window, or an ordinary one when no installed browser supports that.</summary>
        /// <param name="address">An absolute HTTPS address.</param>
        /// <param name="cancellationToken">Cancels finding the default browser.</param>
        /// <exception cref="ArgumentException">The address is not absolute HTTPS.</exception>
        public static async Task OpenAsync(string address, CancellationToken cancellationToken)
        {
            string url = Validate(address);
            PrivateBrowserApp? browser = Choose(await DefaultBrowserAsync(cancellationToken).ConfigureAwait(false), candidate => Locate(candidate) != null);
            ProcessStartInfo start = browser == null ? Ordinary(url) : Command(browser, Locate(browser)!, url);
            if (!start.UseShellExecute)
            {
                // xdg-open and browsers must not call back into Kameo through the command a harness was given.
                start.Environment.Remove("BROWSER");
                start.Environment.Remove(HelperVariable);
            }
            using Process? process = Process.Start(start);
        }

        internal static string Validate(string address)
        {
            ArgumentNullException.ThrowIfNull(address);
            // Harnesses quote the address for Windows.
            string text = address.Trim().Trim('"');
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("A sign-in address must use HTTPS.", nameof(address));
            return uri.AbsoluteUri;
        }

        /// <summary>Prefers the default browser, then the first installed browser in list order.</summary>
        internal static PrivateBrowserApp? Choose(string defaultBrowser, Func<PrivateBrowserApp, bool> installed) =>
            Browsers.FirstOrDefault(browser => defaultBrowser.Contains(browser.Token, StringComparison.OrdinalIgnoreCase) && installed(browser))
                ?? Browsers.FirstOrDefault(installed);

        internal static ProcessStartInfo Command(PrivateBrowserApp browser, string location, string url)
        {
            bool bundle = location.EndsWith(".app", StringComparison.Ordinal);
            ProcessStartInfo start = new ProcessStartInfo(bundle ? "/usr/bin/open" : location) { UseShellExecute = false };
            // A new instance hands its arguments to a browser that is already running; without -n, open drops them.
            if (bundle) foreach (string argument in new[] { "-n", "-a", location, "--args" }) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(browser.Argument);
            start.ArgumentList.Add(url);
            return start;
        }

        private static ProcessStartInfo Ordinary(string url)
        {
            if (OperatingSystem.IsWindows()) return new ProcessStartInfo(url) { UseShellExecute = true };
            ProcessStartInfo start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(url);
            return start;
        }

        private static string? Locate(PrivateBrowserApp browser)
        {
            if (OperatingSystem.IsMacOS())
                return new[] { "/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications") }
                    .Select(folder => Path.Combine(folder, browser.MacName + ".app")).FirstOrDefault(Directory.Exists);
            if (OperatingSystem.IsWindows())
                return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData }
                    .Select(Environment.GetFolderPath).Where(folder => folder.Length > 0).Select(folder => Path.GetFullPath(Path.Combine(folder, browser.WindowsPath))).FirstOrDefault(File.Exists);
            return browser.LinuxCommands.Select(ExecutableResolver.Find).FirstOrDefault(path => path != null);
        }

        // Returns text naming the default browser, or an empty string when it cannot be determined.
        private static async Task<string> DefaultBrowserAsync(CancellationToken cancellationToken)
        {
            if (OperatingSystem.IsWindows())
                return await OutputAsync("reg.exe", new[] { "query", "HKCU\\Software\\Microsoft\\Windows\\Shell\\Associations\\UrlAssociations\\https\\UserChoice", "/v", "ProgId" }, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsMacOS()) return await OutputAsync("xdg-settings", new[] { "get", "default-web-browser" }, cancellationToken).ConfigureAwait(false);
            string settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Preferences/com.apple.LaunchServices/com.apple.launchservices.secure.plist");
            return MacDefault(await OutputAsync("/usr/bin/plutil", new[] { "-convert", "xml1", "-o", "-", settings }, cancellationToken).ConfigureAwait(false));
        }

        /// <summary>Returns the HTTPS handler's bundle identifier from macOS's XML handler list, or an empty string.</summary>
        internal static string MacDefault(string settings)
        {
            if (settings.Length == 0) return "";
            XDocument document;
            try
            {
                // The property list's document type names an address; never fetch it.
                using XmlReader reader = XmlReader.Create(new StringReader(settings), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
                document = XDocument.Load(reader);
            }
            catch (XmlException) { return ""; }
            foreach (XElement handler in document.Descendants("dict"))
                if (Value(handler, "LSHandlerURLScheme") == "https") return Value(handler, "LSHandlerRoleAll");
            return "";
        }

        private static string Value(XElement dictionary, string name) =>
            dictionary.Elements("key").FirstOrDefault(key => key.Value == name)?.ElementsAfterSelf().FirstOrDefault()?.Value ?? "";

        private static async Task<string> OutputAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            ProcessStartInfo start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            start.Environment.Remove("BROWSER");
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using Process process = new Process { StartInfo = start };
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception) { return ""; }
            try
            {
                Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token);
                string output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return process.ExitCode == 0 ? output : "";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return ""; }
            finally { if (!process.HasExited) process.Kill(true); }
        }
    }
}
