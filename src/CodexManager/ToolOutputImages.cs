using System.Text.Json;

namespace CodexManager;

internal static class ToolOutputImages
{
    private const int MaxImageBytes = 20 * 1024 * 1024;

    internal static IEnumerable<JsonElement> Blocks(JsonElement update)
    {
        if (Array(update, "content") is { } content)
            foreach (var item in content.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("content", out var inner) && IsImage(inner)) yield return inner;
        if (update.TryGetProperty("rawOutput", out var output) && output.ValueKind == JsonValueKind.Object)
        {
            var result = output.TryGetProperty("result", out var wrapped) ? wrapped : output;
            if (Array(result, "content") is { } blocks)
                foreach (var item in blocks.EnumerateArray())
                    if (IsImage(item)) yield return item;
        }
    }

    internal static JsonElement? Array(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array ? items : null;

    internal static bool IsImage(JsonElement value) => Text(value, "type") == "image";

    internal static Attachment? Read(JsonElement block)
    {
        var mime = Text(block, "mimeType");
        var extension = mime switch { "image/png" => "png", "image/jpeg" => "jpg", "image/webp" => "webp", "image/gif" => "gif", _ => null };
        if (extension is null || Text(block, "data") is not { Length: > 0 } data || data.Length > (MaxImageBytes + 2) / 3 * 4) return null;
        return new Attachment("generated-image." + extension, mime!, data, Binary: true);
    }

    internal static bool HasImageHeader(string mime, ReadOnlySpan<byte> data) => mime switch
    {
        "image/png" => data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => data.StartsWith(new byte[] { 255, 216, 255 }),
        "image/gif" => data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8),
        "image/webp" => data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8),
        _ => false
    };

    private static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;
}
