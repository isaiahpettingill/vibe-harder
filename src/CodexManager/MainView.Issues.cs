using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexManager;

public partial class MainView
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Message, object> scannedIssueTools = new();
    internal const string HideIssuesKey = "hideChatIssues";
    private string issueSignature = "";
    private void UpdateIssuePane()
    {
        if (current is { IsRemote: false } chat)
        {
            ChatIssues.Load(store, chat);
            foreach (var message in chat.Messages.Where(m => m.Role == "tool" && m.Text.Contains("*completed*", StringComparison.Ordinal)))
            {
                if (scannedIssueTools.TryGetValue(message, out _)) continue;
                scannedIssueTools.Add(message, new object());
                if (AcpToolCall.FromText(message.Text).UpdatedGitHubIssues() is { } change)
                    foreach (var url in change.Urls) ChatIssues.Add(store, chat, url);
            }
        }
        var requests = store.Setting(HideIssuesKey) == "1" ? [] : current?.Issues.Where(p => !p.Dismissed).ToArray() ?? [];
        var signature = current?.Id + "\n" + string.Join("\n", requests.Select(p => p.ToString()));
        if (signature == issueSignature) return;
        issueSignature = signature;
        IssueScroll.IsVisible = requests.Length > 0;
        ChatGitHubPanes.ShowIssues(IssuePane, requests, GitHubActions(current));
    }
}
