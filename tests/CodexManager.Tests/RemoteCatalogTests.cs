using System.Text.Json.Nodes;

namespace CodexManager.Tests;

public class RemoteCatalogTests
{
    [Trait("Category", "CI")]
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task PairedChatGetsItsOwnScheduleCountAndUpdatesAfterCancellation(int count)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("catalog-scheduled-").FullName);
        var owner = new Workspace("workspace", "Project", store.DirectoryPath);
        var chat = new Chat { Id = "chat", WorkspaceId = owner.Id };
        var other = new Chat { Id = "other", WorkspaceId = owner.Id };
        using var service = new SessionService(store, [owner], [chat, other], (_, _) => throw new InvalidOperationException());
        var schedule = new SendSchedule(DateTime.UtcNow.Date.AddDays(2), SendRepeat.Once, 0, 0, null, "UTC");
        for (var i = 0; i < count; i++) Assert.True(service.Schedules.Add(chat.Id, new($"Message {i}", []), schedule));
        Assert.True(service.Schedules.Add(other.Id, new("Other message", []), schedule));
        var paired = new Chat { Id = "paired", WorkspaceId = owner.Id };
        async Task Refresh()
        {
            var list = (await service.Handle(new() { ["method"] = "list" }))!["chats"]!.AsArray();
            RemoteChatSession.ApplySummary(paired, list.Single(record => record!["id"]!.GetValue<string>() == chat.Id)!);
        }
        await Refresh();
        Assert.Equal(count, paired.RemoteScheduledSendCount);
        service.Schedules.Remove(service.Schedules.ForChat(chat.Id).First().Id);
        await Refresh();
        Assert.Equal(count - 1, paired.RemoteScheduledSendCount);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("OPEN", false)]
    [InlineData("MERGED", true)]
    public async Task CatalogCarriesOnlyVisibleIndicatorsForTheOwningChat(string state, bool dismissed)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("catalog-github-").FullName);
        var workspace = new Workspace("workspace", "Host", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id };
        var other = new Chat { WorkspaceId = workspace.Id };
        using var service = new SessionService(store, [workspace], [chat, other], (_, _) => throw new InvalidOperationException());
        const string pr = "https://github.com/org/repo/pull/42";
        const string issue = "https://github.com/org/repo/issues/12";
        ChatPullRequests.Add(store, chat, pr);
        ChatPullRequests.SetMergePrompt(store, chat, pr, "Host-only continuation");
        ChatPullRequests.Apply(store, chat, pr, "Feature", state);
        if (dismissed) ChatPullRequests.Dismiss(store, chat, pr);
        ChatIssues.Add(store, chat, issue);
        service.PullRequestWaits.Set(chat.Id, "org/repo", "53", cancel: false);
        var catalog = (await service.Handle(new() { ["method"] = "list" }))!["chats"]!.AsArray();
        var record = catalog.Single(row => row!["id"]!.GetValue<string>() == chat.Id)!;
        var paired = new Chat { WorkspaceId = workspace.Id };
        RemoteChatSession.ApplySummary(paired, record);
        if (dismissed) Assert.Empty(paired.PullRequests);
        else
        {
            var visible = Assert.Single(paired.PullRequests);
            Assert.Equal((pr, state), (visible.Url, visible.State));
            // Paired devices edit the prompt, so they receive it with the open request.
            Assert.Equal("Host-only continuation", visible.MergePrompt);
        }
        Assert.Equal(issue, Assert.Single(paired.Issues).Url);
        Assert.Equal("https://github.com/org/repo/pull/53", Assert.Single(paired.RemotePullRequestWaits));
        RemoteChatSession.ApplySummary(paired, catalog.Single(row => row!["id"]!.GetValue<string>() == other.Id)!);
        Assert.Empty(paired.PullRequests);
        Assert.Empty(paired.Issues);
        Assert.Empty(paired.RemotePullRequestWaits);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData(null)]
    [InlineData("provider-session-123")]
    public async Task CatalogIncludesProviderSessionIdForFailedAndArchivedChats(string? sessionId)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("catalog-session-").FullName);
        var owner = new Workspace("workspace", "Project", store.DirectoryPath);
        var chat = new Chat { Id = "local-chat", WorkspaceId = owner.Id, SessionId = sessionId, Archived = true, Status = "Failed", NeedsLogin = true };
        using var service = new SessionService(store, [owner], [chat], (_, _) => throw new InvalidOperationException());
        var catalog = await service.Handle(new() { ["method"] = "list" });
        var record = Assert.Single(catalog!["chats"]!.AsArray());
        Assert.Equal(chat.Id, record!["id"]!.GetValue<string>());
        Assert.Equal(sessionId, record["sessionId"]?.GetValue<string>());
        var remoteChat = new Chat { Id = "remote-local-chat", WorkspaceId = owner.Id };
        RemoteChatSession.ApplySummary(remoteChat, record);
        Assert.Equal(sessionId, remoteChat.SessionId);
        Assert.True(remoteChat.NeedsLogin);
        RemoteChatSession.ApplySummary(remoteChat, new JsonObject { ["id"] = chat.Id }); // Older host catalog omits login state.
        Assert.True(remoteChat.NeedsLogin);
        chat.NeedsLogin = false;
        var refreshed = await service.Handle(new() { ["method"] = "list" });
        RemoteChatSession.ApplySummary(remoteChat, refreshed!["chats"]![0]!);
        Assert.False(remoteChat.NeedsLogin);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("{\"used\":4200}", "", "4.2K context tokens")]
    [InlineData("{\"used\":900,\"totalTokens\":1255515,\"inputTokens\":1200000,\"outputTokens\":55515}", "", "1.3M tokens")]
    [InlineData("{\"used\":1200,\"totals\":{\"USD\":0.42}}", "$0.42", "1.2K context tokens")]
    [InlineData("{}", "", "")]
    public async Task CatalogReportsHostUsageToPairedDevices(string usage, string expectedCost, string expectedContext)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("catalog-usage-").FullName);
        var owner = new Workspace("workspace", "Project", store.DirectoryPath);
        var chat = new Chat { Id = "chat", WorkspaceId = owner.Id };
        store.Setting("usage:" + chat.Id, usage);
        using var service = new SessionService(store, [owner], [chat], (_, _) => throw new InvalidOperationException());
        var record = Assert.Single((await service.Handle(new() { ["method"] = "list" }))!["chats"]!.AsArray());
        Assert.Equal(expectedCost, record!["cost"]?.GetValue<string>());
        Assert.Equal(expectedContext, record["context"]?.GetValue<string>());
        var paired = new Chat { Id = "paired", WorkspaceId = owner.Id };
        RemoteChatSession.ApplySummary(paired, record);
        Assert.Equal(expectedCost, paired.CostLabel);
        Assert.Equal(expectedContext, paired.ContextLabel);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("  My_project-name  ", "My_project-name")]
    [InlineData("Project with spaces", "Project with spaces")]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public async Task RenameWorkspaceUpdatesCatalogAndSavedWorkspace(string? requested, string? expected)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("rename-workspace-").FullName);
        var owner = new Workspace("workspace", "Initial", store.DirectoryPath);
        store.Save(owner);
        var workspaces = new List<Workspace> { owner };
        using var service = new SessionService(store, workspaces, [], (_, _) => throw new InvalidOperationException());
        var rename = service.Handle(new() { ["method"] = "workspace/rename", ["workspaceId"] = owner.Id, ["name"] = requested });
        if (expected is null) await Assert.ThrowsAsync<IOException>(() => rename); else await rename;
        var name = expected ?? owner.Name;
        Assert.Equal(name, Assert.Single(workspaces).Name);
        Assert.Equal(name, Assert.Single(store.Workspaces()).Name);
        Assert.Equal(name, (await service.Handle(new() { ["method"] = "list" }))!["workspaces"]!.AsArray()[0]!["name"]!.GetValue<string>());
        Assert.Equal(owner.Path, Assert.Single(workspaces).Path);
    }

    [Trait("Category", "CI")]
    [Fact]
    public async Task CatalogUsesHostSidebarOrderAndWorkspaceVisibility()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("remote-catalog-").FullName);
        var first = new Workspace("first", "First", store.DirectoryPath);
        var second = new Workspace("second", "Second", store.DirectoryPath);
        store.Save(first); store.Save(second);
        var older = new Chat { Id = "older", WorkspaceId = first.Id, Title = "Older" };
        var newer = new Chat { Id = "newer", WorkspaceId = first.Id, Title = "Newer" };
        store.Save(older); store.Save(newer);
        using var service = new SessionService(store, [first, second], [older, newer], (_, _) => throw new InvalidOperationException());
        await service.Handle(new JsonObject { ["method"] = "list" });
        await service.Handle(new JsonObject { ["method"] = "reorder", ["scope"] = "workspaces", ["source"] = second.Id, ["target"] = first.Id });
        await service.Handle(new JsonObject { ["method"] = "reorder", ["scope"] = "chats:" + first.Id, ["source"] = newer.Id, ["target"] = older.Id });
        var catalog = await service.Handle(new JsonObject { ["method"] = "list" });
        Assert.Equal([second.Id, first.Id], catalog!["workspaces"]!.AsArray().Select(w => w!["id"]!.GetValue<string>()));
        Assert.Equal([newer.Id, older.Id], catalog["chats"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
        await service.Handle(new JsonObject { ["method"] = "workspace/close", ["workspaceId"] = first.Id });
        catalog = await service.Handle(new JsonObject { ["method"] = "list" });
        Assert.Equal([second.Id], catalog!["workspaces"]!.AsArray().Select(w => w!["id"]!.GetValue<string>()));
        Assert.Empty(catalog["chats"]!.AsArray());
    }
}
