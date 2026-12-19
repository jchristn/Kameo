namespace Kameo.Core
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Reads Antigravity plan limits by running the profile's own <c>agy usage --json</c>, which owns sign-in and token
    /// refresh. Kameo never reads the token or contacts Google itself.
    /// </summary>
    internal static class AntigravityUsage
    {
        /// <summary>The first CLI release with the <c>usage</c> subcommand. Earlier releases could treat it as a prompt.</summary>
        internal static readonly Version MinimumVersion = new Version(1, 5, 22);
        private const int _MaximumOutput = 1024 * 1024;

        internal static async Task<UsageReport> ReadAsync(ProfileStore store, Profile profile, TimeProvider clock, bool offline, TimeSpan limit, CancellationToken cancellationToken)
        {
            string directory = store.ProfileDirectory(profile.Id);
            if (!File.Exists(Path.Combine(directory, HarnessCatalog.CredentialFile(HarnessKind.Antigravity))))
                return UsageReport.For(profile, UsageStatus.SignedOut, "Sign in to see plan usage.");
            if (offline) return UsageReport.For(profile, UsageStatus.NotChecked, "Antigravity keeps no local usage record. Run a live check.");
            // Same order as a launch: preparation first, then a shared lease that runs alongside open sessions.
            using FileStream preparation = await store.AcquirePreparationLeaseAsync(profile.Id, cancellationToken).ConfigureAwait(false);
            FileStream lease;
            try { lease = store.AcquireSessionLease(profile.Id); }
            catch (InvalidOperationException) { return UsageReport.For(profile, UsageStatus.InUse, CodexUsage.ProfileInUse); }
            using (lease)
            {
                // Run from the profile directory so a project's local configuration is not loaded.
                LaunchPlan plan = new LaunchService(store).Prepare(profile, new[] { "usage", "--json" }, false, directory);
                ProcessStartInfo start;
                try { start = await ExecutableResolver.ResolveAsync(plan.StartInfo, cancellationToken).ConfigureAwait(false); }
                catch (FileNotFoundException)
                {
                    return UsageReport.For(profile, UsageStatus.Unavailable, "The Antigravity executable (agy) was not found on PATH, in your login shell's PATH, or in the usual install folders. Install it, or set the profile's executable.");
                }
                if (!await AntigravityCompatibility.ReportsAtLeastAsync(start, directory, MinimumVersion, cancellationToken).ConfigureAwait(false))
                    return UsageReport.For(profile, UsageStatus.Unavailable, "Plan usage requires Antigravity CLI " + MinimumVersion.ToString(3) + " or later. Update agy, then refresh usage.");
                start.RedirectStandardInput = true;
                start.RedirectStandardOutput = true;
                start.RedirectStandardError = true;
                start.StandardOutputEncoding = Encoding.UTF8;
                start.StandardErrorEncoding = Encoding.UTF8;
                start.CreateNoWindow = true;
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(limit);
                using Process process = new Process { StartInfo = start };
                process.Start();
                preparation.Dispose();
                try
                {
                    process.StandardInput.Close();
                    Task<string> output = ReadBoundedAsync(process.StandardOutput, timeout.Token);
                    Task<string> error = ReadBoundedAsync(process.StandardError, timeout.Token);
                    await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
                    if (process.ExitCode == 0) return Report(profile, await output.ConfigureAwait(false), clock.GetUtcNow());
                    // Error text can name accounts or tokens, so only its meaning is reported.
                    return (await error.ConfigureAwait(false)).Contains("sign in", StringComparison.OrdinalIgnoreCase)
                        ? UsageReport.For(profile, UsageStatus.Expired, "Antigravity no longer accepts this saved sign-in. Sign in again.")
                        : UsageReport.For(profile, UsageStatus.Unavailable, "Antigravity could not report usage.");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                { return UsageReport.For(profile, UsageStatus.Unavailable, "Antigravity did not respond in time."); }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(true); } catch (InvalidOperationException) { }
                        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    AntigravityAuthentication.ProtectCredentialFile(directory);
                }
            }
        }

        /// <summary>Builds a report from <c>agy usage --json</c> output. Unknown fields and incomplete limits are ignored.</summary>
        internal static UsageReport Report(Profile profile, string output, DateTimeOffset observed)
        {
            const string unexpected = "Antigravity returned usage in an unexpected format.";
            List<UsageWindow> windows = new List<UsageWindow>();
            List<string> details = new List<string>();
            try
            {
                using JsonDocument document = JsonDocument.Parse(output);
                JsonElement groups = Property(Property(Property(document.RootElement, "command"), "data"), "groups");
                if (groups.ValueKind != JsonValueKind.Array) return UsageReport.For(profile, UsageStatus.Unavailable, unexpected);
                foreach (JsonElement group in groups.EnumerateArray())
                {
                    JsonElement buckets = Property(group, "buckets");
                    if (buckets.ValueKind != JsonValueKind.Array) continue;
                    string name = GroupName(Text(group, "name"));
                    List<UsageWindow> limits = new List<UsageWindow>();
                    foreach (JsonElement bucket in buckets.EnumerateArray())
                    {
                        if (Property(bucket, "disabled").ValueKind == JsonValueKind.True) continue;
                        int? minutes = Minutes(Text(bucket, "window"));
                        string label = (name + " " + (minutes == null ? LimitName(Text(bucket, "name")) : UsageFormat.WindowLabel(minutes))).Trim();
                        JsonElement fraction = Property(bucket, "remaining_fraction");
                        if (fraction.ValueKind == JsonValueKind.Number)
                            limits.Add(new UsageWindow(label, (1 - Math.Clamp(fraction.GetDouble(), 0, 1)) * 100, Time(Text(bucket, "reset_time")), minutes));
                        else
                        {
                            // Counted limits have no total, so they cannot be shown as a percentage.
                            JsonElement amount = Property(bucket, "remaining_amount");
                            string? count = amount.ValueKind == JsonValueKind.Number ? amount.GetRawText() : Text(bucket, "remaining_amount");
                            if (decimal.TryParse(count, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal remaining))
                                details.Add(label + ": " + remaining.ToString("#,0.##", CultureInfo.InvariantCulture) + " remaining");
                        }
                    }
                    // Shortest window first, as for the other harnesses.
                    windows.AddRange(limits.OrderBy(window => window.WindowMinutes ?? int.MaxValue));
                }
            }
            catch (JsonException) { return UsageReport.For(profile, UsageStatus.Unavailable, unexpected); }
            return new UsageReport
            {
                ProfileId = profile.Id, ProfileName = profile.Name, Harness = profile.Harness, Status = UsageStatus.Available, Source = UsageSource.Live,
                Detail = string.Join(" · ", details), ObservedUtc = observed, Windows = windows,
                Message = windows.Count == 0 && details.Count == 0 ? "Antigravity reported no plan limits for this login." : ""
            };
        }

        // "Gemini Models" becomes "Gemini" so the label stays short beside its bar.
        private static string GroupName(string? name)
        {
            string text = Clean(name);
            return text.EndsWith(" models", StringComparison.OrdinalIgnoreCase) ? text[..^7] : text;
        }

        private static string LimitName(string? name)
        {
            string text = Clean(name);
            if (text.EndsWith(" remaining", StringComparison.OrdinalIgnoreCase)) text = text[..^10];
            return text.Length == 0 ? UsageFormat.WindowLabel(null) : text;
        }

        private static int? Minutes(string? window)
        {
            if (window == null) return null;
            switch (window.ToLowerInvariant())
            {
                case "daily": return 1440;
                case "weekly": return 10080;
                case "monthly": return 43200;
            }
            int scale = char.ToLowerInvariant(window[^1]) switch { 'm' => 1, 'h' => 60, 'd' => 1440, _ => 0 };
            return scale > 0 && int.TryParse(window[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value is > 0 and < 10000 ? value * scale : null;
        }

        private static DateTimeOffset? Time(string? value) =>
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset time) ? time : null;

        private static string Clean(string? value)
        {
            StringBuilder builder = new StringBuilder();
            foreach (char character in value ?? "")
            {
                if (builder.Length >= 40) break;
                builder.Append(char.IsControl(character) ? ' ' : character);
            }
            return builder.ToString().Trim();
        }

        private static JsonElement Property(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) ? value : default;

        private static string? Text(JsonElement element, string name)
        {
            JsonElement value = Property(element, name);
            return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;
        }

        private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
        {
            char[] buffer = new char[4096];
            StringBuilder result = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (result.Length + count > _MaximumOutput) throw new InvalidDataException("Antigravity usage output is too large.");
                result.Append(buffer, 0, count);
            }
            return result.ToString();
        }
    }
}
