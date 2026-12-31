using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;

namespace CodexManager;

// A chat on a paired computer, presented to the desktop chat pane through IChatSession. It polls
// the host's "chat" method while the chat is open and keeps an ordinary Chat object (messages,
// status, config, commands, queue) current, so the pane renders it exactly like a local chat.
// Pending permission and question requests are forwarded to the pane's own cards.
public sealed class RemoteChatSession : IChatSession
{
    private readonly RemoteHostClient host;
    private readonly Chat chat;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<string, string> revisions = [];
    private readonly Dictionary<string, CancellationTokenSource> requests = [];
    private JsonNode? state;
    private string configJson = "", queueJson = "", commandsJson = "";
    private bool active, activateNext, polling, disposed, canSteer;
    public event Action? Changed;
    public Func<JsonElement, CancellationToken, Task<JsonObject>>? Permission { get; set; }
    public Func<JsonElement, CancellationToken, Task<JsonObject>>? Elicitation { get; set; }
    public RemoteHostClient Host => host;

    public RemoteChatSession(RemoteHostClient host, Chat chat)
    {
        this.host = host; this.chat = chat;
        timer.Tick += async (_, _) => await Poll();
    }

    // Older hosts do not report session state; fall back to what their summaries imply.
    private bool Flag(string name, bool fallback = false) => state?[name]?.GetValue<bool>() ?? fallback;
    public bool IsLoadingHistory => Flag("loadingHistory");
    public bool IsReconnecting => Flag("reconnecting", chat.Status.StartsWith("Reconnecting", StringComparison.Ordinal));
    public bool IsConfiguring => Flag("configuring");
    public bool IsRecovering => Flag("recovering");
    public bool IsPreparing { get; private set; }
    public bool IsPrompting => Flag("prompting", chat.Busy && !IsPreparing);
    public bool IsConnected => host.Connected && Flag("connected", true);
    public bool SupportsSteering => canSteer;
    public bool IsSteering => false;

    // Polls only while the chat is shown; sidebar summaries cover the rest.
    public void Activate(bool userInitiated)
    {
        if (disposed) return;
        active = true; activateNext |= userInitiated;
        timer.Interval = TimeSpan.FromMilliseconds(250); timer.Start();
        _ = Poll();
    }
    public void Deactivate()
    {
        active = false; timer.Stop();
        foreach (var request in requests.Values) request.Cancel();
        requests.Clear();
    }
    // History was rewritten on the host (edit, fork, checkpoint); reload the window.
    public void ResetMessages()
    {
        revisions.Clear(); chat.Messages.Clear();
        if (active) _ = Poll();
    }
    public Task<JsonNode?> Call(JsonObject request)
    {
        request["chatId"] = chat.RemoteId;
        return host.Call(request);
    }
    private async Task<JsonNode> Required(JsonObject request, string failure)
    {
        var result = await Call(request) ?? throw new IOException(host.LastError ?? failure);
        if (result is JsonObject summary && summary["id"] is not null) ApplySummary(summary);
        Changed?.Invoke();
        return result;
    }
    private async Task Poll()
    {
        if (polling || !active || disposed) return;
        polling = true;
        try
        {
            var known = new JsonObject();
            foreach (var message in chat.Messages.TakeLast(Chat.HistoryPageSize)) if (revisions.TryGetValue(message.Id, out var revision)) known[message.Id] = revision;
            var result = await Call(new() { ["method"] = "chat", ["activate"] = activateNext, ["knownMessages"] = known });
            if (result is null || !active || disposed) return;
            activateNext = false;
            ApplySummary(result);
            state = result["session"];
            canSteer = result["canSteer"]?.GetValue<bool>() == true;
            IsPreparing = result["preparing"]?.GetValue<bool>() ?? (chat.Busy && chat.Status is { } status
                && (status.StartsWith("Loading", StringComparison.Ordinal) || status.StartsWith("Connecting", StringComparison.Ordinal) || status.StartsWith("Reconnecting", StringComparison.Ordinal)));
            timer.Interval = TimeSpan.FromMilliseconds(chat.Busy || IsPreparing ? 250 : 2000);
            ApplyCommands(result); ApplyConfig(result); ApplyQueue(result);
            ApplyMessages(result["messages"]!.AsArray());
            ApplyRequests(result);
            chat.HistoryLoaded = true;
            Changed?.Invoke();
        }
        catch (Exception error) { AppDiagnostics.Record("Remote chat refresh", error); }
        finally { polling = false; }
    }
    private void ApplySummary(JsonNode summary) => ApplySummary(chat, summary);
    // Also applied from the host catalog for chats that are not open.
    public static void ApplySummary(Chat chat, JsonNode summary)
    {
        chat.SessionId = summary["sessionId"]?.GetValue<string>();
        if (summary["title"]?.GetValue<string>() is { } title) chat.Title = title;
        if (summary["status"]?.GetValue<string>() is { } status) chat.Status = status;
        if (summary["busy"] is { } busy) chat.Busy = busy.GetValue<bool>();
        chat.NeedsPermission = summary["needsPermission"]?.GetValue<bool>() == true;
        chat.HasUnreadCompletion = summary["unread"]?.GetValue<bool>() == true;
        if (summary["archived"] is { } archived) chat.Archived = archived.GetValue<bool>();
        if (DateTimeOffset.TryParse(summary["updated"]?.GetValue<string>(), out var updated)) chat.Updated = updated;
        if ((summary["session"]?["needsLogin"] ?? summary["needsLogin"]) is { } needsLogin) chat.NeedsLogin = needsLogin.GetValue<bool>();
        // The host reports its cost and token labels so a paired device shows the same usage line.
        chat.CostLabel = summary["cost"]?.GetValue<string>() ?? "";
        chat.ContextLabel = summary["context"]?.GetValue<string>() ?? "";
        RemoteChatIndicators.Apply(chat, summary);
        // The host owns the interrupted request; a marker lets the pane offer Resume.
        chat.InterruptedInput = summary["interrupted"]?.GetValue<bool>() == true ? chat.InterruptedInput ?? new PendingInput("", []) : null;
    }
    private void ApplyCommands(JsonNode result)
    {
        var json = (result["commandOptions"] ?? result["commands"])?.ToJsonString() ?? "";
        if (json == commandsJson) return;
        commandsJson = json;
        chat.Commands = SlashCommand.ReadRemote(result);
    }
    private void ApplyConfig(JsonNode result)
    {
        var json = result["config"]?.ToJsonString() ?? "[]";
        if (json == configJson) return;
        configJson = json;
        chat.ConfigOptions = SessionConfig.ReadRemote(result);
        chat.ConfigVersion++;
    }
    // The host's recently used models for this chat's provider, for the model picker.
    public string[] RecentModels => lastRecentModels;
    private string[] lastRecentModels = [];
    private void ApplyQueue(JsonNode result)
    {
        lastRecentModels = result["recentModels"]?.AsArray().Select(v => v!.GetValue<string>()).ToArray() ?? [];
        var json = result["queue"]?.ToJsonString() ?? "[]";
        if (json == queueJson) return;
        queueJson = json;
        chat.QueuedInputs.Clear();
        foreach (var input in RemoteQueue.Read(result)) chat.QueuedInputs.Add(input);
    }
    private Message ReadMessage(JsonNode row) => RemoteTranscript.Read(row, chat.Provider);
    private void ApplyMessages(JsonArray rows)
    {
        RemoteTranscript.Apply(rows, chat.Messages, revisions, chat.Provider);
        chat.NextSequence = chat.Messages.Count == 0 ? 0 : chat.Messages[^1].Sequence + 1;
    }
    private void ApplyRequests(JsonNode result)
    {
        var current = new HashSet<string>();
        foreach (var permission in result["permissions"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var id = permission["id"]!.GetValue<string>(); current.Add(id);
            if (requests.ContainsKey(id) || Permission is not { } ask) continue;
            var cancellation = requests[id] = new CancellationTokenSource();
            _ = Answer(id, permission, cancellation.Token, async request =>
            {
                var answer = await ask(request, cancellation.Token);
                if (answer["outcome"]?["optionId"]?.GetValue<string>() is not { } option) return true;
                return await Call(new() { ["method"] = "approve", ["permissionId"] = id, ["optionId"] = option }) is not null;
            });
        }
        foreach (var question in result["elicitations"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var id = question["id"]!.GetValue<string>(); current.Add(id);
            if (requests.ContainsKey(id) || Elicitation is not { } ask) continue;
            var cancellation = requests[id] = new CancellationTokenSource();
            _ = Answer(id, question, cancellation.Token, async request =>
            {
                var answer = await ask(request, cancellation.Token);
                return await Call(new() { ["method"] = "elicitation/respond", ["elicitationId"] = id, ["response"] = answer }) is not null;
            });
        }
        foreach (var resolved in requests.Keys.Except(current).ToArray()) { requests[resolved].Cancel(); requests.Remove(resolved); }
    }
    private async Task Answer(string id, JsonObject request, CancellationToken token, Func<JsonElement, Task<bool>> respond)
    {
        try
        {
            using var parsed = JsonDocument.Parse(request.ToJsonString());
            // A failed reply is shown again on the next poll so it can be retried.
            if (!await respond(parsed.RootElement.Clone()) && !token.IsCancellationRequested) requests.Remove(id);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { AppDiagnostics.Record("Remote chat request", error); if (!token.IsCancellationRequested) requests.Remove(id); }
    }

    public async Task Send(string text, Attachment[] attachments, bool autoResume = false)
    {
        activateNext = false;
        try { await Required(new() { ["method"] = "send", ["text"] = text, ["attachments"] = JsonSerializer.SerializeToNode(attachments, StoreJsonContext.Default.AttachmentArray) }, "Could not send. Reconnect and try again."); }
        catch (IOException error) { Recover(new(text, attachments), error.Message); }
        if (active) _ = Poll();
    }
    // The pane clears its composer before sending; put an undelivered message back.
    private void Recover(PendingInput input, string reason)
    {
        chat.RecoverInput(input); chat.Status = "Not sent: " + reason; Changed?.Invoke();
    }
    public void Queue(PendingInput input) => _ = QueueCore(input);
    private async Task QueueCore(PendingInput input)
    {
        try { await Required(new() { ["method"] = "queue", ["text"] = input.Text, ["attachments"] = JsonSerializer.SerializeToNode(input.Attachments, StoreJsonContext.Default.AttachmentArray) }, "Could not queue the message."); }
        catch (IOException error) { Recover(input, error.Message); }
        if (active) _ = Poll();
    }
    public void RemoveQueued(PendingInput input) => _ = Try(new() { ["method"] = "queue/remove", ["queueId"] = input.Id });
    public async Task EditQueued(PendingInput input, string text) => await Try(new() { ["method"] = "queue/edit", ["queueId"] = input.Id, ["text"] = text });
    // Reads a queued message whole, with its attachments, to edit it in the composer; the caller
    // removes it once it is there. Hosts without this edit only the text in place.
    public bool CanReadQueued => host.Features.Contains(SessionService.QueueReadFeature);
    public bool CanChangeGitHub => host.Features.Contains(SessionService.GitHubFeature);
    public async Task<PendingInput> ReadQueued(PendingInput input) =>
        RemoteQueue.Recovered(await Call(new() { ["method"] = "queue/read", ["queueId"] = input.Id }) ?? throw new IOException(host.LastError ?? "The host did not respond."));
    public bool CanSchedule => host.Features.Contains(SessionService.SchedulesFeature);
    // Scheduled sends live on the host; these return the reason a change was refused, or null.
    internal Task<string?> AddSchedule(PendingInput input, SendSchedule schedule) => Scheduling(new() { ["method"] = "schedule/add", ["text"] = input.Text,
        ["attachments"] = JsonSerializer.SerializeToNode(input.Attachments, StoreJsonContext.Default.AttachmentArray), ["schedule"] = schedule.ToWire() });
    internal Task<string?> EditSchedule(string id, string text, SendSchedule schedule) => Scheduling(new() { ["method"] = "schedule/edit", ["scheduleId"] = id, ["text"] = text,
        ["schedule"] = schedule.ToWire() });
    public Task<string?> RemoveSchedule(string id) => Scheduling(new() { ["method"] = "schedule/remove", ["scheduleId"] = id });
    private async Task<string?> Scheduling(JsonObject request)
    {
        try { await Required(request, "The host did not respond."); return null; }
        catch (IOException error) { return error.Message; }
    }
    // Editors stay open with what was typed when the host does not accept a change.
    public Task<bool> SetMergePrompt(string url, string? prompt) => Accepted(new() { ["method"] = "pullRequest/mergePrompt", ["url"] = url, ["prompt"] = prompt ?? "" });
    public Task<bool> DismissPullRequest(string url) => Accepted(new() { ["method"] = "pullRequest/dismiss", ["url"] = url });
    public Task<bool> HideIssue(string url) => Accepted(new() { ["method"] = "issue/dismiss", ["url"] = url });
    public bool CanStopBackgroundCommands => host.Features.Contains(BackgroundCommand.Feature);
    public Task<bool> StopBackgroundCommand(string id) => Accepted(new() { ["method"] = "job/stop", ["jobId"] = id });
    private async Task<bool> Accepted(JsonObject request)
    {
        try { await Required(request, "The host did not respond."); return true; }
        catch (IOException error) { chat.Status = error.Message; Changed?.Invoke(); return false; }
    }
    public async Task<bool> Steer(PendingInput input)
    {
        if (chat.QueuedInputs.Any(q => q.Id == input.Id))
            return await Call(new() { ["method"] = "queue/steer", ["queueId"] = input.Id }) is not null;
        var result = await Call(new() { ["method"] = "steer", ["text"] = input.Text, ["attachments"] = JsonSerializer.SerializeToNode(input.Attachments, StoreJsonContext.Default.AttachmentArray) });
        return result?.GetValueKind() == JsonValueKind.True;
    }
    public Task SendQueuedNow(PendingInput input, bool waitForCompletion = true) => Try(new() { ["method"] = "queue/send", ["queueId"] = input.Id });
    public Task AdvanceQueued(bool interrupt = false) => Try(new() { ["method"] = interrupt ? "queue/interrupt" : "queue/advance" });
    public Task Stop() => Try(new() { ["method"] = "stop" });
    public Task StopAsyncTask(string taskId) => Try(new() { ["method"] = "task/stop", ["taskId"] = taskId });
    public Task SetConfig(SessionConfig config, string value) => Try(new() { ["method"] = "config", ["configId"] = config.Id, ["value"] = value });
    public Task Reconnect(bool automatic = false) => Try(new() { ["method"] = "reconnect" });
    public Task LoadHistory() { activateNext = true; return Poll(); }
    public Task Resume() => Try(new() { ["method"] = "resume" });
    public Task MarkRead() => Try(new() { ["method"] = "read" });
    private async Task Try(JsonObject request)
    {
        try { await Required(request, "The host did not respond."); }
        catch (IOException error) { chat.Status = error.Message; Changed?.Invoke(); }
        if (active) _ = Poll();
    }

    public async Task<Message[]> ReadPage(int sequence, bool newer)
    {
        var result = await Call(new() { ["method"] = "chat", ["activate"] = false, [newer ? "after" : "before"] = sequence })
            ?? throw new IOException(host.LastError ?? "Could not load history. Reconnect and try again.");
        return result["messages"]!.AsArray().Where(r => r?["text"] is not null).Select(r => ReadMessage(r!)).ToArray();
    }
    // Hosts from before outlines simply return none; the transcript then spans what is loaded.
    public async Task<TranscriptOutline?> ReadOutline()
    {
        try { return TranscriptOutline.FromJson(chat.Id, await Call(new() { ["method"] = "chat/outline" })); }
        catch (Exception error) when (error is IOException or RemoteOperationException) { return null; }
    }
    public async Task<ChatSearchHit[]> Search(string query)
    {
        var result = await Call(new() { ["method"] = "chat/search", ["query"] = query }) ?? throw new IOException(host.LastError ?? "Search is unavailable. Reconnect and try again.");
        return result.AsArray().Select(h => new ChatSearchHit(h!["id"]!.GetValue<string>(), h["sequence"]!.GetValue<int>(), h["preview"]?.GetValue<string>() ?? "")).ToArray();
    }
    public Task<(string Plain, string Html)> Export() => RemoteTranscript.Export(Call, CancellationToken.None);

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true; Deactivate(); Changed = null; Permission = null; Elicitation = null;
        return ValueTask.CompletedTask;
    }
}
