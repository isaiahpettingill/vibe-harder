using System.Diagnostics;
using System.Text.Json.Nodes;

namespace CodexManager;

internal sealed record BackgroundJob(string Id, string Label, int ProcessId, long Started);

// Background commands Vibe Harder runs for a chat's agent (see BackgroundCommand). Jobs are
// saved per chat and survive restarts of the app and the agent. When one ends after the agent
// that started it stopped, its exit code and the end of its output resume the chat; an agent
// that is still running checks on its commands itself.
internal sealed class BackgroundCommands(Store store, IList<Workspace> workspaces, IList<Chat> chats,
    Func<Chat, Workspace, ChatRuntime> runtime)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    // The vh command and the arguments before its own; tests run it through dotnet.
    internal static Func<(string File, string[] Arguments)?> Launcher { get; set; } = () =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "vh.exe" : "vh") is var vh && File.Exists(vh) ? (vh, []) : null;
    internal static string? HookExecutable() => Launcher() is { Arguments.Length: 0 } launcher ? launcher.File : null;

    internal event Action<Chat>? Changed;
    private bool refreshing;
    // The agent process that started each job in this run of the app.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference<object>> agents = new();
    private static string Key(Chat chat) => "backgroundCommands:" + chat.Id;
    internal static bool IsWaiting(Store store, Chat chat) => store.Setting(Key(chat)) is not (null or "[]");

    internal static BackgroundJob[] Pending(Store store, Chat chat) => (JsonNode.Parse(store.Setting(Key(chat)) ?? "[]") as JsonArray ?? [])
        .OfType<JsonObject>().Select(job => new BackgroundJob(job["id"]?.GetValue<string>() ?? "", job["label"]?.GetValue<string>() ?? "",
            job["pid"]?.GetValue<int>() ?? 0, job["started"]?.GetValue<long>() ?? 0)).Where(job => BackgroundCommand.ValidId(job.Id)).ToArray();

    private void Save(Chat chat, IEnumerable<BackgroundJob> jobs)
    {
        store.Setting(Key(chat), new JsonArray(jobs.Select(job => (JsonNode)new JsonObject
        {
            ["id"] = job.Id, ["label"] = job.Label, ["pid"] = job.ProcessId, ["started"] = job.Started
        }).ToArray()).ToJsonString());
        Changed?.Invoke(chat);
    }

    internal JsonObject Start(string chatId, string shell, string command, string? name, string directory, JsonObject? environment)
    {
        var chat = chats.FirstOrDefault(c => c.Id == chatId && !c.IsRemote && !c.Archived && !c.IsDeleting)
            ?? throw new IOException("Run background commands from an active Vibe Harder agent chat.");
        var jobs = Pending(store, chat);
        if (jobs.Length >= 10) throw new IOException("This chat already has ten background commands running.");
        if (command.Length == 0) throw new IOException("Enter a command.");
        if (!Path.IsPathFullyQualified(shell) || !File.Exists(shell)) throw new IOException("The shell was not found: " + shell);
        if (!Directory.Exists(directory)) throw new IOException("The working directory was not found: " + directory);
        if (Launcher() is not { } launcher) throw new IOException("The vh command line was not found beside Vibe Harder.");
        var agent = workspaces.FirstOrDefault(w => w.Id == chat.WorkspaceId) is { } owner ? runtime(chat, owner).Agent : null;
        var id = BackgroundCommand.NewId();
        var folder = BackgroundCommand.Folder(store.DirectoryPath, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(BackgroundCommand.JobPath(folder), new JsonObject { ["chatId"] = chat.Id, ["shell"] = shell, ["command"] = command, ["cwd"] = directory }.ToJsonString());
        File.WriteAllText(BackgroundCommand.OutputPath(store.DirectoryPath, id), "");
        var start = Launch(launcher.Arguments.Length == 0 ? Runner(launcher.File) : launcher.File, [.. launcher.Arguments, BackgroundCommand.JobCommand, folder]);
        start.WorkingDirectory = directory;
        // The job sees the environment of the agent's shell that asked for it.
        if (environment is not null)
        {
            start.Environment.Clear();
            foreach (var (key, value) in environment) if (value?.GetValue<string>() is { } text) start.Environment[key] = text;
        }
        using var process = Process.Start(start) ?? throw new IOException("The background command did not start.");
        if (agent is not null) agents[id] = new(agent);
        var label = (name ?? command).ReplaceLineEndings(" ").Trim();
        Save(chat, [.. jobs, new BackgroundJob(id, label.Length > 240 ? label[..240] : label, process.Id, process.StartTime.ToUniversalTime().Ticks)]);
        return new JsonObject { ["id"] = id, ["output"] = BackgroundCommand.OutputPath(store.DirectoryPath, id) };
    }

    // Linux jobs leave the app's session and cgroup, as agents do, so stopping the app or a
    // memory-hungry job does not take the other with it.
    private static ProcessStartInfo Launch(string file, string[] arguments)
    {
        ProcessStartInfo start;
        if (OperatingSystem.IsLinux())
        {
            var command = "exec " + string.Join(' ', new[] { file }.Concat(arguments).Select(a => "'" + a.Replace("'", "'\\''") + "'"));
            start = new ProcessStartInfo(File.Exists("/usr/bin/setsid") ? "/usr/bin/setsid" : "/bin/sh");
            if (start.FileName != "/bin/sh") start.ArgumentList.Add("/bin/sh");
            start.ArgumentList.Add("-c"); start.ArgumentList.Add(Hosts.LinuxAgentCommand(command));
        }
        else
        {
            start = new ProcessStartInfo(file);
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
        }
        start.UseShellExecute = false; start.CreateNoWindow = true;
        return start;
    }

    // Windows cannot replace a running executable, so jobs run a copy of vh and updates can
    // install while they run. A framework-dependent build needs the files beside it and runs in place.
    private string Runner(string vh)
    {
        if (!OperatingSystem.IsWindows() || File.Exists(Path.ChangeExtension(vh, ".dll"))) return vh;
        var info = new FileInfo(vh);
        var copy = Path.Combine(store.DirectoryPath, "background", "runner", $"{info.Length}-{info.LastWriteTimeUtc.Ticks}", Path.GetFileName(vh));
        if (File.Exists(copy)) return copy;
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(vh, copy + ".tmp", overwrite: true);
        File.Move(copy + ".tmp", copy, overwrite: true);
        return copy;
    }

    // A job that already finished is left for Refresh, which delivers its result.
    internal JsonObject Stop(string chatId, string id)
    {
        var chat = chats.FirstOrDefault(c => c.Id == chatId && !c.IsRemote) ?? throw new IOException("That chat was not found.");
        var jobs = Pending(store, chat);
        if (jobs.FirstOrDefault(job => job.Id == id) is not { } job) return new JsonObject { ["id"] = id, ["stopped"] = false };
        if (BackgroundCommand.ExitCode(store.DirectoryPath, id) is not null) return new JsonObject { ["id"] = id, ["stopped"] = false, ["finished"] = true };
        Kill(job);
        agents.TryRemove(id, out _);
        Save(chat, jobs.Where(j => j.Id != id));
        return new JsonObject { ["id"] = id, ["stopped"] = true };
    }

    // Ends a deleted chat's jobs; nothing would show or stop them afterwards.
    internal static void EndAll(Store store, Chat chat)
    {
        foreach (var job in Pending(store, chat)) Kill(job);
        if (IsWaiting(store, chat)) store.Setting(Key(chat), "[]");
    }

    // A recorded process, unless its id now belongs to another process. Linux start times move
    // with the wall clock, so there the job's own command line identifies it.
    private static Process? Find(BackgroundJob job)
    {
        try
        {
            var process = Process.GetProcessById(job.ProcessId);
            var same = OperatingSystem.IsLinux()
                ? File.ReadAllText($"/proc/{job.ProcessId}/cmdline").Contains(job.Id, StringComparison.Ordinal) && !File.ReadAllText($"/proc/{job.ProcessId}/stat").Split(") ").LastOrDefault()?.StartsWith('Z') == true
                : Math.Abs(process.StartTime.ToUniversalTime().Ticks - job.Started) < TimeSpan.TicksPerSecond;
            if (!process.HasExited && same) return process;
            process.Dispose();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
        return null;
    }
    private static void Kill(BackgroundJob job)
    {
        using var process = Find(job);
        try { process?.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { AppDiagnostics.Record("Stop background command", error); }
    }

    internal async Task Run(CancellationToken token)
    {
        using var timer = new PeriodicTimer(Interval);
        try { do { await Refresh(token); } while (await timer.WaitForNextTickAsync(token)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task Refresh(CancellationToken token, Func<Chat, Workspace, PendingInput, Task>? send = null)
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            foreach (var chat in chats.Where(c => !c.IsRemote && IsWaiting(store, c)).ToArray())
            {
                if (token.IsCancellationRequested) return;
                var jobs = Pending(store, chat);
                // A chat that is gone or archived no longer wants its commands.
                if (!chats.Contains(chat) || chat.Archived || chat.IsDeleting)
                {
                    foreach (var job in jobs) { Kill(job); agents.TryRemove(job.Id, out _); }
                    Save(chat, []);
                    continue;
                }
                var ended = jobs.Where(job => BackgroundCommand.ExitCode(store.DirectoryPath, job.Id) is not null || Find(job) is not { } process || Dispose(process)).ToArray();
                if (ended.Length == 0) continue;
                if (workspaces.FirstOrDefault(w => w.Id == chat.WorkspaceId) is not { } owner) continue;
                var current = ended.Any(job => agents.ContainsKey(job.Id)) ? runtime(chat, owner).Agent : null;
                var inputs = ended.Where(job => !(agents.TryGetValue(job.Id, out var started) && started.TryGetTarget(out var agent) && ReferenceEquals(agent, current)))
                    .Select(job => new PendingInput(Message(job), []) { Automated = true }).ToArray();
                foreach (var input in inputs) chat.QueuedInputs.Add(input);
                if (inputs.Length > 0) store.Save(chat);
                Save(chat, jobs.Except(ended));
                await store.FlushAsync();
                foreach (var job in ended) agents.TryRemove(job.Id, out _);
                if (inputs.Length == 0) continue;
                if (chat.NeedsLogin || chat.InterruptedInput is not null || store.Setting("closed:" + owner.Id) == "1") continue;
                // A running turn takes the result now, as Claude's own background notifications do.
                // Results the agent does not accept wait in the queue for the turn to end.
                if (chat.Busy)
                {
                    var running = runtime(chat, owner);
                    foreach (var input in inputs) if (await running.Steer(input)) running.RemoveQueued(input);
                    continue;
                }
                if (chat.QueuedInputs.Count != inputs.Length) continue;
                if (send is not null) { await send(chat, owner, inputs[0]); continue; }
                var active = runtime(chat, owner);
                if (!active.IsPreparing && !active.IsConfiguring) await active.SendQueuedNow(inputs[0], waitForCompletion: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        { AppDiagnostics.Record("Check background commands", error); }
        finally { refreshing = false; }
    }
    private static bool Dispose(Process process) { process.Dispose(); return false; }

    private string Message(BackgroundJob job)
    {
        var output = BackgroundCommand.OutputPath(store.DirectoryPath, job.Id);
        var tail = BackgroundCommand.Tail(output);
        var state = BackgroundCommand.ExitCode(store.DirectoryPath, job.Id) is { } code
            ? $"Background command {job.Id} ({job.Label}) exited with code {code}."
            : $"Background command {job.Id} ({job.Label}) ended without an exit code.";
        return $"{state} Output: {output}" + (tail.Length == 0 ? "" : $"\n\n```\n{tail}\n```");
    }

    // Output of jobs that ended a week ago or more.
    internal void RemoveOldOutput()
    {
        var root = Path.Combine(store.DirectoryPath, "background");
        if (!Directory.Exists(root)) return;
        var running = chats.SelectMany(chat => Pending(store, chat)).Select(job => job.Id).ToHashSet();
        foreach (var folder in Directory.EnumerateDirectories(root))
            try
            {
                if (BackgroundCommand.ValidId(Path.GetFileName(folder)) && !running.Contains(Path.GetFileName(folder)) && Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow.AddDays(-7)) Directory.Delete(folder, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
