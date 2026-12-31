using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CodexManager;

// A command Claude asked to run in the background, run by Vibe Harder instead of the agent
// process so the agent can stop while it runs. Shared by the app and the vh command line:
// the app records and watches jobs, vh rewrites Claude's tool calls and runs each job.
public static class BackgroundCommand
{
    public const string Feature = "backgroundCommands";
    public const string HookCommand = "claude-hook";
    public const string RunCommand = "run-in-background";
    public const string JobCommand = "run-job";
    internal const string Matcher = "Bash|PowerShell|TaskOutput|BashOutput|TaskStop|KillShell";

    public static string NewId() => "vh-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    public static bool ValidId(string? id) => id is { Length: 11 } && id.StartsWith("vh-", StringComparison.Ordinal) && id[3..].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
    public static string Folder(string profile, string id) => Path.Combine(profile, "background", id);
    public static string OutputPath(string profile, string id) => Path.Combine(Folder(profile, id), "output.log");
    public static string ExitPath(string profile, string id) => Path.Combine(Folder(profile, id), "exit-code");
    public static string JobPath(string folder) => Path.Combine(folder, "job.json");

    public static int? ExitCode(string profile, string id) =>
        File.Exists(ExitPath(profile, id)) && int.TryParse(File.ReadAllText(ExitPath(profile, id)).Trim(), out var code) ? code : null;

    // How each shell runs a job: the command and output file come in the environment, and the
    // shell itself writes to the file, so nothing waits on a pipe that a server it starts keeps open.
    // Windows PowerShell would write UTF-16 without the encoding default.
    public const string CommandVariable = "VH_JOB_COMMAND", OutputVariable = "VH_JOB_OUTPUT";
    public static string[] ShellArguments(string shell) =>
        Path.GetFileNameWithoutExtension(shell).ToLowerInvariant() is "pwsh" or "powershell"
            ? ["-NoProfile", "-NonInteractive", "-Command", $"$PSDefaultParameterValues['Out-File:Encoding'] = 'utf8'; try {{ & {{ Invoke-Expression $env:{CommandVariable} }} *>> $env:{OutputVariable} }} catch {{ $_ *>> $env:{OutputVariable}; exit 1 }}; exit $LASTEXITCODE"]
            : ["-c", $"eval \"${CommandVariable}\" </dev/null >>\"${OutputVariable}\" 2>&1"];

    // The end of a job's output, for the message that resumes the chat.
    public static string Tail(string path, int lines = 20, int bytes = 4096)
    {
        if (!File.Exists(path)) return "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > bytes) stream.Seek(-bytes, SeekOrigin.End);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd().Replace("\r\n", "\n").TrimEnd();
        var rows = text.Split('\n');
        return string.Join("\n", rows.Skip(Math.Max(0, rows.Length - lines)));
    }

    // Deny rules and the sandbox still apply in sessions that allow every call, and they read the
    // command Claude Code runs, which the rewrite encodes. Calls such settings could cover keep
    // Claude Code's own handling.
    public static bool Guarded(IEnumerable<JsonNode?> settings) => settings.Any(setting =>
        setting?["sandbox"]?["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var on) && on ||
        setting?["permissions"]?["deny"] is JsonArray deny && deny.Any(rule => rule is JsonValue value && value.TryGetValue<string>(out var text) &&
            (text.StartsWith("Bash", StringComparison.Ordinal) || text.StartsWith("PowerShell", StringComparison.Ordinal))));

    // The PreToolUse answer that hands a background Bash or PowerShell call to Vibe Harder, or
    // null to leave the call alone. The answer allows the call, so only sessions that already
    // allow every call are rerouted; elsewhere the original call keeps Claude Code's approval.
    public static JsonObject? Reroute(JsonObject input, string vh)
    {
        if (input["permission_mode"]?.GetValue<string>() != "bypassPermissions") return null;
        var tool = input["tool_name"]?.GetValue<string>();
        if (tool is not ("Bash" or "PowerShell") || input["tool_input"] is not JsonObject call) return null;
        if (call["run_in_background"] is not JsonValue background || !background.TryGetValue<bool>(out var flag) || !flag) return null;
        if (call["command"]?.GetValue<string>() is not { Length: > 0 } command) return null;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(command));
        var name = call["description"]?.GetValue<string>() is { Length: > 0 } description ? Convert.ToBase64String(Encoding.UTF8.GetBytes(description)) : null;
        var rewritten = (JsonObject)call.DeepClone();
        rewritten["run_in_background"] = false;
        rewritten["command"] = tool == "Bash"
            ? $"{BashQuote(vh.Replace('\\', '/'))} {RunCommand} --shell \"$(cygpath -w \"${{BASH:-$SHELL}}\" 2>/dev/null || printf %s \"${{BASH:-$SHELL}}\")\" --command '{encoded}'{(name is null ? "" : $" --name '{name}'")}"
            : $"& {PowerShellQuote(vh)} {RunCommand} --shell (Get-Process -Id $PID).Path --command '{encoded}'{(name is null ? "" : $" --name '{name}'")}";
        return new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse", ["permissionDecision"] = "allow", ["updatedInput"] = rewritten
            }
        };
    }

    // The job a TaskOutput or TaskStop call names, when it is one of ours.
    public static string? TaskId(JsonObject input)
    {
        if (input["tool_name"]?.GetValue<string>() is not ("TaskOutput" or "BashOutput" or "TaskStop" or "KillShell") || input["tool_input"] is not JsonObject call) return null;
        var id = (call["task_id"] ?? call["shell_id"] ?? call["bash_id"])?.GetValue<string>();
        return ValidId(id) ? id : null;
    }
    public static bool Stops(JsonObject input) => input["tool_name"]?.GetValue<string>() is "TaskStop" or "KillShell";

    // Answers a call on one of our jobs in place of the tool, which does not know the job.
    public static JsonObject Answer(string reason) => new()
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"] = "PreToolUse", ["permissionDecision"] = "deny", ["permissionDecisionReason"] = reason
        }
    };

    // The session settings hook that runs vh on the tool calls above.
    public static JsonObject Hooks(string vh) => new()
    {
        ["PreToolUse"] = new JsonArray(new JsonObject
        {
            ["matcher"] = Matcher,
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = $"\"{vh.Replace('\\', '/')}\" {HookCommand}", ["timeout"] = 30 })
        })
    };

    private static string BashQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";
    private static string PowerShellQuote(string text) => "'" + text.Replace("'", "''") + "'";
}
