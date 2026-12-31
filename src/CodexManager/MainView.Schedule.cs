using Avalonia.Controls;
using Avalonia.Media;

namespace CodexManager;

public partial class MainView
{
    private void HookWaitsChanged(Chat chat)
    {
        if (!closing && !uiSleeping && ReferenceEquals(current, chat)) { UpdateHookIndicators(); UpdateQueue(); }
    }

    private void UpdateHookIndicators()
    {
        switch (current)
        {
            case { Archived: false, IsRemote: true } remote:
                var session = RemoteSessionOf(remote);
                chatComposer.HookPanel.ShowHooks(remote.RemoteHookWaits, remote.RemoteBackgroundCommands,
                    session is { CanStopBackgroundCommands: true } ? id => session.StopBackgroundCommand(id) : null);
                break;
            case { Archived: false } local:
                chatComposer.HookPanel.ShowHooks(HookWaits.Pending(store, local), BackgroundCommands.Pending(store, local), async id =>
                {
                    remoteSessions.BackgroundCommands.Stop(local.Id, id);
                    await store.FlushAsync();
                });
                break;
            default:
                chatComposer.HookPanel.ShowHooks([]);
                break;
        }
    }

    private Chat? scheduledChat;
    private bool scheduledSendsChanged;
    private string displayedScheduledSends = "";

    private void UpdateScheduledSends()
    {
        if (current is { IsRemote: true } remote && remote.RemoteSchedules is null)
        {
            // A host that does not send whole schedule records only reports them.
            var signature = "indicators\n" + remote.RemoteScheduledSendCount + "\n" + string.Join("\n", remote.RemoteScheduledIndicators.Select(s => s.ToString()));
            if (ReferenceEquals(scheduledChat, remote) && displayedScheduledSends == signature) return;
            scheduledChat = remote; displayedScheduledSends = signature;
            RemoteIndicatorViews.ShowScheduled(chatComposer, remote.RemoteScheduledSendCount, remote.RemoteScheduledIndicators);
            return;
        }
        if (!scheduledSendsChanged && ReferenceEquals(scheduledChat, current) && current is not { IsRemote: true }) return;
        scheduledSendsChanged = false;
        scheduledChat = current;
        var pending = current switch
        {
            { IsRemote: true } paired => paired.RemoteSchedules ?? [],
            { } chat when chatComposer.ScheduleButton.IsVisible => remoteSessions.Schedules.ForChat(chat.Id).ToArray(),
            _ => []
        };
        // Records hold arrays, so their JSON tells whether anything shown changed.
        var shown = current?.Id + "\n" + System.Text.Json.JsonSerializer.Serialize(pending.Select(RemoteChatIndicators.WithoutContents).ToArray(), ScheduledSendJson.Default.ScheduledSendArray)
            + string.Join(",", pending.Where(p => p.RunCheckFailed).Select(p => p.Id));
        if (displayedScheduledSends == shown) return;
        displayedScheduledSends = shown;
        if (current is { } owner) ScheduleEditor.ShowRows(chatComposer, pending, ScheduleTarget(owner), message => StatusText.Text = message);
        else { chatComposer.ScheduledItems.Children.Clear(); chatComposer.ScheduledPanel.IsVisible = false; }
    }

    private void InitializeSchedule()
    {
        remoteSessions.Schedules.Changed += chatId =>
        {
            if (current is not { IsRemote: false } chat || chat.Id != chatId) return;
            scheduledSendsChanged = true;
            if (!closing && !uiSleeping) UpdateScheduledSends();
        };
        remoteSessions.Schedules.Start();
        ScheduleEditor.Attach(chatComposer.ScheduleButton, () => current is { Archived: false } chat && (!chat.IsRemote || RemoteSessionOf(chat)?.CanSchedule == true) ? ScheduleTarget(chat) : null);
    }

    // A local chat schedules on this computer; a remote chat on its host. Unfinished schedules
    // are kept here either way.
    private ScheduleTarget ScheduleTarget(Chat chat)
    {
        // A remote host answers later; by then another chat may be open, whose composer must stay as it is.
        void Scheduled() { chat.Draft = ""; chat.Attachments.Clear(); store.Save(chat); if (IsCurrent()) { Composer.Text = ""; UpdateControls(); } }
        ScheduledSendDraft? Draft() => ScheduledSends.ReadDraft(store.Setting(ScheduledSends.DraftKey(chat.Id)));
        void SaveDraft(ScheduledSendDraft? draft) => store.Setting(ScheduledSends.DraftKey(chat.Id), ScheduledSends.WriteDraft(draft));
        string ComposerText() => Composer.Text ?? "";
        Attachment[] ComposerAttachments() => OutgoingAttachments(chat);
        bool IsCurrent() => current?.Id == chat.Id;
        // The session is looked up per request: a reconnect can replace it while the rows stay.
        RemoteChatSession Session() => RemoteSessionOf(chat) ?? throw new IOException("Reconnect to the computer and try again.");
        if (chat.IsRemote)
            return new(Draft, SaveDraft, ComposerText, ComposerAttachments, Scheduled, IsCurrent,
                (input, schedule) => Session().AddSchedule(input, schedule), (send, text, schedule) => Session().EditSchedule(send.Id, text, schedule),
                async send => { if (await Session().RemoveSchedule(send.Id) is { } error) throw new IOException(error); });
        var schedules = remoteSessions.Schedules;
        return new(Draft, SaveDraft, ComposerText, ComposerAttachments, Scheduled, IsCurrent,
            (input, schedule) => Task.FromResult(schedules.Add(chat.Id, input, schedule) ? null : ScheduleEditor.NoFutureSend),
            (send, text, schedule) => Task.FromResult(schedules.Edit(send.Id, text, schedule) ? null : ScheduleEditor.NoFutureSend),
            send => { schedules.Remove(send.Id); return Task.CompletedTask; });
    }
}
