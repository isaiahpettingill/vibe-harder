using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;

namespace CodexManager.Tests;

public class HistoryBranchTests
{
    private static (Store Store, Workspace Workspace, Chat Chat, string Command) Setup(string flags = "", AgentProvider provider = AgentProvider.Claude)
    {
        var directory = Directory.CreateTempSubdirectory("history-branch-").FullName;
        var file = Path.Combine(directory, "provider.json");
        File.WriteAllText(file, """{"original":[{"id":"u1","role":"user","text":"First question"},{"id":"a1","role":"assistant","text":"First answer"},{"id":"u2","role":"user","text":"Second question"},{"id":"a2","role":"assistant","text":"Second answer"}]}""");
        var store = new Store(directory); var workspace = new Workspace("workspace", "Test", directory); store.Save(workspace);
        var chat = new Chat { WorkspaceId = workspace.Id, SessionId = "original", Provider = provider }; store.Save(chat);
        return (store, workspace, chat, "node \"" + Path.Combine(AppContext.BaseDirectory, "history-acp.mjs") + "\" \"" + file + "\" " + flags);
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task EditingReplacesCurrentHistoryAndRetainsTheOriginalProviderBranch()
    {
        var (store, workspace, chat, command) = Setup(); using var dispose = store;
        await using var runtime = new ChatRuntime(chat, workspace, store, command); await runtime.LoadHistory();
        var selected = chat.Messages.Single(m => m.ProviderMessageId == "u2");
        var options = await runtime.HistoryOptions(selected.Id, selected.Sequence); Assert.True(options["edit"]!.GetValue<bool>());
        var result = await runtime.BranchHistory(selected.Id, selected.Sequence, options["checkpoint"]!.GetValue<string>(), false);
        Assert.Same(chat, result); Assert.NotEqual("original", chat.SessionId);
        Assert.Equal(new[] { "First question", "First answer" }, (await store.ReadPageAsync(chat)).Select(m => m.Text));
        await runtime.Send("Rewritten question", []);
        Assert.Contains(chat.Messages, m => m.Text == "Rewritten question");
        Assert.DoesNotContain(chat.Messages, m => m.Text == "Second answer");
        Assert.Single(store.Chats());
        Assert.Equal(4, JsonNode.Parse(File.ReadAllText(Path.Combine(workspace.Path, "provider.json")))!["original"]!.AsArray().Count);
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task ForkAtOutputCreatesIndependentChatAndPersistsMessageIds()
    {
        var (store, workspace, chat, command) = Setup(); using var dispose = store;
        await using var runtime = new ChatRuntime(chat, workspace, store, command); await runtime.LoadHistory();
        var message = (await store.ReadPageAsync(chat)).Single(m => m.ProviderMessageId == "a1");
        var options = await runtime.HistoryOptions(message.Id, message.Sequence); Assert.True(options["point"]!.GetValue<bool>());
        var fork = await runtime.BranchHistory(message.Id, message.Sequence, options["checkpoint"]!.GetValue<string>(), true);
        Assert.NotEqual(chat.Id, fork.Id); Assert.Equal("original", chat.SessionId);
        Assert.Equal(4, chat.Messages.Count); Assert.Equal(2, fork.Messages.Count); Assert.Equal(2, store.Chats().Count);
        Assert.Equal("a1", (await store.ReadPageAsync(fork)).Last().ProviderMessageId);
    }
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexForkReleasesWriterBeforeLoadingInAnotherRuntime(bool running)
    {
        var (store, workspace, chat, command) = Setup("--exclusive-fork", AgentProvider.Codex); using var dispose = store;
        await using var runtime = new ChatRuntime(chat, workspace, store, "unavailable-old-adapter") { ResolveCommand = () => command };
        await runtime.LoadHistory();
        var prompt = running ? runtime.Send("Keep running", []) : Task.CompletedTask;
        async Task WaitForOutput()
        {
            while (!chat.Messages.Any(m => m.Text == "New answer")) await Task.Delay(10);
        }
        if (running) await WaitForOutput().WaitAsync(TimeSpan.FromSeconds(10));
        var original = chat.Messages.Select(m => m.Text).ToArray();
        var fork = await runtime.BranchHistory(null, -1, null, true);
        await prompt;
        Assert.NotEqual(chat.SessionId, fork.SessionId);
        Assert.Equal(original, fork.Messages.Select(m => m.Text));
        Assert.Equal(2, store.Chats().Count);
        await runtime.Send("Continue original", []);
        Assert.Contains(chat.Messages, m => m.Text == "Continue original");
        Assert.DoesNotContain(fork.Messages, m => m.Text == "Continue original");
    }
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(true, "", "Continue the interrupted turn from where it stopped.")]
    [InlineData(true, "Try the other approach", "Try the other approach")]
    [InlineData(false, "", null)]
    public async Task FullForkContinuesOnlyInTheNewChat(bool running, string text, string? expected)
    {
        var (store, workspace, chat, command) = Setup("--exclusive-fork", AgentProvider.Codex); using var dispose = store;
        await using var source = new ChatRuntime(chat, workspace, store, command);
        await source.LoadHistory();
        var chats = new List<Chat> { chat };
        ChatRuntime? destination = null;
        using var service = new SessionService(store, [workspace], chats,
            (target, owner) => ReferenceEquals(target, chat) ? source : destination ??= new ChatRuntime(target, owner, store, command));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            var original = running ? source.Send("Keep running", []) : Task.CompletedTask;
            while (running && !chat.Messages.Any(m => m.Role == "assistant" && m.Text == "New answer")) await Task.Delay(10, timeout.Token);
            var result = await service.Handle(new() { ["method"] = "history/branch", ["chatId"] = chat.Id, ["fork"] = true, ["text"] = text }).WaitAsync(timeout.Token);
            await original.WaitAsync(timeout.Token);
            var fork = chats.Single(item => item.Id == result!["id"]!.GetValue<string>());
            while (fork.Busy) await Task.Delay(10, timeout.Token);
            Assert.False(chat.Busy);
            Assert.NotEqual(chat.SessionId, fork.SessionId);
            if (expected is null) Assert.Equal(chat.Messages.Select(m => m.Text), fork.Messages.Select(m => m.Text));
            else
            {
                Assert.Contains(fork.Messages, m => m.Role == "user" && m.Text == expected && m.Automated == (text.Length == 0));
                Assert.DoesNotContain(chat.Messages, m => m.Text == expected);
                Assert.Equal("New answer", fork.Messages.Last(m => m.Role == "assistant").Text);
            }
        }
        finally { if (destination is not null) await destination.DisposeAsync(); }
    }

    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexForkRejectsAnEarlierTip(bool stale)
    {
        var (store, workspace, chat, command) = Setup(stale ? "--stale-fork" : "", AgentProvider.Codex); using var dispose = store;
        await using var runtime = new ChatRuntime(chat, workspace, store, command);
        await runtime.LoadHistory();
        var original = chat.Messages.Select(message => message.Text).ToArray();
        if (stale)
        {
            await Assert.ThrowsAsync<IOException>(() => runtime.BranchHistory(null, -1, null, true));
            Assert.Single(store.Chats());
        }
        else
        {
            var fork = await runtime.BranchHistory(null, -1, null, true);
            Assert.Equal(original, fork.Messages.Select(message => message.Text));
        }
        Assert.Equal(original, chat.Messages.Select(message => message.Text));
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task FullChatForkAndFirstMessageEditUseSeparateSessions()
    {
        var (store, workspace, chat, command) = Setup(); using var dispose = store;
        await using var runtime = new ChatRuntime(chat, workspace, store, command); await runtime.LoadHistory();
        var fork = await runtime.BranchHistory(null, -1, null, true); Assert.Equal(4, fork.Messages.Count);
        var first = chat.Messages.First(); var options = await runtime.HistoryOptions(first.Id, first.Sequence);
        await runtime.BranchHistory(first.Id, first.Sequence, options["checkpoint"]!.GetValue<string>(), false);
        Assert.Empty(await store.ReadPageAsync(chat)); Assert.NotEqual("original", chat.SessionId);
    }
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData("--reject-fork")]
    [InlineData("--reject-load")]
    [InlineData("--ignore-point")]
    public async Task FailedOrIncorrectForkLeavesOriginalHistoryIntact(string flags)
    {
        var (store, workspace, chat, command) = Setup(flags); using var dispose = store;
        await using var runtime = new ChatRuntime(chat, workspace, store, command); await runtime.LoadHistory();
        var original = chat.Messages.Select(m => m.Id).ToArray(); var message = chat.Messages[1];
        var options = await runtime.HistoryOptions(message.Id, message.Sequence);
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.BranchHistory(message.Id, message.Sequence, options["checkpoint"]!.GetValue<string>(), false));
        Assert.Equal("original", chat.SessionId); Assert.Equal(original, (await store.ReadPageAsync(chat)).Select(m => m.Id));
        Assert.Single(store.Chats()); Assert.False(runtime.IsChangingHistory); Assert.False(chat.Busy);
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task UnsupportedAdapterAndStaleSelectionDoNotRewriteHistory()
    {
        var (store, workspace, chat, command) = Setup("--no-fork"); using var dispose = store;
        await using var runtime = new ChatRuntime(chat, workspace, store, command); await runtime.LoadHistory();
        var message = chat.Messages[1]; var options = await runtime.HistoryOptions(message.Id, message.Sequence);
        Assert.False(options["fork"]!.GetValue<bool>()); Assert.False(options["point"]!.GetValue<bool>());
        await Assert.ThrowsAsync<IOException>(() => runtime.BranchHistory(message.Id, message.Sequence, "stale", false));
        Assert.Equal(4, (await store.ReadPageAsync(chat)).Length);
    }
}
