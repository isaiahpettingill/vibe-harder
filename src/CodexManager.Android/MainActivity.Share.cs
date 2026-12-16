using Android.Provider;
using ShareIntent = Android.Content.Intent;
using Uri = Android.Net.Uri;

namespace CodexManager.Android;

public sealed partial class MainActivity
{
    private readonly CancellationTokenSource shareLifetime = new();
    private ShareIntent? pendingShare;
    private MobileShare? sharedContent;
    private string? sharedError;
    private bool readingShare, showingShare;

    private bool QueueShare(ShareIntent? intent)
    {
        if (!IsShare(intent)) return false;
        pendingShare?.Dispose();
        pendingShare = new ShareIntent(intent!);
        return true;
    }

    private static bool IsShare(ShareIntent? intent) => intent?.Action is ShareIntent.ActionSend or ShareIntent.ActionSendMultiple;

    private async void DeliverShare()
    {
        if (shareLifetime.IsCancellationRequested || !HasWindowFocus || appLock is not { Locked: false } ||
            readingShare || showingShare || Content is not MainView view) return;
        if (sharedContent is null && sharedError is null && pendingShare is { } incoming)
        {
            pendingShare = null;
            readingShare = true;
            try { using (incoming) sharedContent = await Task.Run(() => ReadShare(incoming, shareLifetime.Token), shareLifetime.Token); }
            catch (OperationCanceledException) when (shareLifetime.IsCancellationRequested) { return; }
            catch (Exception error) { sharedError = "Could not open shared content: " + error.Message; }
            finally { readingShare = false; }
            if (shareLifetime.IsCancellationRequested || !HasWindowFocus || appLock?.Locked == true) return;
        }
        if (sharedContent is null && sharedError is null) return;
        showingShare = true;
        try { await view.ShowMobileShare(sharedContent, sharedError); }
        finally { sharedContent = null; sharedError = null; showingShare = false; }
        DeliverShare();
    }

    private Task<MobileShare> ReadShare(ShareIntent intent, CancellationToken token)
    {
        var resolver = ContentResolver ?? throw new IOException("Android storage is unavailable.");
        var uris = new Dictionary<string, Uri>(StringComparer.Ordinal);
        void Add(Uri? uri)
        {
            // A sender can grant read access to a content URI, but must never trick
            // this exported activity into reading arbitrary local paths as itself.
            if (uri?.Scheme != "content") return;
            if (uri.Authority == PackageName + ".files" || CheckUriPermission(uri, global::Android.OS.Process.MyPid(),
                global::Android.OS.Process.MyUid(), global::Android.Content.ActivityFlags.GrantReadUriPermission) != global::Android.Content.PM.Permission.Granted)
                throw new IOException("The sending app did not grant access to the shared file.");
            uris.TryAdd(uri.ToString()!, uri);
        }
#pragma warning disable CA1422 // The typed parcelable overloads require API 33.
        if (intent.Action == ShareIntent.ActionSendMultiple)
        {
            if (intent.GetParcelableArrayListExtra(ShareIntent.ExtraStream) is { } streams)
                foreach (var item in streams) Add(item as Uri);
        }
        else Add(intent.GetParcelableExtra(ShareIntent.ExtraStream) as Uri);
#pragma warning restore CA1422
        var text = intent.GetCharSequenceExtra(ShareIntent.ExtraText)?.ToString();
        var clipText = new List<string>();
        if (intent.ClipData is { } clip)
            for (var i = 0; i < clip.ItemCount; i++)
            {
                var item = clip.GetItemAt(i);
                Add(item?.Uri);
                if (string.IsNullOrEmpty(text) && (item?.Text?.ToString() ?? (item?.Uri?.Scheme is "http" or "https" ? item.Uri.ToString() : null)) is { Length: > 0 } excerpt)
                    clipText.Add(excerpt);
            }
        if (uris.Count > 32) throw new IOException("Share up to 32 files at a time.");
        var files = uris.Values.Select((uri, i) =>
        {
            token.ThrowIfCancellationRequested();
            var mime = resolver.GetType(uri) ?? (uris.Count == 1 ? intent.Type : null);
            string? name = null;
            using (var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName], null, null, null))
                if (cursor?.MoveToFirst() == true && cursor.GetColumnIndex(IOpenableColumns.DisplayName) is >= 0 and var column)
                    name = cursor.GetString(column);
            return new MobileSharedFile(string.IsNullOrWhiteSpace(name) ? $"Attachment {i + 1}" : name, mime,
                () => resolver.OpenInputStream(uri) ?? throw new IOException("The sending app did not provide a readable file."));
        }).ToArray();
        return MobileShare.Read(string.IsNullOrEmpty(text) ? string.Join('\n', clipText.Distinct()) : text, files, token);
    }
}
