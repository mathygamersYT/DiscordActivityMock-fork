using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordActivityMockV2
{
    /// <summary>
    /// Launches a hidden, renamed WordPad process during quest farming so the Discord desktop client actually
    /// detects the game: PLAY_ON_DESKTOP quests count playtime from detected processes, and gateway presence
    /// alone is not enough. This mirrors the manual "Start Activity" mechanism in an isolated session folder —
    /// wordpad.exe (plus its dll and top-level .mui) is copied next to a name matching the quest app's exe and
    /// started hidden. When WordPad cannot be resolved or the app is missing from the catalog, LaunchAsync
    /// returns null and the caller falls back to presence-only mode with a warning.
    /// </summary>
    public sealed class QuestGameLauncher : IDisposable
    {
        private const string WordPadExecutable = "wordpad.exe";
        private const int SW_HIDE = 0;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private readonly IReadOnlyList<ActivityItem> _catalog;
        private readonly string _sessionRoot;
        private readonly object _sync = new();
        private readonly List<TrackedLaunch> _tracked = new();
        private bool _disposed;

        public QuestGameLauncher(IReadOnlyList<ActivityItem> catalog, string sessionRoot)
        {
            _catalog = catalog ?? Array.Empty<ActivityItem>();
            _sessionRoot = sessionRoot;
        }

        /// <summary>Pure lookup: normalized exe name for a quest app in the catalog (case-insensitive), or null.</summary>
        public static string? FindCatalogExeName(IReadOnlyList<ActivityItem>? catalog, string? appName)
        {
            if (catalog == null || string.IsNullOrWhiteSpace(appName))
                return null;

            string trimmed = appName.Trim();
            ActivityItem? match = null;
            foreach (ActivityItem item in catalog)
            {
                if (!string.IsNullOrWhiteSpace(item.name) &&
                    string.Equals(item.name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    match = item;
                    break;
                }
            }

            if (match == null || string.IsNullOrWhiteSpace(match.exe))
                return null;

            try
            {
                return ActivityRules.NormalizeExecutableName(match.exe);
            }
            catch (ArgumentException)
            {
                return null; // Catalog entry carries an unusable exe name.
            }
        }

        /// <summary>
        /// Starts a hidden renamed WordPad process for the quest app, or returns null when it cannot be started
        /// (app not in catalog, no usable WordPad source). The caller owns the returned process: kill it when
        /// the quest finishes; <see cref="Dispose"/> cleans up everything still running as a safety net.
        /// </summary>
        public Task<Process?> LaunchAsync(string appName, CancellationToken cancellationToken)
        {
            string? exeName = FindCatalogExeName(_catalog, appName);
            if (exeName == null)
                return Task.FromResult<Process?>(null);

            string? sourceDirectory = ResolveWordPadSourceDirectory();
            if (sourceDirectory == null)
                return Task.FromResult<Process?>(null);

            Directory.CreateDirectory(_sessionRoot);
            string folder = Path.Combine(_sessionRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);

            FileStream sessionLock;
            try
            {
                // Locked like a manual-mode session so other instances' startup cleanup skips it while farming.
                sessionLock = StartupCleanup.AcquireSessionLock(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("Quest farm session lock", ex);
                TryDeleteDirectory(folder);
                return Task.FromResult<Process?>(null);
            }

            bool tracked = false;
            try
            {
                CopyWordPadFiles(sourceDirectory, folder, exeName);
                Process? process = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(folder, exeName + ".exe"),
                    WorkingDirectory = folder,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (process == null)
                    throw new InvalidOperationException("Game process did not start.");

                lock (_sync)
                {
                    _tracked.Add(new TrackedLaunch(folder, sessionLock, process));
                }

                tracked = true;
                _ = HideWindowWhenItAppearsAsync(process, cancellationToken);
                return Task.FromResult<Process?>(process);
            }
            finally
            {
                if (!tracked)
                {
                    sessionLock.Dispose();
                    TryDeleteDirectory(folder);
                }
            }
        }

        private static void CopyWordPadFiles(string sourceDirectory, string targetFolder, string exeName)
        {
            File.Copy(Path.Combine(sourceDirectory, WordPadExecutable),
                      Path.Combine(targetFolder, exeName + ".exe"), overwrite: true);

            string filterSource = Path.Combine(sourceDirectory, "WordpadFilter.dll");
            if (File.Exists(filterSource))
                File.Copy(filterSource, Path.Combine(targetFolder, "WordpadFilter.dll"), overwrite: true);

            // Satellite resources for the exe itself are renamed alongside it; WordPad falls back to its
            // embedded resources when a .mui is missing, so subfolder language files can be skipped.
            string muiSource = Path.Combine(sourceDirectory, WordPadExecutable + ".mui");
            if (File.Exists(muiSource))
                File.Copy(muiSource, Path.Combine(targetFolder, exeName + ".exe.mui"), overwrite: true);
        }

        /// <summary>Bundled resources first (same files manual mode uses), then the system WordPad copy.</summary>
        private static string? ResolveWordPadSourceDirectory()
        {
            string? bundledExe = ResolveBundledAssetPath(Path.Combine("resources", WordPadExecutable));
            if (bundledExe != null && IsValidWordPad(bundledExe))
                return Path.GetDirectoryName(bundledExe)!;

            string programFiles = Environment.GetEnvironmentVariable("ProgramW6432") ??
                                  Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string systemDirectory = Path.Combine(programFiles, "Windows NT", "Accessories");
            string systemExe = Path.Combine(systemDirectory, WordPadExecutable);
            if (File.Exists(systemExe) && IsValidWordPad(systemExe))
                return systemDirectory;

            return null;
        }

        private static bool IsValidWordPad(string executablePath)
        {
            try
            {
                PeImage.ValidateWordPadExecutable(executablePath);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                AppLog.Error("Quest farm WordPad validation", ex);
                return false;
            }
        }

        /// <summary>Same resolution as the manual mode: assets next to the exe, or inside a single-file extraction folder.</summary>
        private static string? ResolveBundledAssetPath(string relativePath)
        {
            string appDirectoryPath = Path.Combine(AppContext.BaseDirectory, relativePath);
            if (File.Exists(appDirectoryPath))
                return appDirectoryPath;

            string processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "DiscordActivityMockV2");
            string extractionRoot = Path.Combine(Path.GetTempPath(), ".net", processName);
            if (!Directory.Exists(extractionRoot))
                return null;

            string? newestMatch = null;
            DateTime newestTime = DateTime.MinValue;
            foreach (string directory in Directory.GetDirectories(extractionRoot))
            {
                string candidate = Path.Combine(directory, relativePath);
                DateTime writeTime = Directory.GetLastWriteTimeUtc(directory);
                if (File.Exists(candidate) && writeTime >= newestTime)
                {
                    newestMatch = candidate;
                    newestTime = writeTime;
                }
            }

            return newestMatch;
        }

        /// <summary>Best-effort hide of the game window, mirroring HideProcessAfterDelayAsync but immediate.</summary>
        private static async Task HideWindowWhenItAppearsAsync(Process process, CancellationToken cancellationToken)
        {
            try
            {
                DateTime retryUntil = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow <= retryUntil && !cancellationToken.IsCancellationRequested)
                {
                    if (process.HasExited)
                        return;

                    process.Refresh();
                    IntPtr windowHandle = process.MainWindowHandle;
                    if (windowHandle != IntPtr.Zero)
                    {
                        ShowWindow(windowHandle, SW_HIDE);
                        return;
                    }

                    await Task.Delay(250, cancellationToken);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Error("Hide quest game window", ex);
            }
        }

        /// <summary>Kills everything still running and removes the session folders. Idempotent.</summary>
        public void Dispose()
        {
            TrackedLaunch[] tracked;
            lock (_sync)
            {
                if (_disposed)
                    return;

                _disposed = true;
                tracked = _tracked.ToArray();
                _tracked.Clear();
            }

            foreach (TrackedLaunch entry in tracked)
            {
                try
                {
                    if (!entry.Process.HasExited)
                        entry.Process.Kill(entireProcessTree: true);
                }
                catch (Exception) { /* already exited or not killable — best effort */ }

                try { entry.Process.WaitForExit(2000); } catch (Exception) { }

                // Releasing the lock lets a later startup clean up if the folder deletion still fails.
                try { entry.SessionLock.Dispose(); } catch (Exception) { }

                TryDeleteDirectory(entry.Folder);
            }
        }

        private static void TryDeleteDirectory(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Orphan folders under the sessions root are removed by StartupCleanup on a later launch.
            }
        }

        private sealed class TrackedLaunch
        {
            public TrackedLaunch(string folder, FileStream sessionLock, Process process)
            {
                Folder = folder;
                SessionLock = sessionLock;
                Process = process;
            }

            public string Folder { get; }
            public FileStream SessionLock { get; }
            public Process Process { get; }
        }
    }
}