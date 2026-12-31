using System.Text.Json.Nodes;
using Avalonia.Controls;

namespace CodexManager;

// Pull requests, issues, hooks, scheduled sends and queued messages, with the same rows and
// actions as the desktop chat pane. Changes are made on the host, which owns these records.
public sealed partial class RemoteView
{
    private readonly StackPanel pullRequestRows = new() { Name = "RemotePullRequestPane", Spacing = 2 };
    private readonly StackPanel issueRows = new() { Name = "RemoteIssuePane", Spacing = 2 };
    private ScrollViewer? pullRequestScroll, issueScroll;
    private string? indicatorSnapshot, gitHubSnapshot;
    private JsonNode? indicatorSummary;
    // Requests this host supports beyond the original protocol (SessionService.Features).
    private IReadOnlySet<string> hostFeatures = new HashSet<string>();
    internal void RefreshIssueVisibility() => UpdateIndicators(indicatorSummary);

    private void UpdateIndicators(JsonNode? summary)
    {
        indicatorSummary = summary;
        var hideIssues = preferences?.Setting(MainView.HideIssuesKey) == "1";
        var snapshot = summary is null ? null : string.Join("\n", new[] { "hookWaits", "backgroundCommands", "scheduled", "scheduledSends", "schedules", "scheduleChecksFailed" }.Select(key => summary[key]?.ToJsonString())) + "\n" + hostFeatures.Contains(BackgroundCommand.Feature);
        // Rebuilt only when they change, so an open merge prompt editor is not closed by other updates.
        var gitHub = summary is null ? null : hideIssues + "\n" + hostFeatures.Contains(SessionService.GitHubFeature) + "\n" + string.Join("\n", new[] { "pullRequests", "issues", "pullRequestWaits" }.Select(key => summary[key]?.ToJsonString()));
        if (gitHub != gitHubSnapshot)
        {
            gitHubSnapshot = gitHub;
            var actions = GitHubActions();
            ChatGitHubPanes.ShowPullRequests(pullRequestRows, summary is null ? [] : RemoteChatIndicators.Waits(summary), summary is null ? [] : RemoteChatIndicators.PullRequests(summary), actions);
            ChatGitHubPanes.ShowIssues(issueRows, summary is null || hideIssues ? [] : RemoteChatIndicators.Issues(summary), actions);
            if (pullRequestScroll is not null) pullRequestScroll.IsVisible = pullRequestRows.Children.Count > 0;
            if (issueScroll is not null) issueScroll.IsVisible = issueRows.Children.Count > 0;
        }
        if (snapshot == indicatorSnapshot) return;
        indicatorSnapshot = snapshot;
        chatComposer.HookPanel.ShowHooks(summary is null ? [] : RemoteChatIndicators.Hooks(summary), summary is null ? [] : RemoteChatIndicators.Commands(summary),
            hostFeatures.Contains(BackgroundCommand.Feature) ? StopBackgroundCommand : null);
        if (summary is not null && RemoteChatIndicators.Schedules(summary) is { } schedules && chatId is { } id)
            ScheduleEditor.ShowRows(chatComposer, schedules, ScheduleTarget(id), Failed);
        else RemoteIndicatorViews.ShowScheduled(chatComposer, summary is null ? 0 : RemoteChatIndicators.ScheduledCount(summary),
            summary is null ? [] : RemoteChatIndicators.Scheduled(summary));
    }
    private void Failed(string message) { status.IsVisible = true; status.Text = message; }

    // Scheduled sends live on the host; unfinished schedules are kept on this device.
    private ScheduleTarget ScheduleTarget(string id)
    {
        var key = ScheduledSends.DraftKey("remote:" + host.Address + ":" + host.Port + ":" + id);
        async Task<string?> Scheduling(JsonObject request)
        {
            string? error = null;
            request["chatId"] = id;
            var result = await Call(request, quiet: true, failed: message => error = message);
            if (result is null) return error ?? "Reconnect and try again.";
            if (id == chatId) { indicatorSnapshot = null; UpdateIndicators(result); timer.Interval = TimeSpan.FromMilliseconds(250); }
            return null;
        }
        JsonNode? Schedule(SendSchedule schedule) => schedule.ToWire();
        return new(
            () => ScheduledSends.ReadDraft(OperatingSystem.IsBrowser() ? BrowserPlatform.Read(key) : preferences?.Setting(key)),
            draft => { var value = ScheduledSends.WriteDraft(draft); if (OperatingSystem.IsBrowser()) BrowserPlatform.Write(key, value); else preferences?.Setting(key, value); },
            () => chatId == id ? composer.Text ?? "" : "",
            () => chatId == id ? attachments.Select(AttachmentFiles.WithSavedEdits).ToArray() : [],
            () => { if (chatId != id) return; composer.Text = ""; attachments.Clear(); RefreshAttachments(); },
            () => chatId == id,
            (input, schedule) => Scheduling(new() { ["method"] = "schedule/add", ["text"] = input.Text,
                ["attachments"] = System.Text.Json.JsonSerializer.SerializeToNode(input.Attachments, StoreJsonContext.Default.AttachmentArray), ["schedule"] = Schedule(schedule) }),
            (send, text, schedule) => Scheduling(new() { ["method"] = "schedule/edit", ["scheduleId"] = send.Id, ["text"] = text, ["schedule"] = Schedule(schedule) }),
            async send => { if (await Scheduling(new() { ["method"] = "schedule/remove", ["scheduleId"] = send.Id }) is { } error) throw new IOException(error); });
    }

    private ChatGitHubActions GitHubActions()
    {
        async Task Open(Uri uri) { if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(uri); }
        if (!hostFeatures.Contains(SessionService.GitHubFeature)) return new(Open);
        return new(Open,
            (request, anchor) => ChatGitHubPanes.EditMergePrompt(null, anchor, request, prompt => GitHubAction("pullRequest/mergePrompt", request.Url, prompt ?? "")),
            request => GitHubAction("pullRequest/dismiss", request.Url),
            issue => GitHubAction("issue/dismiss", issue.Url));
    }

    // The host replies with the chat's summary; its GitHub rows replace the shown ones at once.
    private async Task StopBackgroundCommand(string job)
    {
        if (chatId is not { } id) return;
        if (await Call(new JsonObject { ["method"] = "job/stop", ["chatId"] = id, ["jobId"] = job }) is JsonObject summary && id == chatId && indicatorSummary?.DeepClone() is JsonObject updated)
        {
            updated["backgroundCommands"] = summary["backgroundCommands"]?.DeepClone();
            UpdateIndicators(updated);
        }
    }

    private async Task<bool> GitHubAction(string method, string url, string? prompt = null)
    {
        if (chatId is not { } id) return false;
        var request = new JsonObject { ["method"] = method, ["chatId"] = id, ["url"] = url };
        if (prompt is not null) request["prompt"] = prompt;
        if (await Call(request) is not JsonObject summary) return false;
        if (id != chatId || indicatorSummary?.DeepClone() is not JsonObject updated) return true;
        foreach (var key in new[] { "pullRequests", "issues", "pullRequestWaits" }) updated[key] = summary[key]?.DeepClone();
        UpdateIndicators(updated);
        return true;
    }

    private void UpdateRemoteQueue(JsonNode result)
    {
        var supported = result["canSteer"]?.GetValue<bool>() == true;
        var json = result["queue"]?.ToJsonString() ?? "[]";
        if (json == queueJson && supported == canSteer) return;
        queueJson = json; canSteer = supported; queuedMessages.Children.Clear();
        var chat = chatId;
        foreach (var input in RemoteQueue.Read(result))
        {
            Task Queue(string method) => Call(new() { ["method"] = method, ["chatId"] = chat, ["queueId"] = input.Id });
            queuedMessages.Children.Add(QueuedMessageRows.Row(input, supported, new(
                () => Queue("queue/remove"), anchor => EditQueued(chat, input, anchor), () => Queue("queue/steer"), () => Queue("queue/send")), "RemoteSteerQueued"));
        }
    }

    // Editing puts the message, with its attachments, in the composer and then takes it off the
    // host's queue, so a lost reply leaves it queued rather than gone. Older hosts edit the text in place.
    private async Task EditQueued(string? chat, PendingInput input, Control anchor)
    {
        if (chat is null) return;
        if (!hostFeatures.Contains(SessionService.QueueReadFeature))
        {
            QueuedMessageRows.EditInPlace(anchor, input.Text, text => Call(new() { ["method"] = "queue/edit", ["chatId"] = chat, ["queueId"] = input.Id, ["text"] = text }));
            return;
        }
        if (await Call(new() { ["method"] = "queue/read", ["chatId"] = chat, ["queueId"] = input.Id }) is not { } result) return;
        var recovered = RemoteQueue.Recovered(result);
        var target = chatId == chat ? attachments : draftAttachments.GetValueOrDefault(chat) ?? (draftAttachments[chat] = []);
        foreach (var attachment in recovered.Attachments) if (!target.Contains(attachment)) target.Add(attachment);
        if (chatId == chat)
        {
            composer.Text = Chat.RecoveredDraft(composer.Text ?? "", recovered.Text);
            composer.CaretIndex = composer.Text.Length; composer.Focus();
            RefreshAttachments();
        }
        else WriteDraft(chat, Chat.RecoveredDraft(ReadDraft(chat), recovered.Text));
        timer.Interval = TimeSpan.FromMilliseconds(250);
        await Call(new() { ["method"] = "queue/remove", ["chatId"] = chat, ["queueId"] = input.Id });
    }
}
