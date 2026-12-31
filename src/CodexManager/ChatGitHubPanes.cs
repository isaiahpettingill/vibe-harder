using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexManager;

// What a chat's pull request and issue rows can do. A missing action hides its button.
internal sealed record ChatGitHubActions(
    Func<Uri, Task> Open,
    Func<ChatPullRequest, Control, Task>? EditMergePrompt = null,
    Func<ChatPullRequest, Task>? DismissPullRequest = null,
    Func<ChatIssue, Task>? HideIssue = null);

// The pull request and issue panes above the composer, shared by the desktop chat pane and
// the remote view so local and paired chats show the same rows and actions.
internal static class ChatGitHubPanes
{
    internal static void ShowPullRequests(StackPanel pane, IReadOnlyList<string> waits, IReadOnlyList<ChatPullRequest> requests, ChatGitHubActions actions)
    {
        pane.Children.Clear();
        foreach (var url in waits)
        {
            var reference = url["https://github.com/".Length..].Replace("/pull/", " #", StringComparison.Ordinal);
            var label = new TextBlock { Text = "Waiting for checks · " + reference, TextWrapping = TextWrapping.Wrap };
            var row = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6 };
            row.Children.Add(AppIcons.Create("schedule", 14));
            Grid.SetColumn(label, 1); row.Children.Add(label);
            pane.Children.Add(Link(row, url, url, actions.Open));
        }
        foreach (var request in requests)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
            row.Children.Add(Link(Label(MainView.PullRequestIcon(request), request.Url, request.Title), request.Url, request.Url + (request.State == "CLOSED" ? " · Closed" : ""), actions.Open));
            if (request.State == "OPEN" && actions.EditMergePrompt is { } edit)
            {
                var prompt = new IconButton { Name = "MergePrompt", Icon = "terminal", Label = request.MergePrompt is null ? "Set prompt to run after merge" : "Edit prompt to run after merge" };
                prompt.Click += async (_, _) => await edit(request, prompt);
                Grid.SetColumn(prompt, 1); row.Children.Add(prompt);
            }
            if (request.State is "CLOSED" or "MERGED" && actions.DismissPullRequest is { } dismiss)
                Action(row, "DismissPullRequest", "Dismiss pull request", () => dismiss(request));
            pane.Children.Add(row);
        }
    }

    internal static void ShowIssues(StackPanel pane, IReadOnlyList<ChatIssue> issues, ChatGitHubActions actions)
    {
        pane.Children.Clear();
        foreach (var issue in issues)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
            var icon = AppIcons.Create(issue.State == "CLOSED" ? "issue-closed" : "issue-opened");
            row.Children.Add(Link(Label(icon, issue.Url, issue.Title), issue.Url, issue.Url + (issue.State == "CLOSED" ? " · Closed" : ""), actions.Open));
            if (actions.HideIssue is { } hide) Action(row, "HideIssue", "Hide issue", () => hide(issue));
            pane.Children.Add(row);
        }
    }

    private static Grid Label(Control icon, string url, string title)
    {
        var label = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6 };
        label.Children.Add(icon);
        var text = new TextBlock { Text = "#" + url[(url.LastIndexOf('/') + 1)..] + " · " + title, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(text, 1); label.Children.Add(text);
        return label;
    }

    private static Button Link(Control content, string url, string tip, Func<Uri, Task> open)
    {
        var link = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 2) };
        ToolTip.SetTip(link, tip);
        link.Click += async (_, _) => await open(new Uri(url));
        return link;
    }

    private static void Action(Grid row, string name, string label, Func<Task> action)
    {
        var button = new IconButton { Name = name, Icon = "remove", Label = label };
        button.Click += async (_, _) => { button.IsEnabled = false; try { await action(); } finally { button.IsEnabled = true; } };
        Grid.SetColumn(button, 1); row.Children.Add(button);
    }

    // The desktop asks in a dialog; a phone or browser, which has no owner window, in a flyout.
    // The editor closes only once the prompt is saved, so a failed save keeps what was typed.
    internal static async Task EditMergePrompt(Window? owner, Control anchor, ChatPullRequest request, Func<string?, Task<bool>> save)
    {
        var input = new TextBox { Name = "MergePromptInput", Text = request.MergePrompt ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 140 };
        var confirm = new Button { Name = "SaveMergePrompt", Content = "Save", Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel" };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, confirm } };
        if (owner is null)
        {
            var popup = new Flyout();
            cancel.Click += (_, _) => popup.Hide();
            confirm.Click += async (_, _) => { confirm.IsEnabled = false; try { if (await save(input.Text)) popup.Hide(); } finally { confirm.IsEnabled = true; } };
            popup.Content = new StackPanel { Width = 300, Spacing = 8, Children = { new TextBlock { Text = "Prompt after PR merge", FontSize = 14 }, input, buttons } };
            popup.ShowAt(anchor); input.Focus();
            return;
        }
        var dialog = new Window { Title = "Prompt after PR merge", Width = 520, Height = 360, MinWidth = 360, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        confirm.Click += async (_, _) => { confirm.IsEnabled = false; try { if (await save(input.Text)) dialog.Close(); } finally { confirm.IsEnabled = true; } };
        cancel.Click += (_, _) => dialog.Close();
        Grid.SetRow(input, 1); Grid.SetRow(buttons, 2);
        dialog.Content = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new Thickness(16), RowSpacing = 12, Children =
        {
            new TextBlock { Text = "Send this prompt to this chat when the PR merges. If a turn is running, the prompt waits in the queue. Clear the prompt to remove it.", TextWrapping = TextWrapping.Wrap },
            input, buttons
        } };
        dialog.Opened += (_, _) => input.Focus();
        await dialog.ShowDialog(owner);
    }
}
