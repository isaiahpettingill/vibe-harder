using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexManager;

internal static class OpenCodeRecovery
{
    private static readonly string[] StorageFailures = ["failed to execute statement", "could not execute statement", "database is locked", "database table is locked", "sqlite_busy", "sqlite_locked"];
    private static readonly string[] PermanentStorageFailures = ["sqlite_full", "sqlite_corrupt", "sqlite_readonly", "sqlite_ioerr", "sqlite_constraint", "database or disk is full", "no space left", "disk i/o error", "readonly database", "read-only database", "database disk image is malformed", "no such table", "constraint failed"];

    internal static bool CanReconnect(AgentProvider provider, Exception error)
    {
        if (provider != AgentProvider.OpenCode || AgentProviders.IsAuthenticationError(error)) return false;
        if (error is not IOException and not RegexMatchTimeoutException || error is AcpException { Code: -32602 }) return false;
        var details = Descriptions(error).ToArray();
        if (details.Any(AgentProviders.AuthenticationText)) return false;
        return details.Any(IsRegexTimeout) || !details.Any(text => ContainsAny(text, PermanentStorageFailures)) &&
            details.Any(text => ContainsAny(text, StorageFailures));
    }

    private static bool IsRegexTimeout(string text) => ContainsAny(text, ["regexmatchtimeoutexception", "regextimeouterror"]) ||
        ContainsAny(text, ["regex", "regular expression"]) && ContainsAny(text, ["timed out", "timeout exceeded", "timeout expired", "time limit exceeded"]);

    private static bool ContainsAny(string text, string[] terms) => terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Descriptions(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            yield return current.Message;
            if (current is RegexMatchTimeoutException) yield return nameof(RegexMatchTimeoutException);
            if (current is AcpException acp)
                foreach (var detail in Details(acp.Error, 0)) yield return detail;
        }
    }

    private static IEnumerable<string> Details(JsonElement value, int depth)
    {
        if (depth > 6) yield break;
        if (value.ValueKind == JsonValueKind.String) yield return value.GetString()!;
        if (value.ValueKind != JsonValueKind.Object) yield break;
        foreach (var property in value.EnumerateObject())
            if (property.Name is "data" or "error" or "details" or "cause" or "code" or "name" or "type" or "message" or "reason")
                foreach (var detail in Details(property.Value, depth + 1)) yield return detail;
    }
}
