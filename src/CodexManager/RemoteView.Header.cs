using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexManager;

// The chat heading under the host line, laid out and behaving like the desktop chat pane's:
// provider and title, then search, copy, copy ID, fork, reconnect, resume, archive or stop, and delete.
public sealed partial class RemoteView
{
    private readonly Image chatProviderIcon = new() { Name = "RemoteChatProviderIcon", Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock chatHeading = new() { Name = "RemoteChatHeading", FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock chatStatus = new() { Name = "RemoteChatStatus", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = false };
    private readonly TextBlock workspaceHeading = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly IconButton reconnectChat = new() { Name = "RemoteReconnectChat", Icon = "refresh", Label = "Reconnect agent without resending messages" };
    private readonly IconButton resumeChat = new() { Name = "RemoteResumeChat", Icon = "send", Label = "Resume interrupted chat", IsVisible = false };
    private readonly IconButton archiveChat = new() { Name = "RemoteArchiveChat", Icon = "archive", Label = "Archive chat", Margin = new Thickness(8, 0) };
    private readonly IconButton deleteChat = new() { Name = "RemoteDeleteChat", Icon = "delete", Label = "Delete chat" };
    private Grid? chatHeader;
    private bool deleting;
    // The newest state of the open chat: its last poll, or its catalog row until the first poll.
    private JsonNode? chatState;

    private Grid BuildChatHeader(params Control[] actions)
    {
        chatStatus.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("AppMuted"));
        ScheduleEditor.Attach(chatComposer.ScheduleButton, () => chatId is { } open && connection is not null ? ScheduleTarget(open) : null);
        reconnectChat.Click += async (_, _) => await ChatAction("reconnect");
        resumeChat.Click += async (_, _) => await ChatAction("resume");
        archiveChat.Click += async (_, _) =>
        {
            if (chatId is not { } id) return;
            if (busy) await StopChat(id); else await ArchiveChat(id, true);
        };
        deleteChat.Click += (_, _) => ConfirmDelete();
        // Wraps rather than clipping when Resume makes the row wider than a phone.
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var action in actions) buttons.Children.Add(action);
        foreach (var action in new Control[] { reconnectChat, resumeChat, archiveChat, deleteChat }) buttons.Children.Add(action);
        var title = new Grid { ColumnDefinitions = new("22,*"), Children = { chatProviderIcon, chatHeading } };
        Grid.SetColumn(chatHeading, 1);
        chatHeader = new Grid { Name = "RemoteChatHeader", ColumnDefinitions = new("*,Auto"), RowDefinitions = new("Auto,Auto"), Margin = new Thickness(0, 0, 0, 4), IsVisible = false, Children = { title, buttons } };
        // A phone's touch-sized buttons leave the title no room beside them, so they get their own row.
        bool? compact = null;
        void Layout()
        {
            if (compact == CompactOptions) return;
            compact = CompactOptions;
            Grid.SetRow(buttons, compact == true ? 1 : 0); Grid.SetColumn(buttons, compact == true ? 0 : 1); Grid.SetColumnSpan(buttons, compact == true ? 2 : 1);
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
        }
        Layout(); SizeChanged += (_, _) => Layout();
        return chatHeader;
    }

    private bool Flag(string name) => (chatState ?? ChatRow(chatId))?[name]?.GetValue<bool>() == true;
    private JsonNode? ChatRow(string? id) => id is null ? null : chatRows.FirstOrDefault(c => c?["id"]?.GetValue<string>() == id);

    private void UpdateChatHeader()
    {
        var owner = workspaces.SelectedItem as RemoteItem;
        workspaceHeading.Text = owner is null ? host.Name : host.Name + "  /  " + owner.Name;
        if (chatHeader is null) return;
        chatHeader.IsVisible = chatId is not null;
        chatComposer.ScheduleButton.IsVisible = chatId is not null && hostFeatures.Contains(SessionService.SchedulesFeature);
        if (chatId is null) { chatState = null; chatStatus.IsVisible = false; return; }
        var state = chatState ?? ChatRow(chatId);
        var provider = Enum.TryParse<AgentProvider>(state?["provider"]?.GetValue<string>(), out var parsed) && Enum.IsDefined(parsed) ? parsed : (AgentProvider?)null;
        chatHeading.Text = state?["title"]?.GetValue<string>() ?? "";
        chatProviderIcon.Source = provider is { } known ? BrandAssets.Provider(known) : null;
        ToolTip.SetTip(chatProviderIcon, provider is { } named ? AgentProviders.Get(named).Name : null);
        composer.PlaceholderText = provider is { } target ? $"Message {AgentProviders.Get(target).Name}…" : "Message the agent…";
        var busyNow = busy;
        var status = state?["status"]?.GetValue<string>() ?? "";
        chatStatus.Text = status; chatStatus.IsVisible = connection is not null && status.Length > 0;
        reconnectChat.IsEnabled = connection is not null && !preparing;
        resumeChat.IsVisible = Flag("interrupted") && !busyNow;
        var pinned = Flag("pinned") || ChatRow(chatId)?["pinned"]?.GetValue<bool>() == true;
        archiveChat.IsEnabled = connection is not null && (busyNow || !pinned);
        archiveChat.Icon = busyNow ? "stop" : "archive";
        archiveChat.Label = busyNow ? "Stop chat" : "Archive chat";
        deleteChat.IsEnabled = connection is not null && !busyNow && !deleting;
    }

    private async Task ChatAction(string method)
    {
        if (chatId is not { } id) return;
        var result = await Call(new() { ["method"] = method, ["chatId"] = id });
        if (result is JsonObject summary && id == chatId) { chatState = summary; UpdateChatHeader(); }
    }

    // Phones and browsers have no owner window for a dialog, so deletion is confirmed in a flyout.
    private void ConfirmDelete()
    {
        if (chatId is not { } id) return;
        var popup = new Flyout();
        var confirm = new Button { Name = "RemoteConfirmDelete", Content = "Delete" };
        var cancel = new Button { Content = "Cancel" }; cancel.Click += (_, _) => popup.Hide();
        confirm.Click += async (_, _) =>
        {
            popup.Hide();
            if (deleting) return;
            deleting = true; UpdateChatHeader();
            try
            {
                var warning = await DeleteChat(id);
                if (warning is not null) { status.IsVisible = true; status.Text = "Chat deleted. Provider history cleanup: " + warning; }
            }
            catch (Exception error) { status.IsVisible = true; status.Text = "Could not delete chat: " + error.Message; }
            finally { deleting = false; UpdateChatHeader(); }
        };
        popup.Content = new StackPanel { Width = Math.Min(320, Math.Max(220, Bounds.Width - 40)), Spacing = 12, Children =
        {
            new TextBlock { Text = "Delete “" + chatHeading.Text + "”?", FontSize = 16, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = "Chats and attachments will be removed from this app. We will also try to delete provider history, which may also remove child sessions or session worktrees.", TextWrapping = TextWrapping.Wrap },
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, confirm } }
        } };
        popup.ShowAt(deleteChat);
    }
}
