namespace Kameo.Core
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Signs a profile in to ChatGPT through its own <c>codex app-server</c>. <c>codex login</c> always opens the default
    /// browser; the app-server returns the address instead, so Kameo chooses the window. Codex still receives and saves the login.
    /// </summary>
    internal static class CodexSignIn
    {
        private static readonly TimeSpan _StartTimeout = TimeSpan.FromSeconds(20);

        /// <summary>Runs a sign-in and returns its exit code, or null when this Codex cannot start one this way.</summary>
        internal static async Task<int?> RunAsync(ProcessStartInfo start, Func<string, CancellationToken, Task> open, TextWriter output, CancellationToken cancellationToken)
        {
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.StandardInputEncoding = new UTF8Encoding(false);
            start.StandardOutputEncoding = Encoding.UTF8;
            using Process process = new Process { StartInfo = start };
            process.Start();
            Task errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
            try
            {
                string login;
                string address;
                using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(_StartTimeout);
                    try
                    {
                        await SendAsync(process, new JsonObject
                        {
                            ["id"] = 1, ["method"] = "initialize",
                            ["params"] = new JsonObject { ["clientInfo"] = new JsonObject { ["name"] = "kameo", ["title"] = "Kameo", ["version"] = ProductInfo.Version } }
                        }, timeout.Token).ConfigureAwait(false);
                        if (await ReadAsync(process, message => IsResponse(message, 1), timeout.Token).ConfigureAwait(false) == null) return null;
                        await SendAsync(process, new JsonObject { ["method"] = "initialized" }, timeout.Token).ConfigureAwait(false);
                        await SendAsync(process, new JsonObject { ["id"] = 2, ["method"] = "account/login/start", ["params"] = new JsonObject { ["type"] = "chatgpt" } }, timeout.Token).ConfigureAwait(false);
                        JsonObject? started = await ReadAsync(process, message => IsResponse(message, 2), timeout.Token).ConfigureAwait(false);
                        login = Text(started?["result"], "loginId");
                        address = Text(started?["result"], "authUrl");
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
                    catch (IOException) { return null; }
                }
                if (login.Length == 0 || address.Length == 0) return null;
                await output.WriteLineAsync("Opening a private browser window to sign in. If it does not open, copy this address into one:\n\n" + address + "\n").ConfigureAwait(false);
                try { await open(address, cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { await output.WriteLineAsync("The browser could not be opened.").ConfigureAwait(false); }
                JsonObject? completed = await ReadAsync(process, message => Text(message, "method") == "account/login/completed" && Text(message["params"], "loginId") == login, cancellationToken).ConfigureAwait(false);
                bool success = completed?["params"] is JsonObject result && result["success"] is JsonValue value && value.TryGetValue(out bool succeeded) && succeeded;
                // Codex's error text may quote the provider's response, so it is not shown.
                await output.WriteLineAsync(success ? "Signed in." : "Codex did not complete the sign-in. Try again.").ConfigureAwait(false);
                return success ? 0 : 1;
            }
            finally
            {
                try { process.StandardInput.Close(); } catch (IOException) { }
                if (!process.HasExited)
                {
                    try { process.Kill(true); } catch (InvalidOperationException) { }
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
            }
        }

        private static async Task SendAsync(Process process, JsonObject message, CancellationToken cancellationToken)
        {
            await process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        // Returns the first matching message, or null when Codex exits first.
        private static async Task<JsonObject?> ReadAsync(Process process, Func<JsonObject, bool> matches, CancellationToken cancellationToken)
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is string line)
            {
                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException) { continue; }
                if (node is JsonObject message && matches(message)) return message;
            }
            return null;
        }

        private static bool IsResponse(JsonObject message, int id) =>
            !message.ContainsKey("method") && message["id"] is JsonValue value && value.TryGetValue(out int number) && number == id;

        private static string Text(JsonNode? parent, string name) =>
            parent is JsonObject container && container[name] is JsonValue value && value.TryGetValue(out string? text) ? text : "";
    }
}
