using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordActivityMockV2
{
    /// <summary>
    /// Orchestrator that farms every active Discord quest in order. Ported 1:1 from dq_main.py's run():
    /// quests are filtered, stable-sorted by task priority, auto-enrolled, then completed one by one
    /// (PLAY_ON_DESKTOP via heartbeats, WATCH_VIDEO via spoofed video progress) while a gateway worker
    /// keeps the "Playing ..." presence alive. All quest JSON is handled through JsonNode so the code
    /// survives trimming; request bodies are built manually instead of via reflection serialization.
    /// </summary>
    public sealed class QuestFarmer
    {
        private static readonly string[] TaskPriority = { "PLAY_ON_DESKTOP", "WATCH_VIDEO", "WATCH_VIDEO_ON_MOBILE" };
        private static readonly Random Rng = new();

        /// <summary>Raised for human-readable progress lines (dq logs these to the console).</summary>
        public event Action<string>? StatusChanged;

        /// <summary>Raised with an overall completion percentage in [0..100].</summary>
        public event Action<int>? ProgressChanged;

        private readonly QuestClient _client;

        /// <summary>Optional hook that starts a hidden, renamed game process so Discord detects real playtime.</summary>
        private readonly Func<string, CancellationToken, Task<Process?>>? _gameLauncher;

        public QuestFarmer(QuestClient client, Func<string, CancellationToken, Task<Process?>>? gameLauncher = null)
        {
            _client = client;
            _gameLauncher = gameLauncher;
            _client.Log += message => Status(message);
        }

        private void Status(string message) => StatusChanged?.Invoke(message);

        private void Report(int percent) => ProgressChanged?.Invoke(percent);

        /// <summary>dq_main.py run(): farms every active quest until completion or cancellation.</summary>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            JsonNode me;
            try
            {
                me = await _client.MeAsync(cancellationToken);
            }
            catch (QuestException exc)
            {
                Status($"Login failed: {exc.Message}");
                return;
            }

            Status($"Logged in as {Text(Prop(me, "username")) ?? "?"} ({Text(Prop(me, "id")) ?? "?"})");

            var quests = new List<JsonNode>();
            try
            {
                quests = await _client.QuestsAsync(cancellationToken);
            }
            catch (QuestException exc)
            {
                Status($"Could not fetch quests: {exc.Message}");
            }

            int hidden = 0;
            var active = new List<JsonNode>();
            foreach (JsonNode quest in quests)
            {
                if (!IsExpired(quest) && !NotStarted(quest))
                    active.Add(quest);
                else
                    hidden++;
            }

            if (hidden > 0)
                Status($"Ignoring {hidden} expired or not-yet-started quest(s).");

            if (active.Count == 0)
            {
                Status("No active quests available for this account.");
                return;
            }

            // Stable sort by task priority, exactly like dq's sorted(selected, key=task_priority).
            List<JsonNode> matches = active.OrderBy(TaskPriorityIndex).ToList();

            var activity = new JsonObject
            {
                ["name"] = QuestAppName(matches[0]),
                ["type"] = 0,
            };
            string? appId = QuestAppId(matches[0]);
            if (!string.IsNullOrEmpty(appId))
                activity["application_id"] = appId;

            // dq starts the presence worker BEFORE enrolling and stops it after the last quest.
            using var presenceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task workerTask = _client.RunPresenceWorkerAsync(activity, "online", presenceCts.Token);

            try
            {
                List<JsonNode> pending = matches.Where(quest => !IsCompleted(quest)).ToList();

                // Auto-enroll pass: dq replaces user_status with the fresh enroll response.
                foreach (JsonNode quest in pending)
                {
                    if (IsEnrolled(quest))
                        continue;

                    string questId = QuestId(quest);
                    if (questId.Length == 0 || quest is not JsonObject questObject)
                        continue;

                    try
                    {
                        questObject["user_status"] = await _client.EnrollAsync(questId, questObject, cancellationToken);
                        Status($"Accepted quest: {QuestName(quest)}");
                    }
                    catch (QuestException exc)
                    {
                        Status($"Could not auto-accept '{QuestName(quest)}': {exc.Message}");
                    }
                }

                // Enrolled quests go first; the stable sort keeps priority order inside each group.
                int total = pending.Count;
                List<JsonNode> ordered = pending.OrderBy(quest => !IsEnrolled(quest)).ToList();
                for (int index = 0; index < ordered.Count; index++)
                {
                    JsonNode quest = ordered[index];
                    int processedIndex = index;
                    Action<double> reportFraction = value => Report(total > 0
                        ? Math.Min(99, (int)((processedIndex + Math.Clamp(value, 0, 1)) / total * 100))
                        : 0);

                    try
                    {
                        if (!IsEnrolled(quest))
                            quest = await WaitForEnrollmentAsync(QuestId(quest), cancellationToken); // dq swaps in the freshly fetched quest.

                        await CompleteQuestAsync(quest, cancellationToken, reportFraction);
                    }
                    catch (QuestException exc)
                    {
                        Status($"Quest completion error: {exc.Message}");
                    }
                }
            }
            finally
            {
                presenceCts.Cancel(); // dq sets stop_presence, then awaits the worker task.
                try
                {
                    await workerTask;
                }
                catch (Exception)
                {
                    // The worker reports its own errors through Log already.
                }
            }

            Report(100);
            Status("All selected quests processed.");
        }

        /// <summary>dq wait_for_enrollment(): polls until the quest shows up as enrolled in a fresh fetch.</summary>
        private async Task<JsonNode> WaitForEnrollmentAsync(string questId, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (JsonNode quest in await _client.QuestsAsync(cancellationToken))
                    {
                        if (QuestId(quest) == questId && IsEnrolled(quest))
                            return quest; // dq replaces the local quest object with this fresh copy.
                    }
                }
                catch (QuestException)
                {
                    // Transient fetch error: try again on the next poll, like the surrounding loop does.
                }

                Status("Waiting for you to accept the quest in Discord...");
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            }
        }

        // ---------- quest completion (dq_main.py lines 326-408) ----------

        private async Task CompleteQuestAsync(JsonNode quest, CancellationToken cancellationToken, Action<double> reportFraction)
        {
            JsonObject tasks = QuestTasks(quest);
            if (tasks.ContainsKey("PLAY_ON_DESKTOP"))
                await CompletePlayOnDesktopAsync(quest, cancellationToken, reportFraction);
            else if (tasks.ContainsKey("WATCH_VIDEO") || tasks.ContainsKey("WATCH_VIDEO_ON_MOBILE"))
                await CompleteWatchVideoAsync(quest, cancellationToken, reportFraction);
            else
                Status($"Unsupported quest type ({(tasks.Count > 0 ? string.Join(", ", tasks.Select(pair => pair.Key)) : "unknown")}): {QuestName(quest)}");
        }

        private async Task CompletePlayOnDesktopAsync(JsonNode quest, CancellationToken cancellationToken, Action<double> reportFraction)
        {
            JsonObject tasks = QuestTasks(quest);
            JsonNode? task = tasks["PLAY_ON_DESKTOP"];
            if (!IsTruthy(task)) // Python: `if not task: return` — null or empty object.
                return;

            int target = ReadTarget(task, 900);
            string? appId = QuestAppId(quest);
            if (string.IsNullOrEmpty(appId))
            {
                Status($"No application id found for '{QuestName(quest)}'");
                return;
            }

            Status($"Simulating {QuestName(quest)} for quest progress ({target / 60.0:F0} min needed). Keep this running.");

            // PLAY_ON_DESKTOP quests only count playtime the Discord client actually detects, so start a hidden
            // renamed process like manual mode does; when that is not possible, fall back to presence-only.
            Process? gameProcess = null;
            if (_gameLauncher != null)
            {
                try
                {
                    gameProcess = await _gameLauncher(QuestName(quest), cancellationToken);
                    if (gameProcess != null)
                        Status($"Started hidden '{gameProcess.ProcessName}' process so Discord detects real playtime.");
                    else
                        Status($"'{QuestName(quest)}' has no catalog match or usable WordPad source - farming with presence only (progress may not count).");
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    AppLog.Error("Launch quest game process", ex);
                    Status($"Could not start a game process for '{QuestName(quest)}' ({ex.Message}) - farming with presence only.");
                }
            }

            try
            {
                bool finished = false;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    JsonNode status = await _client.GameHeartbeatAsync(QuestId(quest), appId, false, cancellationToken);
                    int progress = TaskProgress(status, "PLAY_ON_DESKTOP");
                    if (HasField(status, "completed_at") || progress >= target)
                    {
                        finished = true;
                        break;
                    }

                    if (!IsTruthy(Prop(status, "progress"))) // Python: `if not status.get("progress")`.
                    {
                        Status($"Unexpected heartbeat response: {Summarize(status)}");
                        break;
                    }

                    Status($"Quest progress: {progress}s/{target}s ({Math.Max(0, target - progress) / 60.0:F0} min left)");
                    reportFraction(target > 0 ? progress / (double)target : 1.0);
                    await Task.Delay(TimeSpan.FromSeconds(QuestClient.HeartbeatSeconds), cancellationToken);
                }

                JsonNode final = await _client.GameHeartbeatAsync(QuestId(quest), appId, true, cancellationToken);
                if (finished || HasField(final, "completed_at"))
                {
                    Status($"Quest completed: {QuestName(quest)}");
                    Status("Claim the reward in Discord: Settings > Gift Inventory");
                }
                else
                {
                    Status($"Stopped before completion: {QuestName(quest)}");
                }
            }
            finally
            {
                if (gameProcess != null)
                    KillQuietly(gameProcess); // Completion, stop, or error: never leave the game process behind.
            }
        }

        private static void KillQuietly(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already exited or not killable — best effort only.
            }
        }

        private async Task CompleteWatchVideoAsync(JsonNode quest, CancellationToken cancellationToken, Action<double> reportFraction)
        {
            JsonObject tasks = QuestTasks(quest);
            string taskName = "WATCH_VIDEO"; // dq picks the first of these two present in the quest.
            if (!tasks.ContainsKey("WATCH_VIDEO"))
                taskName = "WATCH_VIDEO_ON_MOBILE";

            int target = ReadTarget(tasks[taskName], 60);

            JsonNode status = Prop(quest, "user_status") ?? new JsonObject(); // Python: quest.get("user_status") or {}
            int progress = TaskProgress(status, taskName);
            double enrolledAt = ParseTime(Text(Prop(status, "enrolled_at")));

            if (enrolledAt == 0) // Python: `if not enrolled_at` — 0.0 is falsy.
            {
                Status($"Quest is not accepted: {QuestName(quest)}");
                return;
            }

            Status($"Spoofing video for '{QuestName(quest)}' ({target}s needed).");
            bool finished = progress >= target;

            while (!finished)
            {
                cancellationToken.ThrowIfCancellationRequested();

                double maxAllowed = NowEpoch() - enrolledAt + QuestClient.VideoMaxFuture;
                double timestamp = progress + QuestClient.VideoSpeed;
                if (maxAllowed - progress >= QuestClient.VideoSpeed)
                {
                    // dq adds random jitter ONLY to the posted timestamp; local progress stays exact.
                    double postAt = Math.Min(target, timestamp + Rng.NextDouble());
                    JsonNode result = await _client.VideoProgressAsync(QuestId(quest), postAt, cancellationToken);
                    if (HasField(result, "completed_at"))
                    {
                        finished = true;
                        break;
                    }

                    progress = (int)Math.Min(target, timestamp);
                    Status($"Video progress: {progress}s/{target}s");
                    reportFraction(target > 0 ? progress / (double)target : 1.0);
                }

                if (timestamp >= target)
                    break; // dq checks this AFTER the POST block on every iteration.

                await Task.Delay(TimeSpan.FromSeconds(QuestClient.VideoTickSeconds), cancellationToken);
            }

            if (!finished)
            {
                // dq posts the exact target once, without jitter, to close out the quest.
                JsonNode result = await _client.VideoProgressAsync(QuestId(quest), target, cancellationToken);
                finished = HasField(result, "completed_at");
            }

            if (finished)
            {
                Status($"Quest completed: {QuestName(quest)}");
                Status("Claim the reward in Discord: Settings > Gift Inventory");
            }
            else
            {
                Status($"Video progress sent, but quest is not marked complete yet: {QuestName(quest)}");
            }
        }

        // ---------- quest JSON helpers (dq_main.py lines 145-234) ----------

        private static JsonNode? Prop(JsonNode? node, string name) => (node as JsonObject)?[name];

        /// <summary>Python truthiness: null/None, {} and empty lists are falsy; 0, "" and False are falsy.</summary>
        private static bool IsTruthy(JsonNode? node)
        {
            switch (node)
            {
                case null:
                    return false;
                case JsonObject obj:
                    return obj.Count > 0;
                case JsonArray arr:
                    return arr.Count > 0;
                case JsonValue value:
                    if (value.TryGetValue(out string? text))
                        return text.Length > 0;
                    if (value.TryGetValue(out bool flag))
                        return flag;
                    if (value.TryGetValue(out double number))
                        return number != 0;
                    return true;
                default:
                    return true; // any other JsonNode behaves like a Python object.
            }
        }

        private static string? Text(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue(out string? text) && text.Length > 0 ? text : null;

        private static bool TryReadNumber(JsonNode? node, out double value)
        {
            value = 0;
            if (node is not JsonValue jsonValue)
                return false;

            string text = jsonValue.ToJsonString();
            if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
                text = text[1..^1]; // Discord sometimes sends numeric fields as strings.

            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>Python: int(task.get("target") or fallback) — missing/0 falls back to the default.</summary>
        private static int ReadTarget(JsonNode? task, int fallback) =>
            TryReadNumber(Prop(task, "target"), out double value) && value != 0 ? (int)value : fallback;

        private static JsonObject QuestTasks(JsonNode quest)
        {
            JsonNode? config = Prop(quest, "config");
            JsonNode? taskConfig = IsTruthy(Prop(config, "task_config_v2"))
                ? Prop(config, "task_config_v2")
                : IsTruthy(Prop(config, "task_config")) ? Prop(config, "task_config") : null;
            return Prop(taskConfig, "tasks") as JsonObject ?? new JsonObject(); // Python: ... or {}
        }

        private static string? QuestAppId(JsonNode quest)
        {
            JsonNode? applications = Prop(Prop(QuestTasks(quest), "PLAY_ON_DESKTOP"), "applications");
            if (applications is JsonArray array)
            {
                foreach (JsonNode? application in array)
                {
                    string? id = Text(Prop(application, "id"));
                    if (!string.IsNullOrEmpty(id))
                        return id; // Python: first application with a truthy id.
                }
            }

            return Text(Prop(Prop(quest, "config"), "application") is JsonObject applicationConfig ? Prop(applicationConfig, "id") : null);
        }

        private static string QuestName(JsonNode quest) =>
            Text(Prop(Prop(Prop(quest, "config"), "messages"), "quest_name")) ?? Text(Prop(quest, "id")) ?? "unknown quest";

        private static string QuestAppName(JsonNode quest)
        {
            JsonNode? application = Prop(Prop(quest, "config"), "application");
            JsonNode? messages = Prop(Prop(quest, "config"), "messages");
            return Text(Prop(application, "name"))
                   ?? Text(Prop(messages, "game_title"))
                   ?? Text(Prop(messages, "quest_name"))
                   ?? QuestName(quest);
        }

        private static bool IsEnrolled(JsonNode quest) => HasField(Prop(quest, "user_status"), "enrolled_at");

        private static bool IsCompleted(JsonNode quest) => HasField(Prop(quest, "user_status"), "completed_at");

        private static bool HasField(JsonNode? status, string name) => Text(Prop(status, name)) != null;

        /// <summary>Python: int(((status.get("progress") or {}).get(name) or {}).get("value") or 0).</summary>
        private static int TaskProgress(JsonNode status, string taskName)
        {
            JsonNode? progress = Prop(status, "progress");
            JsonNode? entry = IsTruthy(progress) ? Prop(progress, taskName) : null;
            return TryReadNumber(Prop(entry, "value"), out double value) ? (int)value : 0;
        }

        private static double ParseTime(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return 0.0;

            string iso = value.Replace("Z", "+00:00"); // dq normalizes the trailing Z before parsing.
            return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
                ? parsed.ToUnixTimeMilliseconds() / 1000.0
                : 0.0; // Python: ValueError -> 0.0
        }

        private static double NowEpoch() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        private static bool IsExpired(JsonNode quest)
        {
            double expiresAt = ParseTime(Text(Prop(Prop(quest, "config"), "expires_at")));
            return expiresAt != 0 && expiresAt < NowEpoch(); // Python: bool(x) and x < now.
        }

        private static bool NotStarted(JsonNode quest)
        {
            double startsAt = ParseTime(Text(Prop(Prop(quest, "config"), "starts_at")));
            return startsAt != 0 && startsAt > NowEpoch(); // Python: bool(x) and x > now.
        }

        private static int TaskPriorityIndex(JsonNode quest)
        {
            JsonObject tasks = QuestTasks(quest);
            for (int index = 0; index < TaskPriority.Length; index++)
            {
                if (tasks.ContainsKey(TaskPriority[index])) // Python: `name in tasks` checks keys only.
                    return index;
            }

            return TaskPriority.Length;
        }

        private static string QuestId(JsonNode quest) => Text(Prop(quest, "id")) ?? string.Empty;

        private static string Summarize(JsonNode node)
        {
            string json;
            try
            {
                json = node.ToJsonString();
            }
            catch (Exception)
            {
                json = node.ToString() ?? string.Empty;
            }

            return json.Length > 300 ? json[..300] : json; // dq truncates heartbeat dumps to 300 chars.
        }
    }
}