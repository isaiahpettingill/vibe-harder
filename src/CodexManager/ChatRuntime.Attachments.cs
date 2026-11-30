using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexManager;

// Attachments reach the agent as files it can open, not as contents in the prompt: every
// attachment is given by path, and images also go inline to agents that accept them. A file
// picked on this machine keeps its own path; other attachments, and anything for a WSL
// workspace, are copied to a temporary folder the agent can read.
public sealed partial class ChatRuntime
{
    private bool supportsImages;
    private void ReadPromptCapabilities(JsonElement init) =>
        supportsImages = init.TryGetProperty("agentCapabilities", out var caps) && caps.TryGetProperty("promptCapabilities", out var prompt)
            && prompt.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.True;

    private async Task<List<JsonObject>> PromptContent(string text, IEnumerable<Attachment> attachments)
    {
        var content = new List<JsonObject>();
        if (!string.IsNullOrEmpty(text)) content.Add(RpcJson.Object(("type", "text"), ("text", text)));
        foreach (var attachment in attachments)
        {
            // An image the agent can see still comes with its path, so the agent can also move or copy the file.
            if (attachment.IsImage && supportsImages) content.Add(attachment.ToContent());
            content.Add(RpcJson.Object(("type", "text"), ("text", "Attached file: " + await Task.Run(() => AttachmentPath(attachment)))));
        }
        return content;
    }

    private async Task SaveToolImages(AcpToolCall call, JsonElement update)
    {
        foreach (var block in ToolOutputImages.Blocks(update).Take(16))
        {
            if (call.ImageFiles.Count >= 8 || lifetime.IsCancellationRequested) return;
            if (ToolOutputImages.Read(block) is not { } image) continue;
            try
            {
                var saved = await Task.Run(() =>
                {
                    var bytes = AttachmentFiles.Bytes(image);
                    if (!ToolOutputImages.HasImageHeader(image.MimeType, bytes)) return default;
                    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                    if (call.ImageFiles.ContainsKey(hash)) return default;
                    return (Hash: hash, Path: AttachmentPath(image, bytes));
                }, lifetime.Token);
                if (saved.Hash is not null && saved.Path is not null) call.ImageFiles.TryAdd(saved.Hash, saved.Path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or OperationCanceledException)
            { if (!lifetime.IsCancellationRequested) AppDiagnostics.Record("Save generated tool image", error); }
        }
    }

    private string AttachmentPath(Attachment attachment, byte[]? decoded = null)
    {
        if (!workspace.IsWsl && AttachmentFiles.LocalPath(attachment) is { } local) return local;
        if (!workspace.IsWsl) return AttachmentFiles.WriteCopy(attachment, decoded);
        var linux = "/tmp/vibe-harder/attachments/" + Guid.NewGuid().ToString("N")[..12] + "/" + AttachmentFiles.SafeName(attachment.Name);
        var windows = @"\\wsl.localhost\" + workspace.Distro + linux.Replace('/', '\\');
        Directory.CreateDirectory(Path.GetDirectoryName(windows)!);
        File.WriteAllBytes(windows, decoded ?? AttachmentFiles.Bytes(attachment));
        return linux;
    }
}
