using System.Windows;
using TelegramGateway;
using CheckBox = System.Windows.Controls.CheckBox;
using TreeViewItem = System.Windows.Controls.TreeViewItem;

namespace GatewayTray;

internal partial class BotOverview
{
    private sealed record MemberRow(BotConfig Bot, string State, string Time, bool Enabled, bool All)
    {
        public string Id => Bot.Id;
    }

    private GroupEntry? SelectedGroup => (GroupTree.SelectedItem as TreeViewItem)?.Tag as GroupEntry;

    private void LoadGroups()
    {
        var store = gateway.Memberships?.Store;
        var selected = SelectedGroup;
        GroupTree.Items.Clear();
        GroupPanel.IsEnabled = store is not null;
        GroupTitle.Text = store is null ? "Шлюз остановлен" : "Пока нет групп";
        GroupHint.Text = "";
        MemberGrid.ItemsSource = null;
        if (store is null) return;
        TreeViewItem? root = null, selection = null;
        foreach (var group in store.Groups())
        {
            var suffix = group.State switch { "closed" => " · закрыта", "unavailable" => " · нет доступа", _ => "" };
            var item = new TreeViewItem
            {
                Tag = group, Header = group.Title + suffix, IsExpanded = true,
                Padding = new Thickness(4, 5, 4, 5),
                ToolTip = $"{group.Chat} / {group.Topic?.ToString() ?? "—"}"
            };
            if (group.Topic is null) GroupTree.Items.Add(root = item);
            else root?.Items.Add(item);
            if (group.Chat == selected?.Chat && group.Topic == selected.Topic) selection = item;
        }
        if (GroupTree.Items.Count != 0)
            (selection ?? (TreeViewItem)GroupTree.Items[0]).IsSelected = true;
    }

    private void ShowMembers()
    {
        if (SelectedGroup is not { } group || gateway.Memberships is not { } service) return;
        GroupTitle.Text = group.Title + (group.Topic is null ? " · без темы" : $" · #{group.Topic}");
        var seen = group.Seen is long at ? $"Последнее наблюдение {DateTimeOffset.FromUnixTimeSeconds(at).LocalDateTime:g}. " : "";
        GroupHint.Text = seen + "По умолчанию бот получает упоминания и ответы. Флажок действует только для выбранной темы и доступных боту сообщений Telegram.";
        MemberGrid.ItemsSource = service.Store.GroupBots(group.Chat, group.Topic).Select(member =>
        {
            var state = member.Status switch
            {
                "creator" or "administrator" => "Администратор",
                "member" => "Участник",
                "restricted" => "Ограничен",
                "left" => "Вышел",
                "kicked" => "Исключён",
                _ => "Неизвестно"
            };
            var present = member.Status is "creator" or "administrator" or "member" or "restricted";
            if (!member.Allowed && present) state += " · вне области";
            if (member.Pending) state += " · не проверено";
            var time = member.Checked is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("dd.MM.yy HH:mm:ss") : "—";
            return new MemberRow(member.Bot, state, time, present && member.Allowed && (!member.Pending || member.All), member.All);
        }).ToArray();
    }

    private void ReceiveAllClick(object sender, RoutedEventArgs args)
    {
        if (sender is not CheckBox { DataContext: MemberRow row } box || SelectedGroup is not { } group) return;
        gateway.Memberships?.Store.SetReceiveAll(row.Bot, group.Chat, group.Topic, box.IsChecked == true);
        ShowMembers();
    }

    private async Task RefreshMembers()
    {
        GroupRefresh.IsEnabled = false;
        try
        {
            if (SelectedGroup is { } group && gateway.Memberships is { } service)
                await service.RefreshAsync(group.Chat, lifetime.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!closed)
            {
                GroupRefresh.IsEnabled = true;
                LoadGroups();
            }
        }
    }
}
