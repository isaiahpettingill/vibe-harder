using System.Text;

namespace CodexManager;

public sealed record MobileSharedFile(string Name, string? ContentType, Func<Stream> OpenRead);

public sealed record MobileShare(string Text, IReadOnlyList<Attachment> Files)
{
    public static async Task<MobileShare> Read(string? text, IReadOnlyList<MobileSharedFile> files, CancellationToken token)
    {
        if (files.Count > 32) throw new IOException("Share up to 32 files at a time.");
        text ??= "";
        var remaining = AttachmentFiles.MaximumBytes - Encoding.UTF8.GetByteCount(text);
        if (remaining < 0) throw new IOException("Shared items must total 20 MB or less.");
        var attachments = new List<Attachment>(files.Count);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            await using var stream = file.OpenRead();
            var attachment = await AttachmentFiles.Read(AttachmentFiles.SafeName(file.Name), stream, remaining, file.ContentType, token);
            remaining -= attachment.Binary ? attachment.Data.Length / 4 * 3 - (attachment.Data.EndsWith("==") ? 2 : attachment.Data.EndsWith('=') ? 1 : 0)
                : Encoding.UTF8.GetByteCount(attachment.Data);
            attachments.Add(attachment);
        }
        if (attachments.Count == 0 && string.IsNullOrWhiteSpace(text)) throw new IOException("The other app did not include any shareable content.");
        return new(text, attachments);
    }
}
