using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexManager.Cli;

// Claude's background commands, run by the app instead of the agent (see BackgroundCommand).
public static partial class Program
{
    // Claude Code runs this before Bash, PowerShell and task tool calls in Vibe Harder sessions.
    // It never fails the call: anything unexpected leaves the call to Claude Code.
    private static async Task<int> ClaudeHook()
    {
        try
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            if (JsonNode.Parse(await stdin.ReadToEndAsync()) is not JsonObject input) return 0;
            var chatId = Environment.GetEnvironmentVariable("VIBE_HARDER_CHAT_ID");
            if (string.IsNullOrWhiteSpace(chatId) || Environment.ProcessPath is not { } vh) return 0;
            JsonObject? answer;
            if (BackgroundCommand.TaskId(input) is { } id)
            {
                // Only this chat's jobs; any other id is left to the tool.
                var profile = CliPipe.DataDirectory;
                var job = BackgroundCommand.JobPath(BackgroundCommand.Folder(profile, id));
                if (!File.Exists(job) || JsonNode.Parse(await File.ReadAllTextAsync(job))?["chatId"]?.GetValue<string>() != chatId) return 0;
                if (BackgroundCommand.Stops(input))
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var stopped = await CliPipe.Request(profile, new JsonObject { ["method"] = "job/stop", ["chatId"] = chatId, ["jobId"] = id }, timeout.Token);
                    answer = BackgroundCommand.Answer(stopped?["stopped"]?.GetValue<bool>() == true ? $"Stopped background command {id}." : JobStatus(profile, id));
                }
                else answer = BackgroundCommand.Answer(JobStatus(profile, id));
            }
            else answer = BackgroundCommand.Guarded(ClaudeSettings(input["cwd"]?.GetValue<string>())) ? null : BackgroundCommand.Reroute(input, vh);
            if (answer is not null) Console.Write(answer.ToJsonString());
        }
        catch (Exception error) when (error is IOException or JsonException or RemoteOperationException or OperationCanceledException or InvalidOperationException or FormatException or UnauthorizedAccessException) { }
        return 0;
    }

    // The settings files Claude Code reads that can hold deny rules or turn on its sandbox. A file
    // that does not parse counts as covering every call.
    private static IEnumerable<JsonNode?> ClaudeSettings(string? cwd)
    {
        var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } config ? config
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        var files = new List<string> { Path.Combine(home, "settings.json"),
            OperatingSystem.IsWindows() ? @"C:\Program Files\ClaudeCode\managed-settings.json"
            : OperatingSystem.IsMacOS() ? "/Library/Application Support/ClaudeCode/managed-settings.json" : "/etc/claude-code/managed-settings.json" };
        for (var folder = string.IsNullOrEmpty(cwd) ? null : new DirectoryInfo(cwd); folder is not null; folder = folder.Parent)
            files.AddRange([Path.Combine(folder.FullName, ".claude", "settings.json"), Path.Combine(folder.FullName, ".claude", "settings.local.json")]);
        foreach (var file in files.Where(File.Exists))
        {
            JsonNode? settings;
            try { settings = JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
            catch (JsonException) { settings = new JsonObject { ["sandbox"] = new JsonObject { ["enabled"] = true } }; }
            yield return settings;
        }
    }

    private static string JobStatus(string profile, string id)
    {
        var output = BackgroundCommand.OutputPath(profile, id);
        var tail = BackgroundCommand.Tail(output);
        var state = BackgroundCommand.ExitCode(profile, id) is { } code
            ? $"Background command {id} exited with code {code}."
            : $"Background command {id} is still running.";
        return $"{state} Output is in {output}" + (tail.Length == 0 ? "." : $"; it ends with:\n{tail}");
    }

    private static async Task<int> RunInBackground(Arguments args, string? hostName, bool json)
    {
        if (hostName is not null) throw new UsageException("Background commands run on this computer.");
        var shell = args.Option("--shell") ?? throw new UsageException("Missing --shell.");
        var command = Decode(args.Option("--command") ?? throw new UsageException("Missing --command."));
        var name = args.Option("--name") is { } encoded ? Decode(encoded) : null;
        var chatId = Environment.GetEnvironmentVariable("VIBE_HARDER_CHAT_ID");
        if (string.IsNullOrWhiteSpace(chatId)) throw new IOException($"Run {BackgroundCommand.RunCommand} from inside a Vibe Harder agent chat.");
        var environment = new JsonObject();
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            if (variable.Key is string key && variable.Value is string value) environment[key] = value;
        var request = new JsonObject
        {
            ["method"] = "job/start", ["chatId"] = chatId, ["shell"] = shell, ["command"] = command, ["name"] = name,
            ["cwd"] = Environment.CurrentDirectory, ["environment"] = environment
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await CliPipe.Request(CliPipe.DataDirectory, request, timeout.Token);
        if (json) return Print(result);
        Console.WriteLine($"Command running in background with ID: {result?["id"]}. Output is being written to: {result?["output"]}. Check on it with TaskOutput. If this session stops before it finishes, Vibe Harder will resume the chat with its result.");
        return 0;
    }
    private static string Decode(string encoded) => Encoding.UTF8.GetString(Convert.FromBase64String(encoded));

    // Runs one job for the app, outside both the agent and the app, so it survives either
    // restarting. The shell writes the output file; the exit code is written last.
    private static async Task<int> RunJob(string folder)
    {
        var job = JsonNode.Parse(await File.ReadAllTextAsync(BackgroundCommand.JobPath(folder)))!.AsObject();
        var shell = job["shell"]!.GetValue<string>();
        var start = new ProcessStartInfo(shell) { WorkingDirectory = job["cwd"]!.GetValue<string>(), UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in BackgroundCommand.ShellArguments(shell)) start.ArgumentList.Add(argument);
        start.Environment[BackgroundCommand.CommandVariable] = job["command"]!.GetValue<string>();
        start.Environment[BackgroundCommand.OutputVariable] = Path.Combine(folder, "output.log");
        int code;
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("The shell did not start.");
            await process.WaitForExitAsync();
            code = process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            await File.AppendAllTextAsync(Path.Combine(folder, "output.log"), error.Message + Environment.NewLine);
            code = 127;
        }
        var exit = Path.Combine(folder, "exit-code");
        await File.WriteAllTextAsync(exit + ".tmp", code.ToString(CultureInfo.InvariantCulture));
        File.Move(exit + ".tmp", exit, overwrite: true);
        return 0;
    }
}
