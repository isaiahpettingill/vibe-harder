using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexManager;

public sealed record SlashCommand(string Name, string Description, string? Hint)
{
    public override string ToString() => "/" + Name + (Hint is null ? "" : "  " + Hint) + " — " + Description;
    public static IReadOnlyList<SlashCommand> Read(JsonElement update) => SharedCatalog<SlashCommand>.Get(update.GetProperty("availableCommands").EnumerateArray()
        .Where(c => c.TryGetProperty("name", out var n) && !string.IsNullOrWhiteSpace(n.GetString()))
        .Select(c => new SlashCommand(c.GetProperty("name").GetString()!, c.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
            c.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object && input.TryGetProperty("hint", out var hint) ? hint.GetString() : null)));
    internal static IReadOnlyList<SlashCommand> ReadRemote(JsonNode result) => SharedCatalog<SlashCommand>.Get(result["commandOptions"] is JsonArray detailed
        ? detailed.Select(c => new SlashCommand(c!["name"]!.GetValue<string>(), c["description"]?.GetValue<string>() ?? "", c["hint"]?.GetValue<string>()))
        : result["commands"]?.AsArray().Select(c => new SlashCommand(c!.GetValue<string>().TrimStart('/'), "", null)) ?? []);
    public static IReadOnlyList<SlashCommand> Match(IReadOnlyList<SlashCommand> commands, string text) =>
        text.StartsWith('/') && !text.Any(char.IsWhiteSpace) ? commands.Where(c => c.Name.StartsWith(text[1..], StringComparison.OrdinalIgnoreCase)).ToArray() : [];
}
