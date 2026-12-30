namespace Test.Shared
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Kameo.Core;
    using Touchstone.Core;

    /// <summary>Sign-in pages open in a private browser window. No browser is started and no provider is contacted.</summary>
    internal static class PrivateSignInCases
    {
        private const string _Suite = "PrivateSignIn";

        internal static TestSuiteDescriptor Build()
        {
            List<TestCaseDescriptor> cases = new List<TestCaseDescriptor>();
            void Add(string name, Func<Fixture, CancellationToken, Task> execute) => cases.Add(KameoSuites.Case(_Suite, name, execute));
            void AddSync(string name, Action<Fixture> execute) => Add(name, (fixture, cancellationToken) => { execute(fixture); return Task.CompletedTask; });

            AddSync("ClaudeUsesKameoAsBrowserOnlyForPrivateSignIn", fixture =>
            {
                Profile profile = fixture.Add(HarnessKind.Claude, "work@example.test", CredentialKind.Native);
                LaunchService launcher = new LaunchService(fixture.Store) { PrivateSignIn = true, BrowserCommand = "/opt/kameo" };
                ProcessStartInfo login = launcher.Prepare(profile, Array.Empty<string>(), true).StartInfo;
                Fixture.Check(login.Environment["BROWSER"] == "/opt/kameo" && login.Environment[PrivateBrowser.HelperVariable] == "1", "Claude was not given Kameo as its browser.");
                Fixture.Check(login.ArgumentList.SequenceEqual(new[] { "auth", "login", "--email", "work@example.test" }), "The email hint was lost.");
                foreach (ProcessStartInfo start in new[]
                {
                    launcher.Prepare(profile, Array.Empty<string>()).StartInfo,
                    new LaunchService(fixture.Store) { BrowserCommand = "/opt/kameo" }.Prepare(profile, Array.Empty<string>(), true).StartInfo,
                    new LaunchService(fixture.Store) { PrivateSignIn = true, BrowserCommand = "/usr/bin/dotnet" }.Prepare(profile, Array.Empty<string>(), true).StartInfo
                })
                    Fixture.Check(!start.Environment.ContainsKey(PrivateBrowser.HelperVariable), "The browser was replaced outside a private sign-in.");
            });
            AddSync("BrowserChoiceAndCommands", fixture =>
            {
                Fixture.Check(PrivateBrowser.Choose("org.mozilla.firefox", browser => true)!.Token == "firefox" && PrivateBrowser.Choose("MSEdgeHTM", browser => true)!.Token == "edge"
                    && PrivateBrowser.Choose("com.google.chrome", browser => true)!.Token == "chrome" && PrivateBrowser.Choose("chromium.desktop", browser => true)!.Token == "chromium", "The default browser was not preferred.");
                Fixture.Check(PrivateBrowser.Choose("com.apple.safari", browser => browser.Token == "brave")!.Token == "brave" && PrivateBrowser.Choose("", browser => false) == null, "An unsupported default did not fall back to an installed browser.");
                foreach (PrivateBrowserApp browser in PrivateBrowser.Browsers)
                {
                    ProcessStartInfo bundle = PrivateBrowser.Command(browser, "/Applications/A B.app", "https://example.test/?a=1&b=2");
                    Fixture.Check(bundle.FileName == "/usr/bin/open" && bundle.ArgumentList.SequenceEqual(new[] { "-n", "-a", "/Applications/A B.app", "--args", browser.Argument, "https://example.test/?a=1&b=2" }), "The macOS command is wrong.");
                    ProcessStartInfo direct = PrivateBrowser.Command(browser, "/usr/bin/browser", "https://example.test/");
                    Fixture.Check(direct.FileName == "/usr/bin/browser" && direct.ArgumentList.SequenceEqual(new[] { browser.Argument, "https://example.test/" }), "The browser command is wrong.");
                }
            });
            AddSync("OnlyHttpsAddressesOpen", fixture =>
            {
                Fixture.Check(PrivateBrowser.Validate("\"https://example.test/a?b=c%40d\"") == "https://example.test/a?b=c%40d", "A quoted address changed.");
                foreach (string address in new[] { "", "http://example.test/", "file:///etc/passwd", "--incognito", "javascript:alert(1)", "example.test" })
                    Fixture.Throws<ArgumentException>(() => PrivateBrowser.Validate(address));
            });
            AddSync("MacDefaultBrowserIsRead", fixture =>
            {
                string settings = "<?xml version=\"1.0\"?><!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\"><plist><dict><key>LSHandlers</key><array>"
                    + "<dict><key>LSHandlerRoleAll</key><string>com.example.mail</string><key>LSHandlerURLScheme</key><string>mailto</string></dict>"
                    + "<dict><key>LSHandlerPreferredVersions</key><dict><key>LSHandlerRoleAll</key><string>-</string></dict><key>LSHandlerRoleAll</key><string>com.google.chrome</string><key>LSHandlerURLScheme</key><string>https</string></dict>"
                    + "</array></dict></plist>";
                Fixture.Check(PrivateBrowser.MacDefault(settings) == "com.google.chrome", "The default browser was not found.");
                Fixture.Check(PrivateBrowser.MacDefault("") == "" && PrivateBrowser.MacDefault("not xml") == "" && PrivateBrowser.MacDefault("<plist/>") == "", "Unreadable settings were not ignored.");
            });
            AddSync("PreferenceDefaultsOnAndPersists", fixture =>
            {
                Fixture.Check(PrivateBrowser.IsEnabled(fixture.Store), "Private sign-in should be on by default.");
                PrivateBrowser.SetEnabled(fixture.Store, false);
                Fixture.Check(!PrivateBrowser.IsEnabled(new ProfileStore(fixture.Root)), "Turning off private sign-in was not saved.");
            });
            Add("CodexSignsInThroughAppServer", async (fixture, cancellationToken) =>
            {
                Profile profile = Codex(fixture, "ok");
                string directory = fixture.Store.ProfileDirectory(profile.Id);
                List<string> opened = new List<string>();
                int exit = await Launcher(fixture, profile, opened).RunAsync(profile.Id, Array.Empty<string>(), true, cancellationToken).ConfigureAwait(false);
                Fixture.Check(exit == 0 && opened.SequenceEqual(new[] { "https://auth.example.test/authorize?state=synthetic" }), "Codex's sign-in page was not opened once.");
                Fixture.Check(PrivateFiles.Read(Path.Combine(directory, "auth.json")).Contains("synthetic-signed-in", StringComparison.Ordinal), "Codex's login was not kept.");
                fixture.Store.Update(profile);
            });
            Add("CodexFailedSignInIsReported", async (fixture, cancellationToken) =>
            {
                Profile profile = Codex(fixture, "denied");
                int exit = await Launcher(fixture, profile, new List<string>()).RunAsync(profile.Id, Array.Empty<string>(), true, cancellationToken).ConfigureAwait(false);
                Fixture.Check(exit == 1, "A failed sign-in reported success.");
            });
            Add("OlderCodexFallsBackToItsOwnLogin", async (fixture, cancellationToken) =>
            {
                Profile profile = Codex(fixture, "old");
                List<string> opened = new List<string>();
                int exit = await Launcher(fixture, profile, opened).RunAsync(profile.Id, Array.Empty<string>(), true, cancellationToken).ConfigureAwait(false);
                // The probe exits with 2 when it is started as "codex login" without a capture path.
                Fixture.Check(exit == 2 && opened.Count == 0, "An older Codex did not run its own login.");
            });
            Add("CodexSignInCancels", async (fixture, cancellationToken) =>
            {
                Profile profile = Codex(fixture, "ok");
                using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                LaunchService launcher = new LaunchService(fixture.Store) { PrivateSignIn = true, OpenSignInPage = (address, token) => { cancellation.Cancel(); return Task.CompletedTask; } };
                bool canceled = false;
                try { await launcher.RunAsync(profile.Id, Array.Empty<string>(), true, cancellation.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { canceled = true; }
                Fixture.Check(canceled, "The sign-in was not canceled.");
                // Requires the exclusive lease, so it fails if the canceled sign-in still holds it.
                fixture.Store.Update(profile);
            });
            return new TestSuiteDescriptor(_Suite, "Sign-in pages open in a private browser window", cases);
        }

        private static Profile Codex(Fixture fixture, string mode)
        {
            Profile profile = fixture.Add(HarnessKind.Codex, "codex@example.test", CredentialKind.Native);
            profile.Executable = Fixture.Probe();
            fixture.Store.Update(profile);
            File.WriteAllText(Path.Combine(fixture.Store.ProfileDirectory(profile.Id), "fixture-mode.txt"), mode);
            return profile;
        }

        private static LaunchService Launcher(Fixture fixture, Profile profile, List<string> opened) => new LaunchService(fixture.Store)
        {
            PrivateSignIn = true,
            OpenSignInPage = (address, token) =>
            {
                opened.Add(address);
                File.WriteAllText(Path.Combine(fixture.Store.ProfileDirectory(profile.Id), "fixture-opened.txt"), "opened");
                return Task.CompletedTask;
            }
        };
    }
}
