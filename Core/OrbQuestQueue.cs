using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordActivityMockV2
{
    /// <summary>
    /// What the user chose in the Orbs view: quests that do not appear in their account (unchecked) and the
    /// game each quest opens. Unchecked names are stored instead of checked ones so that new quests start checked.
    /// </summary>
    public sealed class OrbQuestPreferences
    {
        public List<string> Unchecked { get; set; } = new();
        public Dictionary<string, string> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool OnlyChecked { get; set; }

        public bool IsChecked(string quest) => !Unchecked.Contains(quest, StringComparer.OrdinalIgnoreCase);

        public void SetChecked(string quest, bool isChecked)
        {
            Unchecked.RemoveAll(name => string.Equals(name, quest, StringComparison.OrdinalIgnoreCase));
            if (!isChecked)
                Unchecked.Add(quest);
        }

        public string? GameFor(string quest) =>
            Games.TryGetValue(quest, out var target) && !string.IsNullOrWhiteSpace(target) ? target : null;

        public void SetGame(string quest, string? target)
        {
            if (string.IsNullOrWhiteSpace(target))
                Games.Remove(quest);
            else
                Games[quest] = target.Trim();
        }
    }

    /// <summary>Loads and saves <see cref="OrbQuestPreferences"/> as JSON next to the app settings.</summary>
    public static class OrbQuestPreferencesStore
    {
        public static readonly string DefaultPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiscordActivityMock", "orb-quests.json");

        public static OrbQuestPreferences Load(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var loaded = JsonSerializer.Deserialize(File.ReadAllText(path), OrbQuestJsonContext.Default.OrbQuestPreferences);
                    if (loaded != null)
                    {
                        // Restore case-insensitive lookups, which JSON deserialization does not keep.
                        loaded.Games = new Dictionary<string, string>(loaded.Games ?? new(), StringComparer.OrdinalIgnoreCase);
                        loaded.Unchecked ??= new();
                        return loaded;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                AppLog.Error("Load Orb quest preferences", ex);
            }
            return new OrbQuestPreferences();
        }

        public static bool Save(string path, OrbQuestPreferences preferences)
        {
            string tempPath = path + ".tmp";
            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllText(tempPath, JsonSerializer.Serialize(preferences, OrbQuestJsonContext.Default.OrbQuestPreferences));
                File.Move(tempPath, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("Save Orb quest preferences", ex);
                try { File.Delete(tempPath); } catch (Exception) { }
                return false;
            }
        }
    }

    [JsonSerializable(typeof(OrbQuestPreferences))]
    [JsonSourceGenerationOptions(WriteIndented = true)]
    internal partial class OrbQuestJsonContext : JsonSerializerContext
    {
    }

    /// <summary>One quest in the cycle and the game target configured for it (null when not configured).</summary>
    public sealed record OrbCycleItem(string Quest, string? Game);

    public enum OrbCycleEventKind { Opened, Skipped, Finished, Stopped }

    /// <summary>Progress of a cycle. <see cref="Reason"/> explains a skipped quest.</summary>
    public sealed record OrbCycleEvent(OrbCycleEventKind Kind, string? Quest, string? Reason, DateTimeOffset? NextAt = null);

    /// <summary>Opens a game target. Returns the started process (null when the shell gave none) or throws.</summary>
    public interface IOrbGameLauncher
    {
        /// <summary>Returns a reason when the target cannot be opened, or null when it looks valid.</summary>
        string? Validate(string target);
        Process? Launch(string target);
        void Close(Process process);
    }

    /// <summary>
    /// Opens each checked quest's game in turn, waits <see cref="PlayTime"/>, and moves on. It runs apart from the
    /// activity simulator: it never touches the WordPad session or the simulator's process.
    /// Only one cycle runs at a time; <see cref="TryStart"/> refuses a second one.
    /// </summary>
    public sealed class OrbQuestCycle
    {
        public static readonly TimeSpan DefaultPlayTime = TimeSpan.FromMinutes(15);

        private readonly IOrbGameLauncher _launcher;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<DateTimeOffset> _now;
        private readonly object _sync = new();
        private CancellationTokenSource? _cancellation;
        private Task? _running;

        public OrbQuestCycle(IOrbGameLauncher launcher, TimeSpan? playTime = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null)
        {
            _launcher = launcher;
            PlayTime = playTime ?? DefaultPlayTime;
            _delay = delay ?? Task.Delay;
            _now = now ?? (() => DateTimeOffset.Now);
        }

        public TimeSpan PlayTime { get; }

        public bool IsRunning
        {
            get { lock (_sync) return _running is { IsCompleted: false }; }
        }

        /// <summary>Raised for each step. It is raised on the thread that runs the cycle.</summary>
        public event Action<OrbCycleEvent>? Progress;

        /// <summary>Starts a cycle over <paramref name="items"/>. Returns false if one is already running.</summary>
        public bool TryStart(IReadOnlyList<OrbCycleItem> items)
        {
            lock (_sync)
            {
                if (_running is { IsCompleted: false })
                    return false;
                _cancellation?.Dispose();
                _cancellation = new CancellationTokenSource();
                _running = RunAsync(items.ToArray(), _cancellation.Token);
                return true;
            }
        }

        /// <summary>Cancels the timer of the running cycle. The game that is open is left as it is.</summary>
        public void Stop()
        {
            lock (_sync)
                _cancellation?.Cancel();
        }

        /// <summary>The running cycle, for callers that need to wait for it (tests).</summary>
        public Task Completion
        {
            get { lock (_sync) return _running ?? Task.CompletedTask; }
        }

        private async Task RunAsync(OrbCycleItem[] items, CancellationToken token)
        {
            // Let TryStart return before the first event is raised.
            await Task.Yield();
            Process? previous = null;
            try
            {
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();

                    string? reason = item.Game == null ? "NotConfigured" : _launcher.Validate(item.Game);
                    Process? process = null;
                    if (reason == null)
                    {
                        try
                        {
                            process = _launcher.Launch(item.Game!);
                        }
                        catch (Exception ex)
                        {
                            AppLog.Error("Orb cycle launch", ex);
                            reason = ex.Message;
                        }
                    }
                    if (reason != null)
                    {
                        Raise(new OrbCycleEvent(OrbCycleEventKind.Skipped, item.Quest, reason));
                        continue;
                    }

                    // The previous game had its time; close it now that the next one has started.
                    CloseQuietly(previous);
                    previous = process;
                    Raise(new OrbCycleEvent(OrbCycleEventKind.Opened, item.Quest, null, _now() + PlayTime));
                    await _delay(PlayTime, token).ConfigureAwait(false);
                }
                CloseQuietly(previous);
                Raise(new OrbCycleEvent(OrbCycleEventKind.Finished, null, null));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Stopping only cancels the timer; the open game keeps running. Release our handle to it.
                previous?.Dispose();
                Raise(new OrbCycleEvent(OrbCycleEventKind.Stopped, null, null));
            }
        }

        private void CloseQuietly(Process? process)
        {
            if (process == null)
                return;
            try
            {
                _launcher.Close(process);
            }
            catch (Exception ex)
            {
                AppLog.Error("Orb cycle close", ex);
            }
        }

        private void Raise(OrbCycleEvent cycleEvent)
        {
            try
            {
                Progress?.Invoke(cycleEvent);
            }
            catch (Exception ex)
            {
                AppLog.Error("Orb cycle progress", ex);
            }
        }
    }

    /// <summary>Opens a game the user picked: an .exe, a shortcut (.lnk) or an internet shortcut (.url, as Steam makes).</summary>
    public sealed class ShellGameLauncher : IOrbGameLauncher
    {
        private static readonly string[] SupportedExtensions = { ".exe", ".lnk", ".url" };

        public string? Validate(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
                return "NotConfigured";
            if (!Path.IsPathFullyQualified(target) ||
                !SupportedExtensions.Contains(Path.GetExtension(target), StringComparer.OrdinalIgnoreCase))
                return "UnsupportedTarget";
            if (!File.Exists(target))
                return "TargetMissing";
            return null;
        }

        public Process? Launch(string target)
        {
            var info = new ProcessStartInfo(target) { UseShellExecute = true };
            if (string.Equals(Path.GetExtension(target), ".exe", StringComparison.OrdinalIgnoreCase))
                info.WorkingDirectory = Path.GetDirectoryName(target) ?? "";
            // Shortcuts may hand off to a launcher and return no process; that still counts as opened.
            return Process.Start(info);
        }

        /// <summary>Asks the game to close its window. It is never killed, so unsaved progress is not lost.</summary>
        public void Close(Process process)
        {
            using (process)
            {
                if (!process.HasExited)
                    process.CloseMainWindow();
            }
        }
    }
}
