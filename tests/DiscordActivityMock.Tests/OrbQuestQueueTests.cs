using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DiscordActivityMockV2.Tests
{
    public class OrbQuestQueueTests
    {
        private sealed class FakeLauncher : IOrbGameLauncher
        {
            public readonly List<string> Launched = new();
            public readonly HashSet<string> Failing = new();

            public string? Validate(string target) => target.StartsWith("missing", StringComparison.Ordinal) ? "TargetMissing" : null;

            public Process? Launch(string target)
            {
                if (Failing.Contains(target))
                    throw new InvalidOperationException("boom");
                Launched.Add(target);
                return null;
            }

            public void Close(Process process) { }
        }

        /// <summary>A delay that waits until the test releases it, so steps can be observed one by one.</summary>
        private sealed class ManualDelay
        {
            private readonly ConcurrentQueue<TaskCompletionSource> _pending = new();
            public readonly List<TimeSpan> Requested = new();

            public Task Wait(TimeSpan time, CancellationToken token)
            {
                lock (Requested) Requested.Add(time);
                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => source.TrySetCanceled(token));
                _pending.Enqueue(source);
                return source.Task;
            }

            public int Count { get { lock (Requested) return Requested.Count; } }

            public void ReleaseOne()
            {
                if (_pending.TryDequeue(out var source))
                    source.TrySetResult();
            }
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            for (int i = 0; i < 200 && !condition(); i++)
                await Task.Delay(10);
            Assert.True(condition());
        }

        [Fact]
        public async Task Cycle_opens_each_game_waits_play_time_and_reports_skipped_quests()
        {
            var launcher = new FakeLauncher();
            launcher.Failing.Add("broken.exe");
            var events = new ConcurrentQueue<OrbCycleEvent>();
            var cycle = new OrbQuestCycle(launcher, delay: (_, _) => Task.CompletedTask);
            cycle.Progress += events.Enqueue;

            Assert.True(cycle.TryStart(new[]
            {
                new OrbCycleItem("A", "a.exe"),
                new OrbCycleItem("Unset", null),
                new OrbCycleItem("Missing", "missing.exe"),
                new OrbCycleItem("Broken", "broken.exe"),
                new OrbCycleItem("B", "b.exe"),
            }));
            await cycle.Completion;

            Assert.Equal(new[] { "a.exe", "b.exe" }, launcher.Launched);
            var list = events.ToList();
            Assert.Equal(new[]
            {
                OrbCycleEventKind.Opened, OrbCycleEventKind.Skipped, OrbCycleEventKind.Skipped,
                OrbCycleEventKind.Skipped, OrbCycleEventKind.Opened, OrbCycleEventKind.Finished
            }, list.Select(e => e.Kind));
            Assert.Equal("NotConfigured", list[1].Reason);
            Assert.Equal("TargetMissing", list[2].Reason);
            Assert.Equal("boom", list[3].Reason);
            Assert.Equal(TimeSpan.FromMinutes(15), cycle.PlayTime);
        }

        [Fact]
        public async Task Second_cycle_is_refused_while_one_runs_and_stop_cancels_the_timer()
        {
            var launcher = new FakeLauncher();
            var delay = new ManualDelay();
            var events = new ConcurrentQueue<OrbCycleEvent>();
            var cycle = new OrbQuestCycle(launcher, delay: delay.Wait);
            cycle.Progress += events.Enqueue;
            var items = new[] { new OrbCycleItem("A", "a.exe"), new OrbCycleItem("B", "b.exe") };

            Assert.True(cycle.TryStart(items));
            await WaitUntil(() => delay.Count == 1);
            Assert.True(cycle.IsRunning);
            Assert.False(cycle.TryStart(items));

            cycle.Stop();
            await cycle.Completion;

            Assert.False(cycle.IsRunning);
            Assert.Equal(new[] { "a.exe" }, launcher.Launched);
            Assert.Equal(OrbCycleEventKind.Stopped, events.Last().Kind);
            Assert.True(cycle.TryStart(items));
            cycle.Stop();
            await cycle.Completion;
        }

        [Fact]
        public async Task Next_game_opens_only_after_the_wait()
        {
            var launcher = new FakeLauncher();
            var delay = new ManualDelay();
            var cycle = new OrbQuestCycle(launcher, delay: delay.Wait);

            cycle.TryStart(new[] { new OrbCycleItem("A", "a.exe"), new OrbCycleItem("B", "b.exe") });
            await WaitUntil(() => delay.Count == 1);
            Assert.Equal(new[] { "a.exe" }, launcher.Launched);

            delay.ReleaseOne();
            await WaitUntil(() => delay.Count == 2);
            Assert.Equal(new[] { "a.exe", "b.exe" }, launcher.Launched);

            delay.ReleaseOne();
            await cycle.Completion;
            Assert.All(delay.Requested, time => Assert.Equal(OrbQuestCycle.DefaultPlayTime, time));
        }

        [Fact]
        public void Preferences_round_trip_and_new_quests_start_checked()
        {
            using var temp = new TempDirectory();
            string path = temp.Combine("orb-quests.json");

            var preferences = OrbQuestPreferencesStore.Load(path);
            Assert.True(preferences.IsChecked("Any quest"));
            preferences.SetChecked("Hidden", false);
            preferences.SetGame("Game Quest", @"C:\Games\game.exe");
            preferences.OnlyChecked = true;
            Assert.True(OrbQuestPreferencesStore.Save(path, preferences));

            var loaded = OrbQuestPreferencesStore.Load(path);
            Assert.False(loaded.IsChecked("hidden"));
            Assert.True(loaded.IsChecked("New quest"));
            Assert.Equal(@"C:\Games\game.exe", loaded.GameFor("game quest"));
            Assert.True(loaded.OnlyChecked);

            loaded.SetChecked("Hidden", true);
            loaded.SetGame("Game Quest", null);
            Assert.True(loaded.IsChecked("Hidden"));
            Assert.Null(loaded.GameFor("Game Quest"));
        }

        [Fact]
        public void Corrupt_preferences_fall_back_to_defaults()
        {
            using var temp = new TempDirectory();
            string path = temp.CreateFile("orb-quests.json", System.Text.Encoding.UTF8.GetBytes("{not json"));
            Assert.Empty(OrbQuestPreferencesStore.Load(path).Unchecked);
        }

        [Fact]
        public void Shell_launcher_explains_unusable_targets()
        {
            using var temp = new TempDirectory();
            var launcher = new ShellGameLauncher();
            Assert.Equal("NotConfigured", launcher.Validate(" "));
            Assert.Equal("UnsupportedTarget", launcher.Validate("game.exe"));
            Assert.Equal("UnsupportedTarget", launcher.Validate(temp.CreateFile("notes.txt")));
            Assert.Equal("TargetMissing", launcher.Validate(temp.Combine("gone.exe")));
            Assert.Null(launcher.Validate(temp.CreateFile("game.url")));
        }
    }
}
