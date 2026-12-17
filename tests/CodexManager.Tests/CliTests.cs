using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace CodexManager.Tests;

public class CliTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs");
    // Same configuration as this test build, e.g. src/CodexManager.Cli/bin/Debug/net11.0/vh.dll.
    private static string Vh => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/CodexManager.Cli/bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net11.0/vh.dll"));

    private static Task<(int Code, string Output, string Error)> Run(string data, params string[] args) => Run(data, null, args);
    private static Task<(int Code, string Output, string Error)> Run(string data, Func<Task<string>>? input, params string[] args) => RunInChat(data, null, input, args);
    private static async Task<(int Code, string Output, string Error)> RunInChat(string data, string? chat, Func<Task<string>>? input, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        start.ArgumentList.Add(Vh); foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["CODEX_MANAGER_DATA"] = data;
        if (chat is not null) start.Environment["VIBE_HARDER_CHAT_ID"] = chat;
        else start.Environment.Remove("VIBE_HARDER_CHAT_ID");
        using var process = Process.Start(start)!;
        if (input is not null) await process.StandardInput.WriteLineAsync(await input());
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await output, await error);
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task CommandLineRegistersAndCancelsAWaitFromTheAgentChat()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("vh-pr-wait-cli-").FullName);
        var workspace = new Workspace("workspace", "", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id };
        using var service = new SessionService(store, [workspace], [chat], (_, _) => throw new InvalidOperationException());
        using var stop = new CancellationTokenSource();
        var serving = CliPipe.Serve(store.DirectoryPath, request => Dispatcher.UIThread.InvokeAsync(() => service.HandleLocal(request)), stop.Token);
        try
        {
            Assert.Equal(1, (await Run(store.DirectoryPath, "wait-for-pr", "org/repo", "4")).Code);
            var result = await RunInChat(store.DirectoryPath, chat.Id, null, "wait-for-pr", "org/repo", "4");
            Assert.True(result.Code == 0, result.Error);
            Assert.True(PullRequestWaits.IsWaiting(store, chat));
            Assert.Equal(0, (await RunInChat(store.DirectoryPath, chat.Id, null, "wait-for-pr", "org/repo", "4", "--cancel")).Code);
            Assert.False(PullRequestWaits.IsWaiting(store, chat));
        }
        finally { stop.Cancel(); await serving; }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task NamedHookResumesTheOriginalAgentSession()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("vh-local-hook-cli-").FullName);
        var workspace = new Workspace("workspace", "", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id };
        store.Save(workspace); store.Save(chat);
        await using var runtime = new ChatRuntime(chat, workspace, store, "node \"" + Fixture + "\"");
        using var service = new SessionService(store, [workspace], [chat], (_, _) => runtime);
        using var stop = new CancellationTokenSource();
        var serving = CliPipe.Serve(store.DirectoryPath, request => Dispatcher.UIThread.InvokeAsync(() => service.HandleLocal(request)), stop.Token);
        try
        {
            await runtime.Send("Original task", []);
            var session = chat.SessionId;
            Assert.False(string.IsNullOrEmpty(session));
            const string name = "example/253/completed";
            var registered = await RunInChat(store.DirectoryPath, chat.Id, null, "wait-for-hook", name);
            Assert.True(registered.Code == 0, registered.Error);
            var signaled = await Run(store.DirectoryPath, "--json", "signal-hook", name);
            Assert.True(signaled.Code == 0, signaled.Error);
            Assert.Equal(1, JsonNode.Parse(signaled.Output)?["matchedChats"]?.GetValue<int>());
            var until = DateTime.UtcNow.AddSeconds(10);
            while (chat.Busy && DateTime.UtcNow < until) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.False(chat.Busy);
            Assert.Equal(session, chat.SessionId);
            Assert.Single(chat.Messages, message => message.Role == "user" && message.Text.Contains(name, StringComparison.Ordinal));
        }
        finally { stop.Cancel(); await serving; }
    }

    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData("Org/Repo", "45483362226")]
    [InlineData("https://github.com/Org/Repo/actions/runs/45483362226", null)]
    [InlineData("45483362226", null)]
    public async Task CommandLineWaitsForOneWorkflowRunAndCancelsById(string target, string? id)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("vh-run-wait-cli-").FullName);
        var workspace = new Workspace("workspace", "", store.DirectoryPath);
        if (target.All(char.IsAsciiDigit))
        {
            await Hosts.Capture(Hosts.Agent(workspace, "git init -q"));
            await Hosts.Capture(Hosts.Agent(workspace, "git remote add origin git@github.com:Org/Repo.git"));
        }
        var chat = new Chat { WorkspaceId = workspace.Id };
        using var service = new SessionService(store, [workspace], [chat], (_, _) => throw new InvalidOperationException());
        using var stop = new CancellationTokenSource();
        var serving = CliPipe.Serve(store.DirectoryPath, request => Dispatcher.UIThread.InvokeAsync(() => service.HandleLocal(request)), stop.Token);
        try
        {
            string[] args = id is null ? ["wait-for-run", target] : ["wait-for-run", target, id];
            var result = await RunInChat(store.DirectoryPath, chat.Id, null, args);
            Assert.True(result.Code == 0, result.Error);
            var pending = Assert.Single(service.Schedules.ForChat(chat.Id));
            Assert.True(pending.WaitingForRun);
            Assert.Equal("https://github.com/org/repo/actions/runs/45483362226", pending.Schedule.WorkflowRunUrl);
            Assert.Equal(0, (await RunInChat(store.DirectoryPath, chat.Id, null, "wait-for-run", "org/repo", "45483362226")).Code);
            Assert.Single(service.Schedules.ForChat(chat.Id));
            Assert.Equal(0, (await RunInChat(store.DirectoryPath, chat.Id, null, "wait-for-run", "org/repo", "45483362226", "--cancel")).Code);
            Assert.Empty(service.Schedules.ForChat(chat.Id));
        }
        finally { stop.Cancel(); await serving; }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task CommandLineListsChatsSendsWaitsAndAnswersApprovals()
    {
        var directory = Directory.CreateTempSubdirectory("vh-cli-").FullName;
        Assert.Equal(1, (await Run(directory, "status")).Code);
        using var store = new Store(directory);
        var workspace = new Workspace("w0000000000000000000000000000000", "Fixture", directory); store.Save(workspace);
        var chat = new Chat { Id = "c0ffee00000000000000000000000000", WorkspaceId = workspace.Id, Title = "Fixture chat", Provider = AgentProvider.Codex }; store.Save(chat);
        var command = OperatingSystem.IsWindows() ? $"node '{Fixture.Replace("'", "''")}'" : $"node {Hosts.Quote(Fixture)}";
        var runtimes = new Dictionary<string, ChatRuntime>(); SessionService service = null!;
        ChatRuntime Runtime(Chat c, Workspace w)
        {
            if (runtimes.TryGetValue(c.Id, out var existing)) return existing;
            var created = runtimes[c.Id] = new ChatRuntime(c, w, store, command);
            created.Permission = (request, token) => service.Permission(c, request, token);
            return created;
        }
        service = new SessionService(store, [workspace], [chat], Runtime);
        using var stop = new CancellationTokenSource();
        var serving = CliPipe.Serve(store.DirectoryPath, request => Dispatcher.UIThread.InvokeAsync(() => service.Handle(request)), stop.Token);
        try
        {
            var overview = await Run(directory, "status");
            Assert.Equal(0, overview.Code); Assert.Contains("1 workspaces, 1 chats", overview.Output);
            Assert.Contains("Fixture", (await Run(directory, "workspaces")).Output);
            var chats = await Run(directory, "chats");
            Assert.Contains("c0ffee00  ready", chats.Output); Assert.Contains("Fixture / Fixture chat", chats.Output);

            // Send and wait prints only the reply, with no streaming.
            var sent = await Run(directory, "send", "--wait", "fixture chat", "hello");
            Assert.True(sent.Code == 0, sent.Error);
            Assert.Contains("[assistant]", sent.Output); Assert.Contains("Hello **world**", sent.Output); Assert.DoesNotContain("[user]", sent.Output);
            var shown = await Run(directory, "show", "c0ffee", "-n", "5");
            var json = await Run(directory, "--json", "show", "c0ffee");
            var row = JsonNode.Parse(json.Output)!["messages"]!.AsArray().Single(message => message!["role"]!.GetValue<string>() == "user")!;
            Assert.True(RemoteTranscript.Read(row, AgentProvider.Codex).Automated);
            Assert.True((await store.ReadPageAsync(chat, token: TestContext.Current.CancellationToken)).Single(message => message.Role == "user").Automated);
            Assert.Contains("[user]\nhello", shown.Output.ReplaceLineEndings("\n")); Assert.Contains("Hello **world**", shown.Output);

            // A permission request ends the wait with code 3 and says how to answer.
            var asking = await Run(directory, "send", "c0ffee", "permission", "--wait");
            Assert.Equal(3, asking.Code);
            Assert.Contains("Approval needed: Test command", asking.Output); Assert.Contains("allow  Allow once", asking.Output);
            Assert.Contains("vh approve c0ffee00 OPTION", asking.Output);
            Assert.Contains("Approval needed in c0ffee00", (await Run(directory, "status")).Output);
            var approved = await Run(directory, "approve", "c0ffee", "Allow once");
            Assert.True(approved.Code == 0, approved.Error); Assert.Contains("Answered: Allow once", approved.Output);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (chat.Busy && DateTime.UtcNow < until) await Task.Delay(50);
            Assert.Contains("allow", (await Run(directory, "show", "c0ffee", "-n", "1")).Output);

            var listed = JsonNode.Parse((await Run(directory, "--json", "chats")).Output)!.AsArray();
            Assert.Equal("c0ffee00000000000000000000000000", Assert.Single(listed)!["id"]!.GetValue<string>());
            var missing = await Run(directory, "show", "nothing-like-this");
            Assert.Equal(1, missing.Code); Assert.Contains("No chat matches", missing.Error);
            Assert.Equal(2, (await Run(directory, "frobnicate")).Code);

            var started = await Run(directory, "--json", "start", "Fixture", "-p", "Codex", "first prompt", "--wait");
            Assert.True(started.Code == 0, started.Error);
            var created = JsonNode.Parse(started.Output)!;
            Assert.NotEqual(chat.Id, created["id"]!.GetValue<string>());
            Assert.Equal(workspace.Id, created["workspaceId"]!.GetValue<string>());
            Assert.Equal("Codex", created["provider"]!.GetValue<string>());
            Assert.Contains(created["messages"]!.AsArray(), m => m?["role"]?.GetValue<string>() == "assistant");
        }
        finally
        {
            stop.Cancel(); await serving;
            foreach (var runtime in runtimes.Values) await runtime.DisposeAsync();
        }
    }

    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommandLineFindsAWorkingChatByProviderIdAndSteersWithoutQueueing(bool supportsSteering)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("vh-live-cli-").FullName);
        var workspace = new Workspace("work", "Live work", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id, Title = "Active chat" };
        var idle = new Chat { WorkspaceId = workspace.Id, Title = "Idle chat" };
        store.Save(workspace); store.Save(chat); store.Save(idle);
        const string open = "https://github.com/example/project/pull/42";
        const string merged = "https://github.com/example/project/pull/41";
        ChatPullRequests.Add(store, chat, open);
        ChatPullRequests.Add(store, chat, merged);
        ChatPullRequests.Merged(store, chat, merged);
        var command = $"node \"{Fixture}\"" + (supportsSteering ? " --steering" : "");
        await using var runtime = new ChatRuntime(chat, workspace, store, command);
        using var service = new SessionService(store, [workspace], [chat, idle], (c, _) => ReferenceEquals(c, chat) ? runtime : throw new InvalidOperationException());
        using var stop = new CancellationTokenSource();
        var serving = CliPipe.Serve(store.DirectoryPath, request => Dispatcher.UIThread.InvokeAsync(() => service.HandleLocal(request)), stop.Token);
        try
        {
            var prompt = await Run(store.DirectoryPath, "prompt", chat.Id, "hang");
            Assert.True(prompt.Code == 0, prompt.Error);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!runtime.IsPrompting || !chat.Messages.Any(m => m.Text == "Working")) await Task.Delay(25, timeout.Token);
            var session = Assert.IsType<string>(chat.SessionId);
            var listed = await Run(store.DirectoryPath, "--json", "chats", "--running", "-w", workspace.Name);
            Assert.True(listed.Code == 0, listed.Error);
            var row = Assert.Single(JsonNode.Parse(listed.Output)!.AsArray())!;
            Assert.Equal(chat.Id, row["id"]!.GetValue<string>());
            Assert.Equal(session, row["sessionId"]!.GetValue<string>());
            Assert.Equal(open, Assert.Single(row["openPullRequests"]!.AsArray())!["url"]!.GetValue<string>());
            var status = await Run(store.DirectoryPath, "status", session);
            Assert.True(status.Code == 0, status.Error);
            Assert.Contains(session, status.Output); Assert.Contains(open, status.Output); Assert.DoesNotContain(merged, status.Output);

            var steer = await Run(store.DirectoryPath, () => Task.FromResult("new direction"), "--json", "steer", session, "-");
            Assert.Equal(supportsSteering ? 0 : 1, steer.Code);
            if (supportsSteering) Assert.True(JsonNode.Parse(steer.Output)!.GetValue<bool>());
            else Assert.Contains("Nothing was queued", steer.Error);
            Assert.True(runtime.IsPrompting);
            Assert.Empty(chat.QueuedInputs);
            Assert.Equal(supportsSteering ? 1 : 0, chat.Messages.Count(m => m.Role == "user" && m.Text == "new direction" && m.Automated));
        }
        finally { await runtime.Stop(); stop.Cancel(); await serving; }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task CommandLinePairsWithAComputerAndDrivesItsChats()
    {
        var host = Directory.CreateTempSubdirectory("vh-host-").FullName; var client = Directory.CreateTempSubdirectory("vh-client-").FullName;
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        using var store = new Store(host);
        var workspace = new Workspace("w", "Remote fixture", host); store.Save(workspace);
        var chat = new Chat { Id = "beef0000000000000000000000000000", WorkspaceId = "w", Title = "Remote chat", Provider = AgentProvider.Codex }; store.Save(chat);
        var command = OperatingSystem.IsWindows() ? $"node '{Fixture.Replace("'", "''")}'" : $"node {Hosts.Quote(Fixture)}";
        await using var runtime = new ChatRuntime(chat, workspace, store, command);
        using var service = new SessionService(store, [workspace], [chat], (_, _) => runtime);
        var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new RemoteServer(Path.Combine(host, "remote"), "127.0.0.1", port, service.Handle, (_, number, _, _) => { code.TrySetResult(number); return Task.CompletedTask; });
        var until = DateTime.UtcNow.AddSeconds(10);
        while (server.Fingerprint is null && DateTime.UtcNow < until) await Task.Delay(25);

        var paired = await Run(client, () => code.Task.WaitAsync(TimeSpan.FromSeconds(20)), "pair", "localhost:" + port, "--name", "Test CLI");
        Assert.True(paired.Code == 0, paired.Output + paired.Error);
        Assert.Contains("Enter the six-digit code", paired.Error);
        var hosts = await Run(client, "hosts");
        Assert.Contains("localhost:" + port, hosts.Output);
        var chats = await Run(client, "--host", "localhost", "chats");
        Assert.True(chats.Code == 0, chats.Error); Assert.Contains("beef0000  ready", chats.Output); Assert.Contains("Remote fixture / Remote chat", chats.Output);
        var sent = await Run(client, "--host", "localhost", "send", "remote chat", "hello", "--wait");
        Assert.True(sent.Code == 0, sent.Error); Assert.Contains("Hello **world**", sent.Output);
        Assert.Equal(0, (await Run(client, "unpair", "localhost")).Code);
        Assert.Contains("No paired computers", (await Run(client, "hosts")).Output);
    }
}
