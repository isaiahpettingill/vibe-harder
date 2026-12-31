using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace CodexManager.Tests;

public class BackgroundCommandTests
{
    // The apphost beside vh.dll, as Claude Code's hook and the rewritten command run it.
    private static string Vh => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/CodexManager.Cli/bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net11.0", OperatingSystem.IsWindows() ? "vh.exe" : "vh"));

    private static JsonObject Call(string mode, string tool, bool background) => new()
    {
        ["permission_mode"] = mode, ["tool_name"] = tool,
        ["tool_input"] = new JsonObject { ["command"] = "npm run dev -- --port 4000 'quoted'", ["description"] = "Start the dev server", ["run_in_background"] = background }
    };

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("bypassPermissions", "Bash", true, true)]
    [InlineData("bypassPermissions", "PowerShell", true, true)]
    [InlineData("default", "Bash", true, false)]
    [InlineData("acceptEdits", "Bash", true, false)]
    [InlineData("auto", "PowerShell", true, false)]
    [InlineData("bypassPermissions", "Bash", false, false)]
    [InlineData("bypassPermissions", "Monitor", true, false)]
    public void OnlyBackgroundShellCallsInSessionsThatAllowEveryCallAreRerouted(string mode, string tool, bool background, bool rerouted)
    {
        var input = Call(mode, tool, background);
        var answer = BackgroundCommand.Reroute(input, @"C:\Apps\Vibe Harder\vh.exe");
        Assert.Equal(rerouted, answer is not null);
        if (answer is null) return;
        var output = answer["hookSpecificOutput"]!;
        Assert.Equal("allow", output["permissionDecision"]!.GetValue<string>());
        var updated = output["updatedInput"]!;
        Assert.False(updated["run_in_background"]!.GetValue<bool>());
        Assert.Equal("Start the dev server", updated["description"]!.GetValue<string>());
        // The command reaches the job unchanged, whatever quoting it uses.
        var encoded = Regex.Match(updated["command"]!.GetValue<string>(), "--command '([^']+)'").Groups[1].Value;
        Assert.Equal(input["tool_input"]!["command"]!.GetValue<string>(), Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("TaskOutput", "task_id", "vh-0123abcd", "vh-0123abcd")]
    [InlineData("TaskStop", "task_id", "vh-0123abcd", "vh-0123abcd")]
    [InlineData("KillShell", "shell_id", "vh-89efab01", "vh-89efab01")]
    [InlineData("BashOutput", "bash_id", "vh-89efab01", "vh-89efab01")]
    [InlineData("TaskOutput", "task_id", "b7x2k9", null)]
    [InlineData("TaskStop", "task_id", "vh-../../x", null)]
    [InlineData("Bash", "task_id", "vh-0123abcd", null)]
    public void TaskToolsAreAnsweredOnlyForVibeHarderJobs(string tool, string key, string id, string? expected) =>
        Assert.Equal(expected, BackgroundCommand.TaskId(new JsonObject { ["tool_name"] = tool, ["tool_input"] = new JsonObject { [key] = id } }));

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"permissions":{"deny":["Bash(git push:*)"]}}""", true)]
    [InlineData("""{"permissions":{"deny":["PowerShell"]}}""", true)]
    [InlineData("""{"permissions":{"deny":["Read(./.env)"],"allow":["Bash"]}}""", false)]
    [InlineData("""{"sandbox":{"enabled":true}}""", true)]
    [InlineData("""{"sandbox":{"enabled":false}}""", false)]
    public void CallsThatDenyRulesOrTheSandboxCouldCoverAreNotRerouted(string settings, bool guarded) =>
        Assert.Equal(guarded, BackgroundCommand.Guarded([JsonNode.Parse("{}"), JsonNode.Parse(settings)]));

    private static string? Shell(string tool)
    {
        if (tool == "Bash")
            return OperatingSystem.IsWindows() ? new[] { @"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files\Git\usr\bin\bash.exe" }.FirstOrDefault(File.Exists) : "/bin/bash";
        var names = OperatingSystem.IsWindows() ? new[] { "pwsh.exe", "powershell.exe" } : ["pwsh"];
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .SelectMany(folder => names.Select(name => Path.Combine(folder, name))).FirstOrDefault(File.Exists);
    }

    private static async Task<(int Code, string Output, string Error)> Run(string file, string[] args, string data, string chat, string? input = null)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["CODEX_MANAGER_DATA"] = data;
        start.Environment["VIBE_HARDER_CHAT_ID"] = chat;
        using var process = Process.Start(start)!;
        if (input is not null) await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await output, await error);
    }

    // Claude's background call goes through the hook, runs in Vibe Harder, and its result
    // resumes the chat even when the app restarted while it ran.
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData("Bash", "echo first-line; sleep 1; echo last-line; exit 3")]
    [InlineData("PowerShell", "Write-Output first-line; Start-Sleep 1; Write-Output last-line; exit 3")]
    public async Task BackgroundCallRunsInVibeHarderAndResumesTheChat(string tool, string command)
    {
        Assert.SkipWhen(Shell(tool) is null, tool + " is not installed.");
        using var store = new Store(Directory.CreateTempSubdirectory("vh-background-").FullName);
        var workspace = new Workspace("workspace", "", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id };
        store.Save(workspace); store.Save(chat);
        var launcher = BackgroundCommands.Launcher;
        BackgroundCommands.Launcher = () => (Vh, []);
        await using var stopped = new ChatRuntime(chat, workspace, store, "unused");
        using var service = new SessionService(store, [workspace], [chat], (_, _) => stopped);
        using var stop = new CancellationTokenSource();
        var serving = CliPipe.Serve(store.DirectoryPath, request => Dispatcher.UIThread.InvokeAsync(() => service.HandleLocal(request)), stop.Token);
        try
        {
            var call = new JsonObject
            {
                ["permission_mode"] = "bypassPermissions", ["tool_name"] = tool,
                ["tool_input"] = new JsonObject { ["command"] = command, ["description"] = "Test job", ["run_in_background"] = true }
            };
            var hook = await Run(Vh, [BackgroundCommand.HookCommand], store.DirectoryPath, chat.Id, call.ToJsonString());
            Assert.True(hook.Code == 0, hook.Error);
            var rewritten = JsonNode.Parse(hook.Output)!["hookSpecificOutput"]!["updatedInput"]!["command"]!.GetValue<string>();
            var shell = Shell(tool)!;
            var started = await Run(shell, tool == "Bash" ? ["-c", rewritten] : ["-NoProfile", "-Command", rewritten], store.DirectoryPath, chat.Id);
            Assert.True(started.Code == 0, started.Output + started.Error);
            var job = Assert.Single(BackgroundCommands.Pending(store, chat));
            Assert.Contains(job.Id, started.Output);

            // A new instance stands for the app after a restart: it finds the job from what was saved.
            var restarted = new BackgroundCommands(store, [workspace], [chat], (_, _) => throw new InvalidOperationException());
            var delivered = new List<PendingInput>();
            var until = DateTime.UtcNow.AddSeconds(30);
            while (BackgroundCommands.IsWaiting(store, chat) && DateTime.UtcNow < until)
            {
                await restarted.Refresh(CancellationToken.None, (_, _, input) => { delivered.Add(input); return Task.CompletedTask; });
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }
            var resumed = Assert.Single(delivered);
            Assert.True(resumed.Automated);
            Assert.Contains("code 3", resumed.Text);
            Assert.Contains("last-line", resumed.Text);
            Assert.Same(resumed, Assert.Single(chat.QueuedInputs));
        }
        finally { BackgroundCommands.Launcher = launcher; stop.Cancel(); await serving; }
    }

    // Only an agent that stopped while its command ran is told the result; an agent still running
    // checks on its own commands. A running turn takes the result now, and an agent that cannot
    // steer gets it when the turn ends.
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task OnlyAgentsThatStoppedAreToldTheResult(bool restarted, bool steering, bool queued)
    {
        var shell = Shell("Bash");
        Assert.SkipWhen(shell is null, "Bash is not installed.");
        using var store = new Store(Directory.CreateTempSubdirectory("vh-background-steer-").FullName);
        var workspace = new Workspace("workspace", "", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id };
        store.Save(workspace); store.Save(chat);
        await using var agent = new ChatRuntime(chat, workspace, store, "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\"" + (steering ? " --steering" : ""));
        var launcher = BackgroundCommands.Launcher;
        BackgroundCommands.Launcher = () => (Vh, []);
        async Task<Task> Hang()
        {
            var turn = agent.Send("hang", []);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!(agent.IsPrompting && agent.HasBackendProcess) && DateTime.UtcNow < until) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.True(agent.IsPrompting && agent.HasBackendProcess);
            return turn;
        }
        try
        {
            var turn = await Hang();
            var jobs = new BackgroundCommands(store, [workspace], [chat], (_, _) => agent);
            jobs.Start(chat.Id, shell!, "sleep 2; echo finished-output; exit 4", null, store.DirectoryPath, null);
            var job = Assert.Single(BackgroundCommands.Pending(store, chat));
            if (restarted)
            {
                await agent.Stop();
                await turn;
                await agent.ReleaseIfIdle(DateTimeOffset.UtcNow, memoryPressure: true);
                Assert.False(agent.HasBackendProcess);
                turn = await Hang();
            }
            var until = DateTime.UtcNow.AddSeconds(30);
            while (BackgroundCommand.ExitCode(store.DirectoryPath, job.Id) is null && DateTime.UtcNow < until) await Task.Delay(100, TestContext.Current.CancellationToken);
            await jobs.Refresh(CancellationToken.None);
            Assert.Empty(BackgroundCommands.Pending(store, chat));
            Assert.Equal(queued, chat.QueuedInputs.Count == 1);
            Assert.True(agent.IsPrompting && agent.HasBackendProcess);
            Assert.False(turn.IsCompleted);
            await agent.Stop();
        }
        finally { BackgroundCommands.Launcher = launcher; }
    }

    // Stopping a command, archiving or deleting its chat ends its process without resuming the
    // chat; another chat cannot stop it.
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData("stop", true)]
    [InlineData("archive", true)]
    [InlineData("delete", true)]
    [InlineData("stop from another chat", false)]
    public async Task EndedCommandsLeaveNoProcessAndDoNotResume(string ending, bool ends)
    {
        var shell = Shell("Bash");
        Assert.SkipWhen(shell is null, "Bash is not installed.");
        using var store = new Store(Directory.CreateTempSubdirectory("vh-background-stop-").FullName);
        var workspace = new Workspace("workspace", "", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id };
        var other = new Chat { WorkspaceId = workspace.Id };
        store.Save(workspace); store.Save(chat); store.Save(other);
        var chats = new List<Chat> { chat, other };
        var launcher = BackgroundCommands.Launcher;
        BackgroundCommands.Launcher = () => (Vh, []);
        await using var stopped = new ChatRuntime(chat, workspace, store, "unused");
        var jobs = new BackgroundCommands(store, [workspace], chats, (_, _) => stopped);
        try
        {
            jobs.Start(chat.Id, shell!, "sleep 60", null, store.DirectoryPath, null);
            var job = Assert.Single(BackgroundCommands.Pending(store, chat));
            using var process = Process.GetProcessById(job.ProcessId);
            var delivered = new List<PendingInput>();
            Task Deliver(Chat _, Workspace __, PendingInput input) { delivered.Add(input); return Task.CompletedTask; }
            switch (ending)
            {
                case "stop": jobs.Stop(chat.Id, job.Id); break;
                case "stop from another chat": jobs.Stop(other.Id, job.Id); break;
                case "archive": chat.Archived = true; await jobs.Refresh(CancellationToken.None, Deliver); break;
                case "delete": await ChatDeletion.Delete(store, chats, chat, workspace, () => Task.CompletedTask, () => Task.FromResult<string?>(null)); break;
            }
            Assert.Equal(ends, process.WaitForExit(ends ? 10_000 : 1_000));
            Assert.Equal(ends, BackgroundCommands.Pending(store, chat).Length == 0);
            await jobs.Refresh(CancellationToken.None, Deliver);
            Assert.Empty(delivered);
            Assert.Empty(chat.QueuedInputs);
        }
        finally
        {
            foreach (var job in BackgroundCommands.Pending(store, chat)) jobs.Stop(chat.Id, job.Id);
            BackgroundCommands.Launcher = launcher;
        }
    }
}
