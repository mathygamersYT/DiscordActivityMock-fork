using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace DiscordActivityMockV2;

public sealed partial class MainWindow
{
    private static readonly HttpClient QuestClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private const string QuestCatalogUrl =
        "https://raw.githubusercontent.com/lucifer-reborn/All-Discord-Quests/main/quests.json";

    private sealed record OrbQuest(string Name, int Orbs, DateTimeOffset Ends, string Requirements);

    private OrbQuestPreferences? _orbPreferences;
    private OrbQuestCycle? _orbCycle;
    private readonly List<string> _orbCycleLog = new();
    private event Action? OrbCycleChanged;

    private OrbQuestPreferences OrbPreferences =>
        _orbPreferences ??= OrbQuestPreferencesStore.Load(OrbQuestPreferencesStore.DefaultPath);

    private void SaveOrbPreferences() =>
        OrbQuestPreferencesStore.Save(OrbQuestPreferencesStore.DefaultPath, OrbPreferences);

    private static bool OrbSpanish =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";

    private OrbQuestCycle OrbCycle
    {
        get
        {
            if (_orbCycle == null)
            {
                // The cycle has its own launcher and processes; it never uses the activity simulator's session.
                _orbCycle = new OrbQuestCycle(new ShellGameLauncher());
                _orbCycle.Progress += cycleEvent => DispatcherQueue.TryEnqueue(() => OnOrbCycleProgress(cycleEvent));
            }
            return _orbCycle;
        }
    }

    private void StopOrbCycle() => _orbCycle?.Stop();

    private void OnOrbCycleProgress(OrbCycleEvent cycleEvent)
    {
        bool spanish = OrbSpanish;
        string line = cycleEvent.Kind switch
        {
            OrbCycleEventKind.Opened => spanish
                ? $"Abierto: {cycleEvent.Quest}. Siguiente a las {cycleEvent.NextAt?.ToLocalTime():t}."
                : $"Opened: {cycleEvent.Quest}. Next at {cycleEvent.NextAt?.ToLocalTime():t}.",
            OrbCycleEventKind.Skipped => spanish
                ? $"Omitido: {cycleEvent.Quest}. {OrbReason(cycleEvent.Reason, true)}"
                : $"Skipped: {cycleEvent.Quest}. {OrbReason(cycleEvent.Reason, false)}",
            OrbCycleEventKind.Finished => spanish ? "Ciclo terminado." : "Cycle finished.",
            _ => spanish ? "Ciclo detenido." : "Cycle stopped."
        };
        if (cycleEvent.Kind == OrbCycleEventKind.Skipped)
            AppLog.Warning("Orb cycle", $"{cycleEvent.Quest}: {cycleEvent.Reason}");
        _orbCycleLog.Add($"{DateTime.Now:t}  {line}");
        if (_orbCycleLog.Count > 30)
            _orbCycleLog.RemoveAt(0);
        OrbCycleChanged?.Invoke();
    }

    private static string OrbReason(string? reason, bool spanish) => reason switch
    {
        "NotConfigured" => spanish ? "Juego no configurado." : "Game not configured.",
        "UnsupportedTarget" => spanish ? "Solo se admiten archivos .exe, .lnk o .url." : "Only .exe, .lnk or .url files are supported.",
        "TargetMissing" => spanish ? "El archivo del juego ya no existe." : "The game file no longer exists.",
        null or "" => spanish ? "No se pudo abrir." : "Could not open it.",
        _ => (spanish ? "No se pudo abrir: " : "Could not open it: ") + reason
    };

    private async Task<string?> PickOrbGameAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add(".exe");
        picker.FileTypeFilter.Add(".lnk");
        picker.FileTypeFilter.Add(".url");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private async void OrbQuests_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        bool spanish = OrbSpanish;
        Action? cycleChanged = null;
        try
        {
            using var response = await QuestClient.GetAsync(QuestCatalogUrl);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            var quests = ReadOrbQuests(document.RootElement, DateTimeOffset.UtcNow, spanish);
            var preferences = OrbPreferences;

            var sort = new ComboBox { ItemsSource = spanish
                ? new[] { "Vencimiento", "Mayor recompensa" }
                : new[] { "Expiration", "Highest reward" }, SelectedIndex = 0 };
            var onlyChecked = new CheckBox
            {
                Content = spanish ? "Mostrar solo las marcadas" : "Show checked only",
                IsChecked = preferences.OnlyChecked
            };
            var rows = new StackPanel { Spacing = 6 };
            var startCycle = new Button { Content = spanish ? "Iniciar ciclo" : "Start cycle" };
            var stopCycle = new Button { Content = spanish ? "Detener" : "Stop" };
            var cycleStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

            IEnumerable<OrbQuest> Ordered() => sort.SelectedIndex == 1
                ? quests.OrderByDescending(quest => quest.Orbs).ThenBy(quest => quest.Ends)
                : quests.OrderBy(quest => quest.Ends);

            void UpdateCycleControls()
            {
                bool running = _orbCycle?.IsRunning == true;
                startCycle.IsEnabled = !running && quests.Any(quest => preferences.IsChecked(quest.Name));
                stopCycle.IsEnabled = running;
                cycleStatus.Text = _orbCycleLog.Count == 0
                    ? (spanish ? "Abre el juego de cada misión marcada durante 15 minutos, una tras otra. Sigue en marcha aunque cierres esta ventana."
                               : "Opens each checked quest's game for 15 minutes, one after another. It keeps going if you close this window.")
                    : string.Join("\n", _orbCycleLog.TakeLast(6));
            }

            void Refresh()
            {
                rows.Children.Clear();
                foreach (var quest in Ordered())
                {
                    bool isChecked = preferences.IsChecked(quest.Name);
                    if (onlyChecked.IsChecked == true && !isChecked)
                        continue;

                    var row = new Grid { ColumnSpacing = 6 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var check = new CheckBox
                    {
                        IsChecked = isChecked,
                        Content = new TextBlock
                        {
                            Text = $"{quest.Name}\n{quest.Orbs} Orbs · {quest.Ends.ToLocalTime():g}\n{quest.Requirements}",
                            TextWrapping = TextWrapping.Wrap
                        }
                    };
                    check.Click += (_, _) =>
                    {
                        preferences.SetChecked(quest.Name, check.IsChecked == true);
                        SaveOrbPreferences();
                        if (onlyChecked.IsChecked == true)
                            Refresh();
                        else
                            UpdateCycleControls();
                    };
                    row.Children.Add(check);

                    string? game = preferences.GameFor(quest.Name);
                    var pick = new Button
                    {
                        Content = game == null ? (spanish ? "Elegir juego" : "Pick game") : (spanish ? "Cambiar juego" : "Change game"),
                        VerticalAlignment = VerticalAlignment.Top
                    };
                    ToolTipService.SetToolTip(pick, game ?? (spanish ? "Sin juego configurado" : "No game configured"));
                    pick.Click += async (_, _) =>
                    {
                        string? path = await PickOrbGameAsync();
                        if (path == null)
                            return;
                        preferences.SetGame(quest.Name, path);
                        SaveOrbPreferences();
                        Refresh();
                    };
                    Grid.SetColumn(pick, 1);
                    row.Children.Add(pick);

                    if (game != null)
                    {
                        var clear = new Button { Content = "✕", VerticalAlignment = VerticalAlignment.Top };
                        ToolTipService.SetToolTip(clear, spanish ? "Quitar juego" : "Remove game");
                        clear.Click += (_, _) =>
                        {
                            preferences.SetGame(quest.Name, null);
                            SaveOrbPreferences();
                            Refresh();
                        };
                        Grid.SetColumn(clear, 2);
                        row.Children.Add(clear);
                    }
                    rows.Children.Add(row);
                }
                if (rows.Children.Count == 0 && quests.Count > 0)
                    rows.Children.Add(new TextBlock { Text = spanish ? "No hay misiones marcadas." : "No checked quests." });
                UpdateCycleControls();
            }

            sort.SelectionChanged += (_, _) => Refresh();
            onlyChecked.Click += (_, _) =>
            {
                preferences.OnlyChecked = onlyChecked.IsChecked == true;
                SaveOrbPreferences();
                Refresh();
            };
            startCycle.Click += (_, _) =>
            {
                var items = Ordered().Where(quest => preferences.IsChecked(quest.Name))
                    .Select(quest => new OrbCycleItem(quest.Name, preferences.GameFor(quest.Name))).ToList();
                // TryStart refuses a second cycle; the button is also disabled while one runs.
                if (items.Count > 0 && OrbCycle.TryStart(items))
                    _orbCycleLog.Clear();
                UpdateCycleControls();
            };
            stopCycle.Click += (_, _) => StopOrbCycle();
            cycleChanged = UpdateCycleControls;
            OrbCycleChanged += cycleChanged;
            Refresh();

            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(onlyChecked, 1);
            header.Children.Add(sort);
            header.Children.Add(onlyChecked);

            var cycleButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            cycleButtons.Children.Add(startCycle);
            cycleButtons.Children.Add(stopCycle);

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = quests.Count == 0
                    ? (spanish ? "El catálogo no contiene misiones vigentes con Orbs." : "The catalog has no active Orb quests.")
                    : (spanish ? "Catálogo comunitario. Desmarca las misiones que no aparecen en tu cuenta de Discord."
                               : "Community catalog. Uncheck the quests that do not appear in your Discord account."),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(header);
            content.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 240 });
            content.Children.Add(cycleButtons);
            content.Children.Add(cycleStatus);
            content.Children.Add(new HyperlinkButton
            {
                Content = spanish ? "Abrir misiones en Discord" : "Open quests in Discord",
                NavigateUri = new Uri("https://discord.com/discover/quests")
            });
            await new ContentDialog
            {
                XamlRoot = this.Content.XamlRoot,
                RequestedTheme = CurrentElementTheme,
                Title = spanish ? "Misiones con Orbs" : "Orb quests",
                Content = content,
                CloseButtonText = spanish ? "Cerrar" : "Close"
            }.ShowAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            await ShowDialogAsync("Orbs", spanish ? "No se pudo cargar el catálogo. Inténtalo nuevamente."
                                                     : "Could not load the catalog. Try again.");
        }
        finally
        {
            if (cycleChanged != null)
                OrbCycleChanged -= cycleChanged;
            button.IsEnabled = true;
        }
    }

    private static List<OrbQuest> ReadOrbQuests(JsonElement root, DateTimeOffset now, bool spanish)
    {
        if (root.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected an array of quests.");

        var quests = new HashSet<OrbQuest>();
        foreach (var entry in root.EnumerateArray())
        {
            var config = Property(entry, "config");
            if (Property(entry, "preview").ValueKind == JsonValueKind.True ||
                !DateTimeOffset.TryParse(StringValue(Property(config, "starts_at")), out var starts) ||
                !DateTimeOffset.TryParse(StringValue(Property(config, "expires_at")), out var ends) ||
                starts > now || ends <= now)
                continue;

            var name = StringValue(Property(Property(config, "messages"), "quest_name"));
            var rewards = Property(Property(config, "rewards_config"), "rewards");
            if (string.IsNullOrWhiteSpace(name) || rewards.ValueKind != JsonValueKind.Array)
                continue;

            int orbs = rewards.EnumerateArray().Select(reward => IntegerValue(Property(reward, "orb_quantity")))
                .DefaultIfEmpty().Max();
            if (orbs <= 0)
                continue;

            var taskConfig = Property(config, "task_config_v2");
            var tasks = Property(taskConfig, "tasks");
            bool alternative = StringValue(Property(taskConfig, "join_operator")) == "or";
            string separator = alternative ? (spanish ? " o " : " or ") : " + ";
            var requirements = tasks.ValueKind == JsonValueKind.Object
                ? string.Join(separator, tasks.EnumerateObject().Select(task => FormatTask(task, spanish)))
                : "";
            quests.Add(new OrbQuest(name, orbs, ends, requirements));
        }
        return quests.ToList();
    }

    private static string FormatTask(JsonProperty task, bool spanish)
    {
        int seconds = IntegerValue(Property(task.Value, "target"));
        return task.Name switch
        {
            "WATCH_VIDEO" => $"{(spanish ? "Ver video" : "Watch video")} · {seconds} s",
            "WATCH_VIDEO_ON_MOBILE" => $"{(spanish ? "Ver video en móvil" : "Watch on mobile")} · {seconds} s",
            "PLAY_ON_DESKTOP" => $"{(spanish ? "Jugar en PC" : "Play on desktop")} · {seconds / 60d:0.#} min",
            "STREAM_ON_DESKTOP" => $"{(spanish ? "Transmitir en PC" : "Stream on desktop")} · {seconds / 60d:0.#} min",
            _ => spanish ? "Ver requisito en Discord" : "See requirement in Discord"
        };
    }

    private static JsonElement Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string? StringValue(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static int IntegerValue(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) ? value : 0;
}
