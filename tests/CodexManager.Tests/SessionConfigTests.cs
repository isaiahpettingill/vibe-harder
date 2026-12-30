using Avalonia.Headless.XUnit;

namespace CodexManager.Tests;

public class SessionConfigTests
{
    public static TheoryData<AgentProvider> Providers => new(AgentProviders.All.Select(p => p.Provider));

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("large", "large", true)]
    [InlineData("large", "different", false)]
    public void ChatsShareIdenticalCatalogsWithoutSharingSelections(string firstChoice, string secondChoice, bool shared)
    {
        static SessionConfig Read(string selected, string other) => Assert.Single(SessionConfig.Read(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            configOptions = new[] { new { id = "model", name = "Model", type = "select", currentValue = selected,
                options = new[] { new { value = "small", name = "Small" }, new { value = other, name = other } } } }
        })));
        var first = Read("small", firstChoice);
        var second = Read(secondChoice, secondChoice);
        Assert.Equal(shared, ReferenceEquals(first.Values, second.Values));
        Assert.Equal("small", first.Current);
        Assert.Equal(secondChoice, second.Current);
    }

    [AvaloniaTheory]
    [InlineData("chat")]
    [InlineData("workspace")]
    [InlineData("global")]
    [InlineData("legacy")]
    public async Task OpenCodeRecentModelsNeverOverrideSavedPreferences(string scope)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("opencode-migration-").FullName);
        var workspace = new Workspace("w", "Test", store.DirectoryPath); store.Save(workspace);
        var chat = new Chat { WorkspaceId = workspace.Id, Provider = AgentProvider.OpenCode }; store.Save(chat);
        ModelPicker.Remember(store, AgentProvider.OpenCode, "large");
        var key = scope switch
        {
            "chat" => $"chatConfig:OpenCode:{chat.Id}:model",
            "workspace" => "workspaceConfig:OpenCode:w:model",
            "global" => "globalConfig:OpenCode:model",
            _ => "sessionDefault:OpenCode:local:model"
        };
        store.Setting(key, "small");
        await using var runtime = new ChatRuntime(chat, workspace, store, "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config");
        await runtime.Connect();
        Assert.Equal("small", chat.ConfigOptions.Single(c => c.Id == "model").Current);
        await runtime.Reconnect();
        Assert.Equal("small", chat.ConfigOptions.Single(c => c.Id == "model").Current);
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task SavedAccessWinsOverAdapterDefaultAndIsInheritedByWorkspace()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("access-defaults-").FullName);
        var workspace = new Workspace("w", "Test", store.DirectoryPath); store.Save(workspace);
        var chat = new Chat { WorkspaceId = "w" }; store.Save(chat);
        // Older clients could save the adapter's default in the general setting
        // while the dedicated access setting still held the user's selection.
        store.Setting($"chatConfig:Codex:{chat.Id}:mode", "ask");
        store.Setting($"sessionAccess:{chat.Id}:mode", "full-access");
        var command = "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config --access --reset-access";
        await using var runtime = new ChatRuntime(chat, workspace, store, command);
        await runtime.Connect();
        Assert.Equal("full-access", chat.ConfigOptions.Single(c => c.Id == "mode").Current);
        await runtime.SetConfig(chat.ConfigOptions.Single(c => c.Id == "mode"), "ask");
        var next = new Chat { WorkspaceId = "w" }; store.Save(next);
        await using var nextRuntime = new ChatRuntime(next, workspace, store, command);
        await nextRuntime.Connect();
        Assert.Equal("ask", next.ConfigOptions.Single(c => c.Id == "mode").Current);
        await runtime.SetConfig(chat.ConfigOptions.Single(c => c.Id == "mode"), "full-access");
        await nextRuntime.Reconnect();
        Assert.Equal("ask", next.ConfigOptions.Single(c => c.Id == "mode").Current);
        await runtime.Reconnect();
        Assert.Equal("full-access", chat.ConfigOptions.Single(c => c.Id == "mode").Current);
    }

    [AvaloniaFact]
    public async Task ModelPreferenceUsesChatThenWorkspaceThenGlobal()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("model-precedence-").FullName);
        var workspace = new Workspace("one", "One", store.DirectoryPath);
        var other = new Workspace("two", "Two", store.DirectoryPath);
        store.Save(workspace); store.Save(other);
        var command = "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config";
        var first = new Chat { WorkspaceId = workspace.Id };
        await using var runtime = new ChatRuntime(first, workspace, store, command);
        await runtime.Connect();
        await runtime.SetConfig(first.ConfigOptions.Single(c => c.Id == "model"), "large");
        var second = new Chat { WorkspaceId = other.Id };
        await using var secondRuntime = new ChatRuntime(second, other, store, command);
        await secondRuntime.Connect();
        Assert.Equal("large", second.ConfigOptions.Single(c => c.Id == "model").Current);
        await secondRuntime.SetConfig(second.ConfigOptions.Single(c => c.Id == "model"), "small");
        var third = new Chat { WorkspaceId = workspace.Id };
        await using var thirdRuntime = new ChatRuntime(third, workspace, store, command);
        await thirdRuntime.Connect();
        Assert.Equal("large", third.ConfigOptions.Single(c => c.Id == "model").Current);
        await thirdRuntime.SetConfig(third.ConfigOptions.Single(c => c.Id == "model"), "small");
        await runtime.Reconnect();
        Assert.Equal("large", first.ConfigOptions.Single(c => c.Id == "model").Current);
    }

    // An agent can start a session listing only some models, and the rest a moment later. The
    // chat must still take its workspace's model then, not keep the agent's own last-used one.
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task SavedModelIsAppliedWhenTheAgentListsItLate()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("model-late-").FullName);
        var workspace = new Workspace("one", "One", store.DirectoryPath); store.Save(workspace);
        var fixture = "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config";
        var first = new Chat { WorkspaceId = workspace.Id };
        await using (var runtime = new ChatRuntime(first, workspace, store, fixture))
        {
            await runtime.Connect();
            await runtime.SetConfig(first.ConfigOptions.Single(c => c.Id == "model"), "large");
        }
        var second = new Chat { WorkspaceId = workspace.Id };
        await using var late = new ChatRuntime(second, workspace, store, fixture + " --late-models");
        await late.Connect();
        var until = DateTime.UtcNow.AddSeconds(10);
        while (second.ConfigOptions.Single(c => c.Id == "model").Current != "large" && DateTime.UtcNow < until) await Task.Delay(25);
        Assert.Equal("large", second.ConfigOptions.Single(c => c.Id == "model").Current);
        // And it stays the chat's model after reconnecting.
        await late.Reconnect();
        Assert.Equal("large", second.ConfigOptions.Single(c => c.Id == "model").Current);
    }

    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [MemberData(nameof(Providers))]
    public async Task ProviderOptionsSupportModelsReasoningAndBooleanFastMode(AgentProvider provider)
    {
        var directory = Path.Combine(Path.GetTempPath(), "codex-config", Guid.NewGuid().ToString("N"));
        using var store = new Store(directory);
        var workspace = new Workspace("w", "Config", directory); store.Save(workspace);
        var chat = new Chat { WorkspaceId = workspace.Id, Provider = provider }; store.Save(chat);
        var command = "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config";
        await using var runtime = new ChatRuntime(chat, workspace, store, command);
        await runtime.Connect();
        await runtime.SetConfig(chat.ConfigOptions.Single(c => c.Id == "model"), "large");
        await runtime.SetConfig(chat.ConfigOptions.Single(c => c.Id == "reasoning"), "high");
        await runtime.SetConfig(chat.ConfigOptions.Single(c => c.Id == "fast"), "true");
        Assert.Equal("large", chat.ConfigOptions.Single(c => c.Id == "model").Current);
        Assert.Equal("high", chat.ConfigOptions.Single(c => c.Id == "reasoning").Current);
        Assert.Equal("true", chat.ConfigOptions.Single(c => c.Id == "fast").Current);
        Assert.False(runtime.IsConfiguring);
        var otherWorkspace = new Workspace("other", "Other", directory); store.Save(otherWorkspace);
        var otherChat = new Chat { WorkspaceId = otherWorkspace.Id, Provider = provider }; store.Save(otherChat);
        await using var otherRuntime = new ChatRuntime(otherChat, otherWorkspace, store, command);
        await otherRuntime.Connect();
        Assert.Equal("large", otherChat.ConfigOptions.Single(c => c.Id == "model").Current);
        Assert.Equal("high", otherChat.ConfigOptions.Single(c => c.Id == "reasoning").Current);
        Assert.Equal("true", otherChat.ConfigOptions.Single(c => c.Id == "fast").Current);
        await otherRuntime.SetConfig(otherChat.ConfigOptions.Single(c => c.Id == "reasoning"), "low");
        await otherRuntime.SetConfig(otherChat.ConfigOptions.Single(c => c.Id == "fast"), "false");
        var next = new Chat { WorkspaceId = workspace.Id, Provider = provider }; store.Save(next);
        await using var nextRuntime = new ChatRuntime(next, workspace, store, command);
        await nextRuntime.Connect();
        Assert.Equal("large", next.ConfigOptions.Single(c => c.Id == "model").Current);
        Assert.Equal("high", next.ConfigOptions.Single(c => c.Id == "reasoning").Current);
        Assert.Equal("true", next.ConfigOptions.Single(c => c.Id == "fast").Current);
        await nextRuntime.SetConfig(next.ConfigOptions.Single(c => c.Id == "reasoning"), "low");
        await nextRuntime.SetConfig(next.ConfigOptions.Single(c => c.Id == "fast"), "false");
        // Changing model resets reasoning in the fixture. Restore the chat's
        // last reasoning selection when that model makes it available again.
        await runtime.SetConfig(chat.ConfigOptions.Single(c => c.Id == "model"), "small");
        await runtime.SetConfig(chat.ConfigOptions.Single(c => c.Id == "model"), "large");
        Assert.Equal("high", chat.ConfigOptions.Single(c => c.Id == "reasoning").Current);
        // A fresh adapter process reports its small-model default on load.
        // Resume must restore the most recent explicit selection instead.
        await runtime.Reconnect();
        Assert.Equal("large", chat.ConfigOptions.Single(c => c.Id == "model").Current);
        Assert.Equal("high", chat.ConfigOptions.Single(c => c.Id == "reasoning").Current);
        Assert.Equal("true", chat.ConfigOptions.Single(c => c.Id == "fast").Current);
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task DiracDefaultsCanBeTurnedOffAndStayOffForNewChats()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("dirac-defaults-").FullName);
        var workspace = new Workspace("w", "Config", store.DirectoryPath); store.Save(workspace);
        var command = "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config --dirac-defaults";
        var first = new Chat { WorkspaceId = "w", Provider = AgentProvider.Dirac };
        await using var runtime = new ChatRuntime(first, workspace, store, command);
        await runtime.Connect();
        foreach (var id in new[] { "yolo", "auto_approve" })
        {
            Assert.Equal("true", first.ConfigOptions.Single(c => c.Id == id).Current);
            await runtime.SetConfig(first.ConfigOptions.Single(c => c.Id == id), "false");
        }
        var second = new Chat { WorkspaceId = "w", Provider = AgentProvider.Dirac };
        await using var next = new ChatRuntime(second, workspace, store, command);
        await next.Connect();
        Assert.All(second.ConfigOptions.Where(c => c.Id is "yolo" or "auto_approve"), c => Assert.Equal("false", c.Current));
    }

}
