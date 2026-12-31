using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexManager;

public sealed class SessionService(Store store, IList<Workspace> workspaces, IList<Chat> chats, Func<Chat, Workspace, ChatRuntime> runtime) : IDisposable
{
    private readonly RemoteTerminals terminals = new(store, workspaces);
    private sealed record MessageSnapshot(int ContentRevision, string Revision);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Message, MessageSnapshot> messageSnapshots = new();
    private JsonNode MessageRow(Message message, JsonObject? known)
    {
        if (!messageSnapshots.TryGetValue(message, out var snapshot) || snapshot.ContentRevision != message.Revision)
        {
            snapshot = new(message.Revision, Guid.NewGuid().ToString("N"));
            messageSnapshots.Remove(message); messageSnapshots.Add(message, snapshot);
        }
        var row = new JsonObject { ["id"] = message.Id, ["revision"] = snapshot.Revision };
        if (known?[message.Id]?.GetValue<string>() == snapshot.Revision) return row;
        row["sequence"] = message.Sequence; row["role"] = message.Role; row["text"] = message.Text;
        row["timestamp"] = message.Timestamp?.ToString("O");
        if (message.Automated) row["automated"] = true;
        row["asyncTask"] = message.AsyncTask?.ToJson();
        row["subagent"] = message.Subagent is null ? null : JsonSerializer.SerializeToNode(message.Subagent, StoreJsonContext.Default.SubagentInfo);
        row["attachments"] = JsonSerializer.SerializeToNode(message.Attachments.ToArray(), StoreJsonContext.Default.AttachmentArray);
        return row;
    }
    internal ScheduledSends Schedules { get; } = new(store, workspaces, chats, runtime);

    public void Dispose()
    {
        Schedules.Dispose();
        terminals.Dispose();
    }
    public event Action? Changed;
    public Func<Chat, Workspace, Task<string?>>? DeleteChat { get; set; }
    public Func<Workspace, Task>? CloseWorkspace { get; set; }
    public Func<Workspace, string, Task>? RenameWorkspace { get; set; }
    private readonly Dictionary<string, (JsonObject Request, TaskCompletionSource<JsonObject> Completion)> permissions = [];
    private readonly Dictionary<string, (JsonObject Request, TaskCompletionSource<JsonObject> Completion)> elicitations = [];
    public string RegisterPermission(Chat chat, JsonElement request, TaskCompletionSource<JsonObject> completion)
    {
        var id = Guid.NewGuid().ToString("N");
        var value = JsonNode.Parse(request.GetRawText())!.AsObject(); value["chatId"] = chat.Id; value["chatTitle"] = chat.Title; value["id"] = id;
        permissions[id] = (value, completion); return id;
    }
    public void ForgetPermission(string id) => permissions.Remove(id);
    public string RegisterElicitation(Chat chat, JsonElement request, TaskCompletionSource<JsonObject> completion)
    {
        var id = Guid.NewGuid().ToString("N");
        var value = JsonNode.Parse(request.GetRawText())!.AsObject(); value["chatId"] = chat.Id; value["chatTitle"] = chat.Title; value["id"] = id;
        elicitations[id] = (value, completion); return id;
    }
    public void ForgetElicitation(string id) => elicitations.Remove(id);
    public async Task<JsonObject> Elicit(Chat chat, JsonElement request, CancellationToken token)
    {
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = RegisterElicitation(chat, request, completion);
        using var cancel = token.Register(() => completion.TrySetResult(ElicitationForm.Cancel()));
        try { return await completion.Task; } finally { elicitations.Remove(id); }
    }
    public async Task<JsonObject> Permission(Chat chat, JsonElement request, CancellationToken token)
    {
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = RegisterPermission(chat, request, completion);
        using var cancel = token.Register(() => completion.TrySetResult(RpcJson.Permission()));
        try { return await completion.Task; } finally { permissions.Remove(id); }
    }
    internal PullRequestWaits PullRequestWaits { get; } = new(store, workspaces, chats, runtime);

    internal HookWaits Hooks { get; } = new(store, workspaces, chats, runtime);

    internal BackgroundCommands BackgroundCommands { get; } = new(store, workspaces, chats, runtime);

    public async Task<JsonNode?> HandleLocal(JsonObject request)
    {
        var method = request["method"]?.GetValue<string>();
        if (method is "job/start" or "job/stop" && request["chatId"] is not null)
        {
            var job = method == "job/start"
                ? BackgroundCommands.Start(Text("chatId"), Text("shell"), Text("command"), request["name"]?.GetValue<string>(), Text("cwd"), request["environment"] as JsonObject)
                : BackgroundCommands.Stop(Text("chatId"), Text("jobId"));
            await store.FlushAsync();
            return job;
        }
        if (method is not ("pr/wait" or "run/wait" or "hook/wait" or "hook/signal")) return await Handle(request);
        string Text(string key) => request[key]?.GetValue<string>() ?? "";
        var cancel = request["cancel"]?.GetValue<bool>() == true;
        JsonObject result;
        if (method == "hook/signal") return await Hooks.Signal(Text("hook"));
        if (method == "hook/wait") result = Hooks.Set(Text("chatId"), Text("hook"), cancel);
        else if (method == "pr/wait") result = PullRequestWaits.Set(Text("chatId"), Text("repository"), Text("number"), cancel);
        else
        {
            var run = await Schedules.SetRunWait(Text("chatId"), Text("url"), Text("runId"), cancel);
            result = new() { ["url"] = run.Url, ["waiting"] = !cancel };
        }
        await store.FlushAsync();
        return result;
    }

    public async Task<JsonNode?> Handle(JsonObject request)
    {
        var method = request["method"]?.GetValue<string>() ?? "";
        var result = await HandleCore(request);
        if (method is not ("archive" or "rename" or "pin" or "pullRequest/dismiss" or "pullRequest/mergePrompt" or "issue/dismiss" or "schedule/add" or "schedule/edit" or "schedule/remove" or "job/stop") && result is JsonObject summary && summary["id"] is JsonValue id && chats.FirstOrDefault(c => c.Id == id.GetValue<string>()) is { Archived: false } chat)
            summary["preparing"] = runtime(chat, workspaces.Single(w => w.Id == chat.WorkspaceId)).IsPreparing;
        // A successful mutation reply must survive an immediate host restart.
        if (method is not ("list" or "chat") && !method.StartsWith("terminal/", StringComparison.Ordinal)) await store.FlushAsync();
        return result;
    }
    private async Task<JsonNode?> HandleCore(JsonObject request)
    {
        string Text(string key) => request[key]?.GetValue<string>() ?? "";
        var method = Text("method");
        if (method.StartsWith("hook/", StringComparison.Ordinal)) throw new IOException("Hooks require the local CLI.");
        if (method.StartsWith("terminal/", StringComparison.Ordinal)) return await terminals.Handle(request);
        if (method == "locations") return new JsonObject { ["distros"] = new JsonArray((await Hosts.Distros()).Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()) };
        if (method == "directory/create")
            return new JsonObject { ["path"] = await Hosts.CreateDirectory(string.IsNullOrWhiteSpace(Text("distro")) ? null : Text("distro"), Text("path"), Text("name")) };
        if (method == "directories")
        {
            var distro = string.IsNullOrWhiteSpace(Text("distro")) ? null : Text("distro");
            var path = Text("path");
            if (path.Length == 0) path = distro is null ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : (await Hosts.Capture(Hosts.Info("wsl.exe", "-d", distro, "--exec", "sh", "-c", "printf '%s' \"$HOME\""))).Trim();
            var directories = await Hosts.Directories(distro, path);
            var parent = distro is null ? Directory.GetParent(path)?.FullName ?? path : path.TrimEnd('/').LastIndexOf('/') is > 0 and var i ? path[..i] : "/";
            return new JsonObject { ["path"] = path, ["parent"] = parent, ["directories"] = new JsonArray(directories.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()) };
        }
        if (method == "list")
        {
            var orderedWorkspaces = SidebarOrder.Apply(store, "workspaces", workspaces.Where(w => store.Setting("closed:" + w.Id) != "1"), w => w.Id);
            var orderedChats = orderedWorkspaces.SelectMany(w =>
                SidebarOrder.Apply(store, "chats:" + w.Id, chats.Where(c => c.WorkspaceId == w.Id), c => c.Id).Where(c => !c.Archived).OrderByDescending(c => c.Pinned)
                    .Concat(chats.Where(c => c.WorkspaceId == w.Id && c.Archived).OrderByDescending(c => c.Updated).ThenBy(c => c.Id))).ToArray();
            // Paired devices show the same cost and token labels as this computer, including after a restart.
            foreach (var known in orderedChats) ChatUsage.Load(store, known);
            return new JsonObject
            {
                ["providers"] = new JsonArray(AgentProviders.Enabled(store).Select(p => (JsonNode)JsonValue.Create(p.Provider.ToString())!).ToArray()),
                ["permissions"] = new JsonArray(permissions.Values.Select(p => (JsonNode)p.Request.DeepClone()).ToArray()),
                ["elicitations"] = new JsonArray(elicitations.Values.Select(p => (JsonNode)p.Request.DeepClone()).ToArray()),
                ["features"] = new JsonArray(Features.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
                ["platform"] = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "apple" : "linux",
                ["workspaces"] = new JsonArray(orderedWorkspaces.Select(w => (JsonNode)new JsonObject { ["id"] = w.Id, ["name"] = w.Name, ["path"] = w.Path, ["distro"] = w.Distro }).ToArray()),
                ["chats"] = new JsonArray(orderedChats.Select(c => (JsonNode)Summary(c)).ToArray())
            };
        }
        if (method == "workspace")
        {
            var path = Text("path"); var distro = Text("distro");
            if (string.IsNullOrWhiteSpace(path)) throw new IOException("Enter a workspace path on the host.");
            var workspace = new Workspace(Guid.NewGuid().ToString("N"), string.IsNullOrWhiteSpace(Text("name")) ? Workspace.DefaultName(path) : Text("name").Trim(), path, string.IsNullOrWhiteSpace(distro) ? null : distro);
            await Hosts.Validate(workspace);
            var existing = workspaces.FirstOrDefault(w => w.Path == path && w.Distro == workspace.Distro);
            if (existing is not null) { store.Setting("closed:" + existing.Id, "0"); Changed?.Invoke(); return JsonValue.Create(existing.Id); }
            workspaces.Add(workspace); store.Save(workspace); Changed?.Invoke(); return JsonValue.Create(workspace.Id);
        }
        if (method == "workspace/close")
        {
            var owner = workspaces.Single(w => w.Id == Text("workspaceId"));
            if (CloseWorkspace is { } close) await close(owner);
            else store.Setting("closed:" + owner.Id, "1");
            Changed?.Invoke(); return JsonValue.Create(true);
        }
        if (method == "workspace/rename")
        {
            var name = Text("name").Trim();
            if (name.Length is 0 or > 250) throw new IOException("Enter a workspace name with at most 250 characters.");
            var owner = workspaces.Single(w => w.Id == Text("workspaceId"));
            if (RenameWorkspace is { } rename) await rename(owner, name);
            else
            {
                var updated = owner with { Name = name };
                workspaces[workspaces.IndexOf(owner)] = updated; store.Save(updated);
            }
            Changed?.Invoke(); return JsonValue.Create(true);
        }
        if (method == "reorder")
        {
            var scope = Text("scope"); var source = Text("source"); var target = Text("target");
            if (scope == "workspaces")
            {
                if (!workspaces.Any(w => w.Id == source) || !workspaces.Any(w => w.Id == target)) throw new IOException("Unknown workspace.");
            }
            else if (scope.StartsWith("chats:", StringComparison.Ordinal) && workspaces.Any(w => scope == "chats:" + w.Id))
            {
                var ownerId = scope[6..];
                if (!chats.Any(c => c.Id == source && c.WorkspaceId == ownerId && !c.Archived) ||
                    !chats.Any(c => c.Id == target && c.WorkspaceId == ownerId && !c.Archived)) throw new IOException("Unknown chat.");
            }
            else throw new IOException("Unknown sidebar order.");
            SidebarOrder.Move(store, scope, source, target, request["after"]?.GetValue<bool>() == true);
            Changed?.Invoke(); return JsonValue.Create(true);
        }
        if (method == "create")
        {
            var owner = workspaces.Single(w => w.Id == Text("workspaceId"));
            if (!Enum.TryParse<AgentProvider>(Text("provider"), out var provider) || !Enum.IsDefined(provider)) throw new IOException("Unknown provider.");
            if (!AgentProviders.IsEnabled(store, provider)) throw new IOException("Enable this provider in Settings > Agents on the host.");
            var created = new Chat { WorkspaceId = owner.Id, Provider = provider, RetainHistory = false }; chats.Add(created); store.Save(created); Changed?.Invoke(); return Summary(created);
        }
        if (method == "import")
        {
            var owner = workspaces.Single(w => w.Id == Text("workspaceId"));
            var provider = Enum.Parse<AgentProvider>(Text("provider"));
            if (!AgentProviders.IsEnabled(store, provider)) throw new IOException("Enable this provider in Settings > Agents on the host.");
            var found = await ChatHistory.Discover(owner, AgentProviders.LaunchCommand(store, owner, provider), provider: provider);
            foreach (var imported in found.Where(c => !chats.Any(saved => saved.WorkspaceId == owner.Id && saved.Provider == provider && saved.SessionId == c.SessionId) && store.Setting(AgentProviders.HiddenHistoryKey(c)) != "1"))
            { chats.Add(imported); store.Save(imported); }
            Changed?.Invoke(); return JsonValue.Create(found.Count);
        }
        if (method == "approve")
        {
            if (!permissions.TryGetValue(Text("permissionId"), out var pending)) throw new IOException("This approval is no longer pending.");
            var option = Text("optionId");
            if (!pending.Request["options"]!.AsArray().Any(o => o?["optionId"]?.GetValue<string>() == option)) throw new IOException("Unknown approval option.");
            pending.Completion.TrySetResult(RpcJson.Permission(option)); return JsonValue.Create(true);
        }
        if (method == "elicitation/respond")
        {
            if (!elicitations.TryGetValue(Text("elicitationId"), out var pending)) throw new IOException("This question is no longer pending.");
            var answer = request["response"] as JsonObject ?? throw new IOException("A response is required.");
            var action = answer["action"]?.GetValue<string>();
            if (action == "accept")
            {
                if (answer["content"] is not JsonObject content) throw new IOException("The answer is missing.");
                if (ElicitationForm.Validate(pending.Request, content) is { } error) throw new IOException(error);
            }
            else if (action is not ("decline" or "cancel")) throw new IOException("Unknown question response.");
            pending.Completion.TrySetResult((JsonObject)answer.DeepClone()); return JsonValue.Create(true);
        }
        var chat = chats.Single(c => c.Id == Text("chatId")); var workspaceOwner = workspaces.Single(w => w.Id == chat.WorkspaceId);
        if (chat.IsDeleting) throw new IOException("This chat is being deleted.");
        if (method == "delete")
        {
            var warning = DeleteChat is { } delete ? await delete(chat, workspaceOwner) :
                await ChatDeletion.Delete(store, chats, chat, workspaceOwner, () => runtime(chat, workspaceOwner).DisposeAsync().AsTask());
            Changed?.Invoke();
            return new JsonObject { ["deleted"] = true, ["warning"] = warning };
        }
        if (method == "pin")
        {
            if (chat.Archived) throw new IOException("Restore this chat before pinning it.");
            var pinned = request["pinned"]?.GetValue<bool>() ?? true;
            store.Setting("pinned:" + chat.Id, pinned ? "1" : "0");
            chat.Pinned = pinned;
            await store.FlushAsync();
            Changed?.Invoke(); return Summary(chat);
        }
        if (method == "archive")
        {
            var archive = request["archived"]?.GetValue<bool>() ?? true;
            if (archive && !chat.CanArchive) throw new IOException("Unpin this chat before archiving it.");
            chat.Archived = archive;
            store.Save(chat);
            if (chat.Archived) await runtime(chat, workspaceOwner).Stop();
            Changed?.Invoke(); return Summary(chat);
        }
        if (chat.Archived && method != "rename") throw new IOException("Unarchive this chat before using it.");
        if (method == "file/read") return await FileLinks.Read(request, workspaceOwner);
        if (method == "file/download") return new JsonObject { ["path"] = FileLinks.Resolve(Text("path"), workspaceOwner) };
        if (method == "chat/export")
        {
            foreach (var message in chat.Messages) store.SaveMessage(chat, message);
            var page = await store.ReadPageAsync(chat, request["after"]?.GetValue<int>() ?? -1, limit: 50, newer: true);
            return new JsonObject { ["messages"] = new JsonArray(page.Select(m => (JsonNode)new JsonObject { ["label"] = m.Label, ["text"] = ToolMessageContent.ExportText(m.Role, m.Text) }).ToArray()), ["after"] = page.Length == 0 ? null : JsonValue.Create(page[^1].Sequence) };
        }
        if (method == "chat/outline")
        {
            foreach (var message in chat.Messages) store.SaveMessage(chat, message);
            return (await store.ReadOutlineAsync(chat)).ToJson();
        }
        if (method == "chat/search")
        {
            foreach (var message in chat.Messages) store.SaveMessage(chat, message);
            var hits = await store.SearchMessagesAsync(chat, Text("query"), CancellationToken.None);
            return new JsonArray(hits.Select(hit => (JsonNode)new JsonObject { ["id"] = hit.Id, ["sequence"] = hit.Sequence, ["preview"] = hit.Preview }).ToArray());
        }
        if (method is "pullRequest/dismiss" or "pullRequest/mergePrompt" or "issue/dismiss") { ChatGitHubActions(chat, method, Text("url"), Text("prompt")); Changed?.Invoke(); return Summary(chat); }
        if (method is "schedule/add" or "schedule/edit" or "schedule/remove") { ScheduleAction(chat, method, request); return Summary(chat, detail: true); }
        if (method == "job/stop") { BackgroundCommands.Stop(chat.Id, Text("jobId")); return Summary(chat, detail: true); }
        var active = runtime(chat, workspaceOwner);
        if (active.IsChangingHistory && method != "chat") throw new IOException("Wait for the history change to finish.");
        if (method == "history/options") return await active.HistoryOptions(request["messageId"]?.GetValue<string>(), request["sequence"]?.GetValue<int>() ?? -1);
        if (method == "checkpoints/list") return await active.Checkpoints();
        if (method == "checkpoints/restore") { await active.RestoreCheckpoint(Text("checkpointId")); Changed?.Invoke(); return Summary(chat); }
        if (method == "history/branch")
        {
            var messageId = request["messageId"]?.GetValue<string>();
            var fork = request["fork"]?.GetValue<bool>() == true;
            var continueInterruptedTurn = fork && messageId is null && active.IsPrompting;
            var input = new PendingInput(Text("text"), request["attachments"]?.Deserialize(StoreJsonContext.Default.AttachmentArray) ?? []);
            var branch = await active.BranchHistory(messageId, request["sequence"]?.GetValue<int>() ?? -1, request["checkpoint"]?.GetValue<string>(), fork);
            if (!ReferenceEquals(branch, chat)) chats.Add(branch);
            if (string.IsNullOrWhiteSpace(input.Text) && input.Attachments.Length == 0 && continueInterruptedTurn)
                input = new PendingInput("Continue the interrupted turn from where it stopped.", []) { Automated = true };
            if (!string.IsNullOrWhiteSpace(input.Text) || input.Attachments.Length > 0) _ = runtime(branch, workspaceOwner).Send(input);
            Changed?.Invoke(); return Summary(branch);
        }
        if (method == "chat")
        {
            active.KeepAlive();
            Message[] page;
            if (request["before"] is not null) page = await store.ReadPageAsync(chat, request["before"]!.GetValue<int>(), limit: HistoryWindow.PageSize, rows: true);
            else if (request["after"] is not null) page = await store.ReadPageAsync(chat, request["after"]!.GetValue<int>(), limit: HistoryWindow.PageSize, newer: true, rows: true);
            else if (!chat.RetainHistory)
            {
                foreach (var message in chat.Messages) store.SaveMessage(chat, message);
                var saved = await store.ReadPageAsync(chat, rows: true);
                page = HistoryWindow.Last(saved.Concat(chat.Messages).GroupBy(m => m.Id).Select(g => g.Last()).OrderBy(m => m.Sequence).ToArray(), Chat.HistoryPageSize);
            }
            else
            {
                if (!chat.HistoryLoaded && !chat.Busy) store.ApplyRecentPage(chat, await store.ReadPageAsync(chat, rows: true));
                page = chat.Messages.ToArray();
            }
            // New clients distinguish explicit selection from restoring a cached selection.
            // Legacy clients retain their history-load behavior when the flag is absent.
            if (request["activate"]?.GetValue<bool>() != false && !chat.Busy)
            {
                if (chat.SessionId is not null && (page.Length == 0 || store.Setting("historyIncomplete:" + chat.Id) == "1")) _ = active.LoadHistory();
                else if (request["activate"]?.GetValue<bool>() == true && !active.IsConnected && !active.IsReconnecting) _ = active.Reconnect();
            }
            var result = Summary(chat, detail: true);
            var known = request["knownMessages"] as JsonObject;
            if (known?.Count > HistoryWindow.MaxMessages) throw new IOException("Too many message revisions.");
            result["messages"] = new JsonArray(page.Select(m => MessageRow(m, known)).ToArray());
            result["permissions"] = new JsonArray(permissions.Values.Where(p => p.Request["chatId"]!.GetValue<string>() == chat.Id).Select(p => (JsonNode)p.Request.DeepClone()).ToArray());
            result["elicitations"] = new JsonArray(elicitations.Values.Where(p => p.Request["chatId"]!.GetValue<string>() == chat.Id).Select(p => (JsonNode)p.Request.DeepClone()).ToArray());
            result["commands"] = new JsonArray(chat.Commands.Select(c => (JsonNode)JsonValue.Create("/" + c.Name)!).ToArray());
            result["commandOptions"] = new JsonArray(chat.Commands.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["description"] = c.Description, ["hint"] = c.Hint }).ToArray());
            result["config"] = new JsonArray(chat.ConfigOptions.Select(c => (JsonNode)new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["kind"] = c.Kind, ["current"] = c.Current, ["values"] = new JsonArray(c.Values.Select(v => (JsonNode)new JsonObject { ["value"] = v.Value, ["name"] = v.Name }).ToArray()) }).ToArray());
            // The runtime state a desktop client needs to enable its controls as it would locally.
            result["session"] = new JsonObject
            {
                ["connected"] = active.IsConnected,
                ["reconnecting"] = active.IsReconnecting,
                ["configuring"] = active.IsConfiguring,
                ["loadingHistory"] = active.IsLoadingHistory,
                ["recovering"] = active.IsRecovering,
                ["prompting"] = active.IsPrompting,
                ["needsLogin"] = chat.NeedsLogin
            };
            result["canSteer"] = active.SupportsSteering && active.IsPrompting && !active.IsSteering;
            result["recentModels"] = new JsonArray(ModelPicker.Recent(store, chat.Provider).Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
            result["queue"] = new JsonArray(chat.QueuedInputs.Select(q => (JsonNode)new JsonObject { ["id"] = q.Id, ["text"] = q.Text, ["attachments"] = q.Attachments.Length }).ToArray());
            return result;
        }
        if (method == "queue/advance") { await active.AdvanceQueued(); return Summary(chat); }
        if (method == "queue/interrupt") { if (chat.QueuedInputs.Count > 0) await active.AdvanceQueued(interrupt: true); else await active.Stop(); return Summary(chat); }
        if (method is "queue/steer" or "queue/remove" or "queue/edit" or "queue/send" or "queue/read")
        {
            var queued = chat.QueuedInputs.FirstOrDefault(q => q.Id == Text("queueId")) ?? throw new IOException("This message is no longer queued.");
            // A client editing a queued message reads it whole, puts it in its composer, then removes it.
            // Nothing is lost if the reply never arrives.
            if (method == "queue/read")
                return new JsonObject { ["text"] = queued.Text, ["attachments"] = JsonSerializer.SerializeToNode(queued.Attachments, StoreJsonContext.Default.AttachmentArray) };
            if (method == "queue/remove") active.RemoveQueued(queued);
            else if (method == "queue/edit") active.EditQueued(queued, Text("text"));
            else if (method == "queue/send") await active.SendQueuedNow(queued, waitForCompletion: false);
            else if (await active.Steer(queued)) active.RemoveQueued(queued);
            else throw new IOException("Steering was not accepted. The message remains queued.");
            return Summary(chat);
        }
        if (method is "send" or "queue" or "steer" or "send-now")
        {
            // A client's file paths mean nothing on this computer; its attachments are written here.
            var attachments = (request["attachments"]?.Deserialize(StoreJsonContext.Default.AttachmentArray) ?? []).Select(a => a with { SourcePath = null }).ToArray();
            var input = new PendingInput(Text("text"), attachments) { Automated = request["automated"]?.GetValue<bool>() == true };
            if (string.IsNullOrWhiteSpace(input.Text) && input.Attachments.Length == 0) throw new IOException("Enter a message.");
            if (method == "steer") return JsonValue.Create(await active.Steer(input));
            if (chat.Title == "New chat" && input.Text.Length > 0) { chat.Title = input.Text[..Math.Min(80, input.Text.Length)].Replace('\n', ' '); store.Save(chat); Changed?.Invoke(); }
            if (method == "send-now") { active.Queue(input); await active.AdvanceQueued(interrupt: true); return Summary(chat); }
            if (method == "queue" || chat.Busy || active.IsRecovering || active.IsReconnecting) active.Queue(input); else _ = active.Send(input);
        }
        else if (method == "stop") await active.Stop();
        else if (method == "task/stop") await active.StopAsyncTask(Text("taskId"));
        else if (method == "rename") { chat.Title = Text("title"); store.Save(chat); ChatTitles.MarkRenamed(store, chat); Changed?.Invoke(); }
        else if (method == "read") { chat.HasUnreadCompletion = false; store.Save(chat); }
        else if (method == "reconnect") await active.Reconnect();
        else if (method == "resume")
        {
            if (chat.Busy) throw new IOException("The chat is already running.");
            if (chat.InterruptedInput is not { } input) throw new IOException("This chat has no interrupted request.");
            chat.InterruptedInput = null;
            _ = active.Send(" ", []);
        }
        else if (method == "config") await active.SetConfig(chat.ConfigOptions.Single(c => c.Id == Text("configId")), Text("value"));
        else throw new IOException("Unknown remote operation.");
        return Summary(chat);
    }
    // Requests added after the first paired clients; a client offers an action only when its host lists it.
    internal const string QueueReadFeature = "queue/read", GitHubFeature = "github", SchedulesFeature = "schedules";
    internal static readonly string[] Features = [QueueReadFeature, GitHubFeature, SchedulesFeature, BackgroundCommand.Feature];
    private void ScheduleAction(Chat chat, string method, JsonObject request)
    {
        var id = request["scheduleId"]?.GetValue<string>();
        if (method != "schedule/add" && !Schedules.ForChat(chat.Id).Any(send => send.Id == id)) throw new IOException("This send is no longer scheduled.");
        if (method == "schedule/remove") { Schedules.Remove(id!); return; }
        var schedule = SendSchedule.FromWire(request["schedule"]) ?? throw new IOException("A schedule is required.");
        if (!Enum.IsDefined(schedule.Repeat) || string.IsNullOrEmpty(schedule.Zone)) throw new IOException("This schedule is not valid.");
        // The device's time zone sets the schedule; an unknown one would fail every time it is due.
        try { TimeZoneInfo.FindSystemTimeZoneById(schedule.Zone); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new IOException("This computer does not know the time zone " + schedule.Zone + "."); }
        var text = request["text"]?.GetValue<string>() ?? "";
        var accepted = method == "schedule/edit" ? Schedules.Edit(id!, text, schedule)
            : Schedules.Add(chat.Id, new PendingInput(text, (request["attachments"]?.Deserialize(StoreJsonContext.Default.AttachmentArray) ?? []).Select(a => a with { SourcePath = null }).ToArray()), schedule);
        if (!accepted) throw new IOException(ScheduleEditor.NoFutureSend);
    }
    private void ChatGitHubActions(Chat chat, string method, string url, string prompt)
    {
        ChatPullRequests.Load(store, chat); ChatIssues.Load(store, chat);
        if (method == "issue/dismiss")
        {
            if (!chat.Issues.Any(i => i.Url == url)) throw new IOException("This issue is not tracked by the chat.");
            ChatIssues.Dismiss(store, chat, url); return;
        }
        var request = chat.PullRequests.FirstOrDefault(p => p.Url == url) ?? throw new IOException("This pull request is not tracked by the chat.");
        if (method == "pullRequest/dismiss")
        {
            if (request.State == "OPEN") throw new IOException("Only closed or merged pull requests can be dismissed.");
            ChatPullRequests.Dismiss(store, chat, url);
        }
        else
        {
            if (request.State != "OPEN") throw new IOException("The pull request is no longer open.");
            ChatPullRequests.SetMergePrompt(store, chat, url, prompt);
        }
    }
    internal async Task RefreshGitHub(Chat chat, Workspace owner, CancellationToken token)
    {
        await ChatPullRequests.Refresh(store, chat, owner, token);
        if (token.IsCancellationRequested || !chats.Contains(chat)) return;
        var queued = ChatPullRequests.QueueMergedPrompts(store, chat);
        if (!chat.Busy && !chat.Archived && queued.Length > 0)
            await runtime(chat, owner).SendQueuedNow(chat.QueuedInputs[0], waitForCompletion: false);
        await ChatIssues.Refresh(store, chat, owner, token);
    }

    internal async Task RunGitHubRefresh(CancellationToken token)
    {
        using var timer = new PeriodicTimer(GitHubRefreshSchedule.Interval);
        try
        {
            do
            {
                foreach (var chat in chats.Where(c => !c.IsRemote).ToArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (workspaces.FirstOrDefault(w => w.Id == chat.WorkspaceId && store.Setting("closed:" + w.Id) != "1") is { } owner)
                        await RefreshGitHub(chat, owner, token);
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private JsonObject Summary(Chat c, bool detail = false)
    {
        var summary = new JsonObject { ["id"] = c.Id, ["sessionId"] = c.SessionId, ["workspaceId"] = c.WorkspaceId, ["title"] = c.Title, ["provider"] = c.Provider.ToString(), ["busy"] = c.Busy, ["needsPermission"] = c.NeedsPermission, ["needsLogin"] = c.NeedsLogin, ["unread"] = c.HasUnreadCompletion, ["status"] = c.Status, ["archived"] = c.Archived, ["pinned"] = c.Pinned, ["updated"] = c.Updated.ToString("O"), ["queued"] = c.QueuedInputs.Count, ["scheduled"] = Schedules.CountFor(c.Id), ["interrupted"] = c.InterruptedInput is not null, ["cost"] = c.CostLabel, ["context"] = c.ContextLabel };
        RemoteChatIndicators.Write(store, c, Schedules, PullRequestWaits, summary, detail);
        return summary;
    }
}
