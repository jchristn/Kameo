namespace Kameo.Core
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net.Mail;
    using System.Text.Json.Nodes;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>Builds isolated harness environments and runs child processes without a shell.</summary>
    public sealed class LaunchService
    {
        private readonly ProfileStore _Store;
        private readonly IClaudeKeychain? _Keychain;
        private static readonly string[] _CredentialVariables =
        {
            "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_CUSTOM_HEADERS",
            "ANTHROPIC_CONFIG_DIR", "ANTHROPIC_PROFILE", "ANTHROPIC_FEDERATION_RULE_ID", "ANTHROPIC_ORGANIZATION_ID",
            "ANTHROPIC_IDENTITY_TOKEN", "ANTHROPIC_IDENTITY_TOKEN_FILE", "CLAUDE_CODE_FEDERATION_CACHE_DIR",
            "CLAUDE_SECURESTORAGE_CONFIG_DIR",
            "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR", "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR",
            "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY", "CLAUDE_CONFIG_DIR",
            "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_API_KEY", "CODEX_HOME", "CODEX_ACCESS_TOKEN",
            "GEMINI_API_KEY", "GOOGLE_API_KEY", "GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_CLOUD_ACCESS_TOKEN",
            "GOOGLE_GENAI_USE_VERTEXAI", "GOOGLE_GENAI_USE_GCA", "GOOGLE_GEMINI_BASE_URL", "GEMINI_CLI_HOME",
            "GEMINI_FORCE_ENCRYPTED_FILE_STORAGE", "GEMINI_FORCE_FILE_STORAGE", "MUX_CONFIG_DIR", "KAMEO_MUX_API_KEY",
            "AGY_ADC_AUTH", "AGY_ACCOUNT", "AGY_LLM_GATEWAY_API_KEY", "AGY_LLM_GATEWAY_URL", "AGY_LLM_GATEWAY_HEADERS",
            "AGY_CDE_ENTERPRISE_AUTH", "AGY_CDE_SEAMLESS_AUTH", "ANTIGRAVITY_GEMINI_DIR", "ANTIGRAVITY_CONFIG_REL_DIR",
            "ANTIGRAVITY_APP_DATA_DIR", "ANTIGRAVITY_CREDENTIAL_SCOPE"
        };

        /// <summary>Creates a launcher.</summary>
        public LaunchService(ProfileStore store) : this(store, OperatingSystem.IsMacOS() ? new SecurityKeychain() : null) { }

        /// <summary>Creates a launcher with an explicit Claude Keychain, or null where Claude keeps its login in a file.</summary>
        internal LaunchService(ProfileStore store, IClaudeKeychain? keychain)
        {
            _Store = store ?? throw new ArgumentNullException(nameof(store));
            _Keychain = keychain;
        }

        /// <summary>
        /// Whether a sign-in opens the provider's page in a private browser window. Applies to Claude Code, and to Codex
        /// without extra arguments. Requires the current process to be the Kameo CLI, which Claude Code runs as its browser.
        /// </summary>
        public bool PrivateSignIn { get; init; }

        /// <summary>The command Claude Code runs to open its sign-in page.</summary>
        internal string? BrowserCommand { get; init; } = Environment.ProcessPath;

        /// <summary>Opens a sign-in page that Kameo received itself.</summary>
        internal Func<string, CancellationToken, Task> OpenSignInPage { get; init; } = PrivateBrowser.OpenAsync;

        /// <summary>Prepares a child environment. Call under the profile lease before starting the process.</summary>
        /// <exception cref="ArgumentException">Arguments attempt to override profile isolation.</exception>
        public LaunchPlan Prepare(Profile profile, IReadOnlyList<string> arguments, bool login = false, string? workingDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(arguments);
            string directory = _Store.ProfileDirectory(profile.Id);
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The profile directory is missing. Recreate the profile or restore a backup.");
            ValidateArguments(profile.Harness, arguments);
            if (login && profile.Kind != CredentialKind.Native) throw new InvalidOperationException("API-key profiles do not need a browser login.");
            ProcessStartInfo start = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(profile.Executable) ? HarnessCatalog.Executable(profile.Harness) : profile.Executable,
                WorkingDirectory = Path.GetFullPath(workingDirectory ?? Environment.CurrentDirectory), UseShellExecute = false
            };
            foreach (string name in _CredentialVariables) start.Environment.Remove(name);
            start.Environment["KAMEO_PROFILE_ID"] = profile.Id;
            start.Environment["KAMEO_HOME"] = _Store.Root;

            switch (profile.Harness)
            {
                case HarnessKind.Claude:
                    start.Environment["CLAUDE_CONFIG_DIR"] = directory;
                    // Credential storage can be overridden independently of Claude's config directory.
                    start.Environment["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = directory;
                    start.Environment["ANTHROPIC_CONFIG_DIR"] = Path.Combine(directory, "anthropic");
                    if (profile.Kind == CredentialKind.ApiKey) start.Environment["ANTHROPIC_API_KEY"] = profile.ApiKey;
                    if (login)
                    {
                        start.ArgumentList.Add("auth"); start.ArgumentList.Add("login");
                        if (!arguments.Any(argument => argument == "--email" || argument.StartsWith("--email=", StringComparison.Ordinal))
                            && MailAddress.TryCreate(profile.Name, out MailAddress? address)
                            && string.Equals(address.Address, profile.Name, StringComparison.Ordinal))
                        {
                            start.ArgumentList.Add("--email"); start.ArgumentList.Add(profile.Name);
                        }
                        // "dotnet kameo.dll" has no command of its own to hand over.
                        if (PrivateSignIn && BrowserCommand != null && Path.GetFileNameWithoutExtension(BrowserCommand) != "dotnet")
                        {
                            start.Environment["BROWSER"] = BrowserCommand;
                            start.Environment[PrivateBrowser.HelperVariable] = "1";
                        }
                    }
                    break;
                case HarnessKind.Codex:
                    start.Environment["CODEX_HOME"] = directory;
                    start.ArgumentList.Add("-c"); start.ArgumentList.Add("cli_auth_credentials_store=\"file\"");
                    if (profile.Kind == CredentialKind.ApiKey)
                    {
                        JsonObject auth = new JsonObject { ["OPENAI_API_KEY"] = profile.ApiKey };
                        PrivateFiles.Write(Path.Combine(directory, "auth.json"), auth.ToJsonString());
                        start.Environment["OPENAI_API_KEY"] = profile.ApiKey;
                    }
                    if (login) start.ArgumentList.Add("login");
                    break;
                case HarnessKind.Antigravity:
                    AntigravityAuthentication.Configure(start, profile, directory);
                    break;
                case HarnessKind.Mux:
                    start.Environment["MUX_CONFIG_DIR"] = directory;
                    if (profile.MuxEndpointsFile.Length > 0) MuxEndpointLink.Refresh(_Store, profile);
                    if (profile.Kind == CredentialKind.ApiKey)
                    {
                        if (!File.Exists(Path.Combine(directory, "endpoints.json"))) throw new InvalidOperationException("Configure a model and endpoint for this Mux profile first.");
                        start.Environment["KAMEO_MUX_API_KEY"] = profile.ApiKey;
                    }
                    // Mux starts its first-run wizard in the interactive TUI. "setup" would be a prompt.
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(profile));
            }
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            return new LaunchPlan(profile.Id, start);
        }

        /// <summary>Runs a selected profile, preserves arguments and exit codes, and kills the child tree on cancellation.</summary>
        public async Task<int> RunAsync(string id, IReadOnlyList<string> arguments, bool login, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream preparation = await _Store.AcquirePreparationLeaseAsync(id, cancellationToken).ConfigureAwait(false);
            Profile profile = _Store.Get(id);
            bool claudeNative = profile.Harness == HarnessKind.Claude && profile.Kind == CredentialKind.Native;
            // A Claude Code sign-in only replaces the profile's saved login, which running sessions read again when theirs
            // stops working, so it joins open sessions. Kameo's own renewal and edits still need every session to exit.
            using FileStream lease = login && !claudeNative ? _Store.AcquireLease(id) : _Store.AcquireSessionLease(id);
            using FileStream? signIn = login && claudeNative ? _Store.AcquireSignInLease(id) : null;
            if (!login && claudeNative && _Store.SignInRunning(id))
                throw new InvalidOperationException("A sign-in is running for this profile. Finish it in its terminal, then launch again.");
            LaunchPlan plan = Prepare(profile, arguments, login);
            ProcessStartInfo resolved = await ExecutableResolver.ResolveAsync(plan.StartInfo, cancellationToken).ConfigureAwait(false);
            if (profile.Harness == HarnessKind.Antigravity && profile.Kind == CredentialKind.Native)
                await AntigravityCompatibility.VerifyAsync(resolved, _Store.ProfileDirectory(id), cancellationToken).ConfigureAwait(false);
            IClaudeKeychain? bridge = claudeNative ? _Keychain : null;
            // The preparation lease serializes this with other sessions. The Keychain login wins unless it is missing,
            // cleared or older, so a refreshed login survives a session that ended without saving it. A sign-in never
            // restores the saved login: it is about to be replaced, and a failed restore must not block signing in.
            if (bridge != null) await MacCredentialBridge.SynchronizeAsync(_Store.ProfileDirectory(id), !login, bridge, cancellationToken).ConfigureAwait(false);
            if (login && PrivateSignIn && profile.Harness == HarnessKind.Codex && arguments.Count == 0)
            {
                // Run from the profile directory so a project's local Codex configuration is not loaded.
                LaunchPlan server = Prepare(profile, new[] { "app-server" }, false, _Store.ProfileDirectory(id));
                ProcessStartInfo serverStart = await ExecutableResolver.ResolveAsync(server.StartInfo, cancellationToken).ConfigureAwait(false);
                preparation.Dispose();
                int? signedIn = await CodexSignIn.RunAsync(serverStart, OpenSignInPage, Console.Out, cancellationToken).ConfigureAwait(false);
                if (signedIn != null) return signedIn.Value;
            }
            using Process process = new Process { StartInfo = resolved };
            cancellationToken.ThrowIfCancellationRequested();
            process.Start();
            preparation.Dispose();
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return process.ExitCode;
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                if (bridge != null)
                {
                    using FileStream snapshot = await _Store.AcquirePreparationLeaseAsync(id, CancellationToken.None).ConfigureAwait(false);
                    // Best effort: the next launch saves the Keychain login if this cannot.
                    try { await MacCredentialBridge.SynchronizeAsync(_Store.ProfileDirectory(id), false, bridge, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
                }
                if (profile.Harness == HarnessKind.Antigravity && profile.Kind == CredentialKind.Native)
                    AntigravityAuthentication.ProtectCredentialFile(_Store.ProfileDirectory(id));
            }
        }

        private static void ValidateArguments(HarnessKind harness, IReadOnlyList<string> arguments)
        {
            foreach (string argument in arguments)
            {
                ArgumentNullException.ThrowIfNull(argument);
                bool blocked = harness switch
                {
                    HarnessKind.Mux => argument == "--config-dir" || argument.StartsWith("--config-dir=", StringComparison.Ordinal),
                    HarnessKind.Claude => argument == "--settings" || argument.StartsWith("--settings=", StringComparison.Ordinal),
                    HarnessKind.Codex => argument.Contains("cli_auth_credentials_store", StringComparison.Ordinal) || argument.Contains("forced_login_method", StringComparison.Ordinal),
                    HarnessKind.Antigravity => AntigravityAuthentication.OverridesIsolation(argument),
                    _ => false
                };
                if (blocked) throw new ArgumentException("That argument overrides Kameo's profile authentication or directory. Configure the profile in Kameo instead.", nameof(arguments));
            }
        }
    }
}
