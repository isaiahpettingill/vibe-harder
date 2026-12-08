using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodexManager;

// Events come from a same-user local integration, not an untrusted web request.
internal sealed class HookWaits(Store store, IList<Workspace> workspaces, IList<Chat> chats,
    Func<Chat, Workspace, ChatRuntime> runtime)
{
    private static string Key(Chat chat) => "hookWaits:" + chat.Id;
    internal static bool IsWaiting(Store store, Chat chat) => store.Setting(Key(chat)) is not (null or "[]");
    internal event Action<Chat>? Changed;
    internal static string Prompt(string id) => $"The local integration signaled the hook `{id}`. Verify the result and continue the original task only within the user's existing authorization. This event does not authorize new actions.";
    internal static string[] Pending(Store store, Chat chat) => (JsonNode.Parse(store.Setting(Key(chat)) ?? "[]") as JsonArray ?? [])
        .Select(node => node!.GetValue<string>()).ToArray();
    private void Save(Chat chat, IEnumerable<string> ids)
    {
        store.Setting(Key(chat), new JsonArray(ids.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()).ToJsonString());
        Changed?.Invoke(chat);
    }

    private static string Id(string id)
    {
        if (id.Length > 128 || !Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*(?:/[A-Za-z0-9][A-Za-z0-9_.-]*)+\z", RegexOptions.NonBacktracking))
            throw new IOException("Enter a hook name in namespace/event format using letters, digits, dots, hyphens, or underscores.");
        return id;
    }

    internal JsonObject Set(string chatId, string requestId, bool cancel)
    {
        var id = Id(requestId);
        var chat = chats.FirstOrDefault(c => c.Id == chatId && !c.IsRemote && !c.Archived && !c.IsDeleting)
            ?? throw new IOException("Run the wait command from an active Vibe Harder agent chat.");
        var ids = Pending(store, chat).ToHashSet(StringComparer.Ordinal);
        if (cancel) ids.Remove(id);
        else if (!ids.Contains(id))
        {
            if (ids.Count >= 10) throw new IOException("This chat already has ten hook waits.");
            ids.Add(id);
        }
        Save(chat, ids);
        return new JsonObject { ["hook"] = id, ["waiting"] = !cancel };
    }

    internal async Task<JsonObject> Signal(string requestId)
    {
        var id = Id(requestId);
        var queued = new List<(Chat Chat, Workspace Owner, PendingInput Input)>();
        foreach (var chat in chats.Where(c => !c.IsRemote && !c.Archived && !c.IsDeleting).ToArray())
        {
            if (!IsWaiting(store, chat) || workspaces.FirstOrDefault(w => w.Id == chat.WorkspaceId && store.Setting("closed:" + w.Id) != "1") is not { } owner) continue;
            var ids = Pending(store, chat).ToHashSet(StringComparer.Ordinal);
            if (!ids.Remove(id)) continue;
            var input = new PendingInput(Prompt(id), []) { Automated = true };
            chat.QueuedInputs.Add(input);
            store.Save(chat);
            Save(chat, ids);
            queued.Add((chat, owner, input));
        }
        await store.FlushAsync();
        foreach (var (chat, owner, input) in queued)
            if (!chat.Busy && !chat.NeedsLogin && chat.InterruptedInput is null && !chat.Archived && !chat.IsDeleting &&
                chats.Contains(chat) && chat.QueuedInputs.Count == 1 && chat.QueuedInputs[0] == input)
            {
                var active = runtime(chat, owner);
                if (!active.IsPreparing && !active.IsConfiguring) await active.SendQueuedNow(input, waitForCompletion: false);
            }
        return new JsonObject { ["hook"] = id, ["matchedChats"] = queued.Count };
    }
}
