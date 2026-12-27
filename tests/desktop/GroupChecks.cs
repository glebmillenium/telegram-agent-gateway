using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using DataGrid = System.Windows.Controls.DataGrid;
using System.Windows.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TelegramGateway;
using CheckBox = System.Windows.Controls.CheckBox;

internal static class GroupChecks
{
    internal static async Task Run(Window overview, GatewayConfig config, Action start, Action stop,
        Func<Func<Task<bool>>, string, Task> wait)
    {
        // Only loopback endpoints, throwaway identities and the desktop check's isolated state.
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var api = builder.Build();
        var checks = new ConcurrentDictionary<(int, long), int>();
        var pending = new ConcurrentQueue<object[]>();
        var other = new ConcurrentQueue<object[]>();
        var unavailable = false;
        static string Name(int id) => id == 111 ? "alpha" : "bravo";
        api.MapPost("/bot{token}/{method}", async (string token, string method, HttpRequest request) =>
        {
            var id = int.Parse(token.Split(':')[0]);
            var data = (await JsonNode.ParseAsync(request.Body))!;
            long chat = (long?)data["chat_id"] ?? 0;
            if (method == "getChatMember")
            {
                if ((long)data["user_id"]! != id) return Results.BadRequest();
                checks.AddOrUpdate((id, chat), 1, (_, n) => n + 1);
                if (unavailable) return Results.Json(new { ok = false, error_code = 503 });
            }
            object result = method switch
            {
                "getMe" => new { id, username = Name(id) + "_bot", is_bot = true },
                "getWebhookInfo" => new { url = "" },
                "getChat" => new { id = chat, type = "supergroup", title = "Fixture" },
                "getChatMember" => new { user = new { id }, status = chat == -20 ? "left" : "member" },
                "getUpdates" when id == 111 && data["allowed_updates"]!.ToString().Contains("my_chat_member") &&
                    pending.TryDequeue(out var batch) => batch,
                "getUpdates" when id == 222 && other.TryDequeue(out var second) => second,
                "getUpdates" => Array.Empty<object>(),
                _ => throw new InvalidOperationException(method)
            };
            return Results.Json(new { ok = true, result });
        });
        api.Urls.Add("http://127.0.0.1:0");
        await api.StartAsync();
        foreach (var id in new[] { 111, 222 })
        {
            var key = "TGNET_TEST_" + id;
            Environment.SetEnvironmentVariable(key, id + ":FIXTURE");
            config.Bots.Add(new BotConfig
            {
                Id = Name(id), TokenEnv = key,
                Options = new JsonObject
                {
                    ["username"] = Name(id) + "_bot", ["api_base"] = api.Urls.Single(),
                    ["scopes"] = JsonNode.Parse("""[{"chat_id":-10,"topic_id":7}]""")
                }
            });
        }
        using var http = new HttpClient();
        async Task<bool> Seen(int next, int events, int? bravoNext = null)
        {
            try
            {
                var health = JsonNode.Parse(await http.GetStringAsync(config.ApiBase + "/health"))!;
                var offsets = health["offsets"]!.AsArray();
                return (int)health["events"]! == events &&
                    offsets.Any(x => (string?)x?["bot"] == "alpha" && (int)x["next_offset"]! == next) &&
                    (bravoNext == null || offsets.Any(x => (string?)x?["bot"] == "bravo" && (int)x["next_offset"]! == bravoNext));
            }
            catch (HttpRequestException) { return false; }
        }
        object Message(int update, int mid, string text, long chat = -10, int topic = 7) => new
        {
            update_id = update, message = new { message_id = mid, message_thread_id = topic, text, date = 1711111111,
                chat = new { id = chat, type = "supergroup", title = chat == -10 ? "Fixture" : "Unscoped" },
                from = new { id = 42, is_bot = false } }
        };
        object Member(int update, string status) => new { update_id = update, my_chat_member = new
        {
            chat = new { id = -10, type = "supergroup" }, new_chat_member = new { status, user = new { id = 111 } }
        } };
        pending.Enqueue([Message(1, 21, "ordinary"), Message(2, 22, "Hi @alpha_bot"),
            Message(3, 23, "@alpha_bot", -20), Message(4, 24, "@alpha_bot", topic: 8)]);
        start();
        await wait(async () => await Seen(5, 1) && checks.GetValueOrDefault((222, -20)) == 1 &&
            checks.GetValueOrDefault((111, -20)) == 1 && checks.GetValueOrDefault((222, -10)) == 2,
            "getUpdates discovers groups and topics, checks both identities, routes only the scoped mention");

        overview.Show();
        var tabs = (System.Windows.Controls.TabControl)overview.FindName("Tabs")!;
        var tree = (System.Windows.Controls.TreeView)overview.FindName("GroupTree")!;
        var grid = (DataGrid)overview.FindName("MemberGrid")!;
        var refresh = (System.Windows.Controls.Button)overview.FindName("GroupRefresh")!;
        TreeViewItem Topic() => (TreeViewItem)tree.Items.Cast<TreeViewItem>().Single(x => (string)x.Header == "Fixture").Items[0];
        CheckBox Flag(int index)
        {
            overview.UpdateLayout();
            var content = grid.Columns[2].GetCellContent(grid.Items[index])!;
            return (CheckBox)VisualTreeHelper.GetChild(content, 0);
        }
        tabs.SelectedItem = overview.FindName("GroupTab");
        overview.UpdateLayout();
        ((TreeViewItem)((TreeViewItem)tree.Items[0]).Items[0]).IsSelected = true;
        await wait(() => Task.FromResult(tree.Items.Count == 2 && !Flag(0).IsEnabled), "absent bot has no enabled flag");
        Topic().IsSelected = true;
        await wait(() => Task.FromResult(Flag(0).IsEnabled && Flag(0).IsChecked == false), "topic starts in mention mode");
        var flag = Flag(0);
        flag.IsChecked = true;
        flag.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        pending.Enqueue([Message(5, 25, "ordinary"), Message(6, 26, "Hi @alpha_bot"), Message(7, 26, "Hi @alpha_bot"),
            Message(8, 27, "other topic", topic: 8)]);
        await wait(async () => await Seen(9, 3) && checks[(111, -10)] == 2 && Flag(1).IsChecked == false,
            "one bot and one topic, no duplicate and no repeat membership calls");

        unavailable = true;
        refresh.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await wait(() => Task.FromResult(refresh.IsEnabled && Flag(0).IsChecked == true), "manual refresh keeps settings after Telegram outage");
        pending.Enqueue([Message(9, 28, "still here")]);
        await wait(() => Seen(10, 4), "temporary outage does not evict a member");
        unavailable = false;
        pending.Enqueue([Member(10, "kicked"), Message(11, 29, "@alpha_bot")]);
        await wait(() => Seen(12, 4), "my_chat_member blocks a removed bot");
        pending.Enqueue([Member(12, "member"), Message(13, 30, "Hello @bravo_bot"),
            new { update_id = 14, message = new { message_id = 31,
            chat = new { id = -10, type = "supergroup" }, message_thread_id = 7, forum_topic_closed = new { } } }]);
        other.Enqueue([Message(1, 30, "Hello @bravo_bot")]);
        await wait(() => Seen(15, 6), "one listener plus one mentioned bot, no extra event on close");
        stop();
        var startButton = (System.Windows.Controls.Button)overview.FindName("StartButton")!;
        await wait(() => Task.FromResult(!tree.IsEnabled && tree.Items.Count == 0 && startButton.IsEnabled),
            "groups pause after the host releases the database");
        start();
        await wait(async () => await Seen(15, 6) && tree.IsEnabled && tree.Items.Count == 2, "restart preserves catalog and cursor");
        Topic().IsSelected = true;
        await wait(() => Task.FromResult(Topic().Header.ToString()!.Contains("закрыта") && Flag(0).IsChecked == true),
            "closed topic and subscription survive restart");

        other.Enqueue([Message(2, 32, "@bravo_bot original")]);
        await wait(() => Seen(15, 7, 3), "original known only to bravo");
        var group = new { id = -10, type = "supergroup", is_forum = true };
        var pin = new { message_id = 34, date = 1711111113, chat = group, from = new { id = 42, username = "alex" },
            pinned_message = new { message_id = 33, date = 1711111112, chat = group, message_thread_id = 7,
                text = "quoted @bravo_bot" } };
        var reaction = new { message_id = 32, date = 1711111114, chat = group, user = new { id = 42 },
            old_reaction = Array.Empty<object>(), new_reaction = new[] { new { type = "emoji", emoji = "👍" } } };
        pending.Enqueue([new { update_id = 15, message = pin }, new { update_id = 16, message_reaction = reaction }]);
        other.Enqueue([new { update_id = 3, message = pin }, new { update_id = 4, message_reaction = reaction }]);
        await wait(() => Seen(17, 10, 5), "one pin for the subscriber, one reaction each for subscriber and recipient");
        tabs.SelectedItem = overview.FindName("JournalTab");
        var history = (DataGrid)overview.FindName("HistoryGrid")!;
        await wait(() => Task.FromResult(history.Items.Count == 10), "journal shows both notifications");
        var previews = history.Items.Cast<object>().Select(row => (string)row.GetType().GetProperty("Preview")!.GetValue(row)!).ToArray();
        if (previews.Count(p => p.Contains("[Закрепление]") && p.Contains("quoted @bravo_bot")) != 1 ||
            previews.Count(p => p.Contains("[Реакция]") && p.Contains("👍")) != 2)
            throw new Exception("Missing pin or reaction preview in the journal");
    }
}
