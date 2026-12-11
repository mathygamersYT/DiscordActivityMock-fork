using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordActivityMockV2
{
    /// <summary>Runtime error raised by the quest client (dq_main.py: QuestError).</summary>
    public sealed class QuestException : Exception
    {
        public QuestException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Minimal Discord REST + Gateway client used to farm quests without launching a game.
    /// Ported 1:1 from dq_main.py (SUDIN010/discord-auto-quest): same endpoints, retry policy
    /// and presence worker. All JSON is built and parsed through System.Text.Json.Nodes so the
    /// code keeps working when the app is published with trimming enabled.
    /// </summary>
    public sealed class QuestClient : IDisposable
    {
        public const string Api = "https://discord.com/api/v10";
        public const string GatewayUrl = "wss://gateway.discord.gg/?v=10&encoding=json";

        // Mirrors the dq_main.py constants.
        public const int HeartbeatSeconds = 20;
        public const int VideoTickSeconds = 1;
        public const int VideoSpeed = 7;
        public const int VideoMaxFuture = 10;
        public const int MaxRetries = 5;

        private const int RequestTimeoutSeconds = 30;
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) discord/1.0.9215 Chrome/138.0.7204.251 " +
            "Electron/37.6.0 Safari/537.36";

        /// <summary>Raised for human-readable progress lines (dq logs these to the console).</summary>
        public event Action<string>? Log;

        private readonly string _token;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds) };
        private readonly Dictionary<string, string> _headers;

        public QuestClient(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                throw new ArgumentException("A Discord account token is required.", nameof(token));

            _token = token.Trim();
            _headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // Raw user token without a Bearer prefix, like dq's build_headers().
                ["Authorization"] = _token,
                ["User-Agent"] = UserAgent,
                ["X-Super-Properties"] = BuildSuperProperties(),
                ["X-Discord-Locale"] = "en-US",
                ["Origin"] = "https://discord.com",
                ["Referer"] = "https://discord.com/channels/@me",
            };
        }

        /// <summary>Python: build_super_properties() — base64 of a fixed JSON blob.</summary>
        private static string BuildSuperProperties()
        {
            var properties = new JsonObject
            {
                ["os"] = "Windows",
                ["browser"] = "Discord Client",
                ["release_channel"] = "stable",
                ["client_version"] = "1.0.9215",
                ["os_version"] = "10.0.19045",
                ["os_arch"] = "x64",
                ["app_arch"] = "x64",
                ["system_locale"] = "en-US",
                ["has_client_mods"] = false,
                ["client_launch_id"] = Guid.NewGuid().ToString(),
                ["browser_user_agent"] = UserAgent,
                ["browser_version"] = "37.6.0",
                ["os_sdk_version"] = "19045",
                ["client_build_number"] = 471091,
                ["native_build_number"] = 72186,
                ["client_event_source"] = null, // must serialize as JSON null, like Python's None.
            };
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(properties.ToJsonString()));
        }

        /// <summary>Python: request() — retry loop for network errors, rate limits and 5xx.</summary>
        private async Task<JsonNode> RequestAsync(string method, string path, JsonNode? body = null, CancellationToken cancellationToken = default)
        {
            Exception? lastError = null;
            for (int attempt = 0; attempt < MaxRetries; attempt++)
            {
                HttpResponseMessage response;
                string text;
                try
                {
                    using var request = new HttpRequestMessage(new HttpMethod(method), Api + path);
                    foreach ((string name, string value) in _headers)
                        request.Headers.TryAddWithoutValidation(name, value);
                    if (body != null)
                        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

                    response = await _http.SendAsync(request).ConfigureAwait(false);
                    text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                catch (Exception exc) when (exc is HttpRequestException or TaskCanceledException)
                {
                    // Network failure: dq sleeps 2**attempt seconds and retries.
                    lastError = exc;
                    await Task.Delay((int)(Math.Pow(2, attempt) * 1000), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                using (response)
                {
                    int status = (int)response.StatusCode;
                    if (status == 429)
                    {
                        double retryAfter = 5.0; // dq default when the body has no usable value.
                        string? raw = TryParseObject(text)?["retry_after"]?.ToString();
                        if (raw != null && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                            retryAfter = parsed;

                        int delayMs = (int)Math.Min((retryAfter + 1) * 1000, 120_000); // dq sleeps retry_after + 1.
                        AppLog.Warning("Quest API", $"Rate limited on {method} {path}, retrying in {delayMs / 1000}s");
                        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (status >= 500)
                    {
                        lastError = new QuestException($"{method} {path} -> HTTP {status}");
                        await Task.Delay((int)(Math.Pow(2, attempt) * 1000), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                        throw new QuestException($"{method} {path} -> HTTP {status}: {(text.Length > 300 ? text[..300] : text)}");

                    if (string.IsNullOrEmpty(text))
                        return new JsonObject(); // dq returns {} for empty bodies.

                    try
                    {
                        return JsonNode.Parse(text) ?? new JsonObject();
                    }
                    catch (JsonException)
                    {
                        return new JsonObject(); // dq returns {} when the body is not valid JSON.
                    }
                }
            }

            throw new QuestException($"{method} {path} failed after {MaxRetries} attempts: {lastError?.Message ?? "unknown error"}");
        }

        private static JsonObject? TryParseObject(string text)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            try
            {
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // ---------- REST endpoints (dq_main.py lines 118-142) ----------

        public Task<JsonNode> MeAsync(CancellationToken cancellationToken = default) =>
            RequestAsync("GET", "/users/@me", null, cancellationToken);

        /// <summary>Python: quests() — unwraps the "quests" array.</summary>
        public async Task<List<JsonNode>> QuestsAsync(CancellationToken cancellationToken = default)
        {
            JsonNode root = await RequestAsync("GET", "/quests/@me", null, cancellationToken).ConfigureAwait(false);
            var quests = new List<JsonNode>();
            if (root is JsonObject obj && obj["quests"] is JsonArray array)
                foreach (JsonNode? quest in array)
                    if (quest != null)
                        quests.Add(quest);
            return quests;
        }

        /// <summary>Python: enroll() — location 11, targeted false, traffic metadata copied when present.</summary>
        public async Task<JsonNode> EnrollAsync(string questId, JsonObject quest, CancellationToken cancellationToken = default)
        {
            var body = new JsonObject
            {
                ["location"] = 11,
                ["is_targeted"] = false,
                ["metadata_raw"] = null, // must serialize as JSON null.
            };
            foreach (string key in new[] { "traffic_metadata_raw", "traffic_metadata_sealed" })
            {
                JsonNode? value = quest[key];
                if (value != null)
                    body[key] = JsonNode.Parse(value.ToJsonString())!; // Deep copy: a JsonNode can only have one parent.
            }

            JsonNode status = await RequestAsync("POST", $"/quests/{questId}/enroll", body, cancellationToken).ConfigureAwait(false);
            return UnwrapUserStatus(status);
        }

        /// <summary>Python: game_heartbeat().</summary>
        public async Task<JsonNode> GameHeartbeatAsync(string questId, string applicationId, bool terminal, CancellationToken cancellationToken = default)
        {
            var body = new JsonObject
            {
                ["application_id"] = applicationId,
                ["terminal"] = terminal,
            };
            JsonNode status = await RequestAsync("POST", $"/quests/{questId}/heartbeat", body, cancellationToken).ConfigureAwait(false);
            return UnwrapUserStatus(status);
        }

        /// <summary>Python: video_progress() — body {"timestamp": timestamp}.</summary>
        public async Task<JsonNode> VideoProgressAsync(string questId, double timestamp, CancellationToken cancellationToken = default)
        {
            var body = new JsonObject { ["timestamp"] = timestamp };
            JsonNode status = await RequestAsync("POST", $"/quests/{questId}/video-progress", body, cancellationToken).ConfigureAwait(false);
            return UnwrapUserStatus(status);
        }

        /// <summary>Python: status.get("user_status", status).</summary>
        private static JsonNode UnwrapUserStatus(JsonNode status)
        {
            if (status is JsonObject obj && obj["user_status"] is JsonNode userStatus)
                return userStatus;
            return status;
        }

        // ---------- Gateway presence worker (dq_main.py lines 250-314) ----------

        /// <summary>Python presence_payload(): op 3; an empty activity list clears the status.</summary>
        private static string PresencePayload(string status) => new JsonObject
        {
            ["op"] = 3,
            ["d"] = new JsonObject
            {
                ["since"] = 0,
                ["activities"] = new JsonArray(),
                ["status"] = status,
                ["afk"] = false,
            },
        }.ToJsonString();

        /// <summary>
        /// dq_main.py presence_worker: keeps a gateway connection alive so Discord sees the
        /// "Playing X" activity, reconnects after drops and clears the status when stopping.
        /// </summary>
        public async Task RunPresenceWorkerAsync(JsonObject activity, string status, CancellationToken stopToken)
        {
            while (!stopToken.IsCancellationRequested)
            {
                ClientWebSocket? socket = null;
                CancellationTokenSource? heartbeatCts = null;
                try
                {
                    socket = new ClientWebSocket();
                    await socket.ConnectAsync(new Uri(GatewayUrl), CancellationToken.None).ConfigureAwait(false);

                    string? helloRaw = await ReceiveTextAsync(socket).ConfigureAwait(false);
                    if (helloRaw == null)
                        throw new IOException("Gateway closed the connection before HELLO.");

                    // dq divides heartbeat_interval by 1000; fall back to Discord's standard value.
                    double intervalMs = JsonNode.Parse(helloRaw)?["d"]?["heartbeat_interval"]?.GetValue<double>() ?? 41_250;
                    var heartbeatInterval = TimeSpan.FromMilliseconds(intervalMs);

                    heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                    _ = HeartbeatLoopAsync(socket, heartbeatInterval, heartbeatCts.Token); // fire-and-forget like dq's task.

                    var identify = new JsonObject
                    {
                        ["op"] = 2,
                        ["d"] = new JsonObject
                        {
                            ["token"] = _token,
                            ["properties"] = new JsonObject
                            {
                                ["$os"] = "Windows",
                                ["$browser"] = "Discord Client",
                                ["$device"] = "Discord Client",
                            },
                            ["presence"] = new JsonObject
                            {
                                ["status"] = status,
                                ["afk"] = false,
                                // Deep copy: the worker may reconnect and re-attach the activity node.
                                ["activities"] = new JsonArray(JsonNode.Parse(activity.ToJsonString())!),
                            },
                        },
                    };
                    await SendTextAsync(socket, identify.ToJsonString()).ConfigureAwait(false);
                    Log?.Invoke($"Playing status set to '{activity["name"]?.ToString() ?? string.Empty}'");

                    Task<string?> receiveTask = ReceiveTextAsync(socket);
                    while (!stopToken.IsCancellationRequested)
                    {
                        // dq waits for a message with a 1s timeout so it can notice the stop event quickly.
                        Task completed = await Task.WhenAny(receiveTask, Task.Delay(1000, stopToken)).ConfigureAwait(false);
                        if (completed != receiveTask)
                            continue;

                        string? raw = await receiveTask.ConfigureAwait(false); // rethrows socket errors like dq's reader_task.result().
                        if (raw == null)
                            throw new IOException("Gateway closed the connection.");

                        int op = JsonNode.Parse(raw)?["op"]?.GetValue<int>() ?? 0;
                        if (op == 7)
                            break; // Discord asked us to reconnect.
                    }

                    if (stopToken.IsCancellationRequested)
                    {
                        await SendTextAsync(socket, PresencePayload(status)).ConfigureAwait(false);
                        Log?.Invoke("Playing status cleared.");
                    }
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    // Worker stopped mid-connection: normal shutdown.
                }
                catch (Exception exc)
                {
                    Log?.Invoke($"Gateway disconnected: {exc.Message}");
                }
                finally
                {
                    heartbeatCts?.Cancel();
                    try { socket?.Dispose(); } catch (Exception) { /* already disposed */ } // also unblocks the pending receive.
                }

                if (stopToken.IsCancellationRequested)
                    return;

                try
                {
                    await Task.Delay(5000, stopToken).ConfigureAwait(false); // dq sleeps 5s before reconnecting.
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static async Task HeartbeatLoopAsync(ClientWebSocket socket, TimeSpan interval, CancellationToken token)
        {
            while (true)
            {
                try
                {
                    await Task.Delay(interval, token).ConfigureAwait(false);
                    // dq sends {"op": 1, "d": None} on every heartbeat tick.
                    await SendTextAsync(socket, "{\"op\":1,\"d\":null}").ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return; // cancelled or the socket failed — the receive loop notices and reconnects.
                }
            }
        }

        private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket)
        {
            byte[] buffer = new byte[16 * 1024];
            using var payload = new MemoryStream();
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null; // dq surfaces this as ConnectionClosed on the next operation.
                payload.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                    return Encoding.UTF8.GetString(payload.ToArray());
            }
        }

        private static async Task SendTextAsync(ClientWebSocket socket, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
        }

        public void Dispose() => _http.Dispose();
    }
}