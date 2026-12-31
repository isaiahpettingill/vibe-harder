using System.Text.RegularExpressions;

namespace CodexManager;

internal static partial class PullRequestCreation
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    // Also inside a command substitution, as in url=$(gh pr create ...).
    [GeneratedRegex(@"(?:^|[\n;&|(`])\s*(?:command\s+)?gh\s+(?:(?:--repo|-R)\s+\S+\s+)?pr\s+create(?:\s|$)", Options)]
    private static partial Regex Shell();

    // Python wrappers often use an argv array to pass a multiline PR body safely.
    [GeneratedRegex("""(?:^|[\n;])\s*subprocess\.(?:run|check_call|check_output|Popen)\(\s*(?:args\s*=\s*)?\[\s*["']gh["']\s*,\s*["']pr["']\s*,\s*["']create["']\s*[,\]]""", Options)]
    private static partial Regex Python();

    [GeneratedRegex(@"\A(?:[A-Za-z0-9_.-]+:\s*|mcp__[A-Za-z0-9_.-]+__)?(?:create_pull_request|createPullRequest|pull_request_create)\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Tool();

    [GeneratedRegex(@"https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/pull/[1-9][0-9]*", Options | RegexOptions.IgnoreCase)]
    private static partial Regex PullRequestUrl();

    internal static bool IsCommand(string text) => Shell().IsMatch(text) || Python().IsMatch(text);
    internal static bool IsTool(string name) => Tool().IsMatch(name.Trim());
    internal static string[] Urls(string text) => PullRequestUrl().Matches(text).Select(match => match.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
