using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DiscordActivityMockV2;

public sealed partial class MainWindow
{
    private static readonly HttpClient QuestClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private const string QuestCatalogUrl =
        "https://raw.githubusercontent.com/lucifer-reborn/All-Discord-Quests/main/quests.json";

    private sealed record OrbQuest(string Name, int Orbs, DateTimeOffset Ends, string Requirements);

    private async void OrbQuests_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        bool spanish = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";
        try
        {
            using var response = await QuestClient.GetAsync(QuestCatalogUrl);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            var quests = ReadOrbQuests(document.RootElement, DateTimeOffset.UtcNow, spanish);
            var sort = new ComboBox { ItemsSource = spanish
                ? new[] { "Vencimiento", "Mayor recompensa" }
                : new[] { "Expiration", "Highest reward" }, SelectedIndex = 0 };
            var list = new ListView { MaxHeight = 200 };
            void Refresh()
            {
                var ordered = sort.SelectedIndex == 1
                    ? quests.OrderByDescending(quest => quest.Orbs).ThenBy(quest => quest.Ends)
                    : quests.OrderBy(quest => quest.Ends);
                list.ItemsSource = ordered.Select(quest =>
                    $"{quest.Name}\n{quest.Orbs} Orbs · {quest.Ends.ToLocalTime():g}\n{quest.Requirements}").ToArray();
            }
            sort.SelectionChanged += (_, _) => Refresh();
            Refresh();

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = quests.Count == 0
                    ? (spanish ? "El catálogo no contiene misiones vigentes con Orbs." : "The catalog has no active Orb quests.")
                    : (spanish ? "Catálogo comunitario. Confirma la disponibilidad en tu cuenta de Discord."
                               : "Community catalog. Check availability in your Discord account."),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(sort);
            content.Children.Add(list);
            content.Children.Add(new HyperlinkButton
            {
                Content = spanish ? "Abrir misiones en Discord" : "Open quests in Discord",
                NavigateUri = new Uri("https://discord.com/discover/quests")
            });
            await new ContentDialog
            {
                XamlRoot = this.Content.XamlRoot,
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
