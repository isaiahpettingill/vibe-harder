using System.Text.Json.Nodes;

namespace CodexManager.Tests;

public sealed class HookWaitTests
{
    [Trait("Category", "CI")]
    [Theory]
    [InlineData("work/request-253/completed", false, true)]
    [InlineData("work/request-253/ready", false, false)]
    [InlineData("work/request-254/completed", false, false)]
    [InlineData("work/request-253/completed", true, false)]
    public async Task ExactLocalEventQueuesOnceAfterHostRestart(string signal, bool cancel, bool matched)
    {
        var directory = Directory.CreateTempSubdirectory("hook-wait-").FullName;
        const string key = "work/request-253/completed";
        var workspace = new Workspace("work", "Work", directory);
        var chat = new Chat { WorkspaceId = workspace.Id };
        var unrelated = new Chat { WorkspaceId = workspace.Id };
        ChatRuntime NoRuntime(Chat _, Workspace __) => throw new InvalidOperationException();
        JsonObject Request(string method, string name) => new() { ["method"] = method, ["hook"] = name, ["chatId"] = chat.Id };
        using (var store = new Store(directory))
        using (var service = new SessionService(store, [workspace], [chat, unrelated], NoRuntime))
        {
            store.Save(workspace); store.Save(chat); store.Save(unrelated);
            await service.HandleLocal(Request("hook/wait", key));
            if (cancel)
            {
                var request = Request("hook/wait", key); request["cancel"] = true;
                await service.HandleLocal(request);
            }
        }
        using var reopened = new Store(directory);
        var chats = reopened.Chats();
        var waiting = chats.Single(c => c.Id == chat.Id);
        waiting.Busy = true; // Deliver through the queue without interrupting a turn.
        using var host = new SessionService(reopened, [workspace], chats, NoRuntime);
        await Assert.ThrowsAsync<IOException>(() => host.Handle(Request("hook/signal", key)));
        Assert.Empty(waiting.QueuedInputs);
        var result = await host.HandleLocal(Request("hook/signal", signal));
        Assert.Equal(matched ? 1 : 0, result?["matchedChats"]?.GetValue<int>());
        Assert.Equal(0, (await host.HandleLocal(Request("hook/signal", signal)))?["matchedChats"]?.GetValue<int>());
        Assert.Empty(chats.Single(c => c.Id == unrelated.Id).QueuedInputs);
        if (matched) Assert.Contains(key, Assert.Single(waiting.QueuedInputs).Text);
        else Assert.Empty(waiting.QueuedInputs);
        Assert.Equal(!cancel && !matched, HookWaits.IsWaiting(reopened, waiting));
        var summary = new JsonObject();
        RemoteChatIndicators.Write(reopened, waiting, host.Schedules, host.PullRequestWaits, summary, detail: true);
        var paired = new Chat { WorkspaceId = workspace.Id };
        RemoteChatIndicators.Apply(paired, summary);
        Assert.Equal(!cancel && !matched ? [key] : Array.Empty<string>(), paired.RemoteHookWaits);
    }
}
