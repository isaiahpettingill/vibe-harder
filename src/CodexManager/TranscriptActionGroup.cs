using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;

namespace CodexManager;

public sealed class TranscriptActionGroup : StackPanel
{
    internal const int PageSize = 12;
    private IReadOnlyList<Message> messages;
    private readonly IDataTemplate? template;
    private readonly StackPanel details = new() { Margin = new(12, 0, 0, 0) };
    private readonly StackPanel pages = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly IconButton previous = new() { Name = "PreviousActions", Icon = "chevron-left", Label = "Previous actions" };
    private readonly IconButton next = new() { Name = "NextActions", Icon = "chevron-right", Label = "Next actions" };
    private readonly TextBlock range = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button toggle;
    private Message[] displayed = [];
    private int page;
    private bool attached;
    internal bool IsExpanded => messages[0].ActionGroupExpanded;
    public static bool IsAction(object? item) => item is Message { Role: "tool" or "thought" or "plan" };
    public TranscriptActionGroup(IReadOnlyList<Message> messages, IDataTemplate? template)
    {
        this.messages = messages; this.template = template;
        toggle = new Button { Name = "ToggleActionGroup", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        toggle.Click += (_, _) => { if (IsExpanded) Collapse(); else Expand(); };
        previous.Click += (_, _) => ShowMember((page - 1) * PageSize);
        next.Click += (_, _) => ShowMember((page + 1) * PageSize);
        pages.Children.Add(previous); pages.Children.Add(range); pages.Children.Add(next);
        Children.Add(toggle); Children.Add(pages); Children.Add(details);
        AttachedToVisualTree += (_, _) => { attached = true; Refresh(); };
        DetachedFromVisualTree += (_, _) => { attached = false; displayed = []; details.Children.Clear(); };
        Refresh();
    }
    public void Expand() { messages[0].ActionGroupExpanded = true; Refresh(); }
    internal void Collapse(bool refresh = true)
    {
        messages[0].ActionGroupExpanded = false;
        page = 0;
        foreach (var message in displayed) MessageView.ResetActionExpansion(message);
        if (refresh) Refresh();
    }
    internal void Replace(IReadOnlyList<Message> nextMessages) { messages = nextMessages; Refresh(); }
    internal void ShowMember(int index)
    {
        var targetPage = Math.Clamp(index, 0, messages.Count - 1) / PageSize;
        if (targetPage != page)
        {
            foreach (var message in displayed) MessageView.ResetActionExpansion(message);
            page = targetPage;
        }
        Expand();
    }
    private void Refresh()
    {
        var expanded = IsExpanded;
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(AppIcons.Create(expanded ? "chevron-down" : "chevron-right", 10));
        label.Children.Add(new TextBlock { Text = $"Actions & thinking ({messages.Count})", FontSize = 11, Classes = { "muted" } });
        toggle.Content = label;
        details.IsVisible = expanded;
        pages.IsVisible = expanded && messages.Count > PageSize;
        if (!expanded || !attached) { displayed = []; details.Children.Clear(); return; }
        page = Math.Min(page, (messages.Count - 1) / PageSize);
        var start = page * PageSize;
        var count = Math.Min(PageSize, messages.Count - start);
        previous.IsEnabled = page > 0;
        next.IsEnabled = start + count < messages.Count;
        range.Text = $"{start + 1}–{start + count} of {messages.Count}";
        var visible = new Message[count];
        for (var i = 0; i < count; i++) visible[i] = messages[start + i];
        if (displayed.SequenceEqual(visible)) return;
        // Preserve the visible prefix when a streaming group grows on this page.
        var keep = 0;
        while (keep < displayed.Length && keep < visible.Length && ReferenceEquals(displayed[keep], visible[keep])) keep++;
        while (details.Children.Count > keep) details.Children.RemoveAt(details.Children.Count - 1);
        displayed = visible;
        for (var i = keep; i < visible.Length; i++)
        {
            var message = visible[i];
            var child = template?.Build(message) ?? new MessageView { Message = message };
            child.DataContext = message; details.Children.Add(child);
        }
    }
}
