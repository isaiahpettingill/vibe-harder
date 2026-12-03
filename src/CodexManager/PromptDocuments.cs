using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;

namespace CodexManager;

internal sealed record PromptDocumentTarget(string Id, string Title, Func<string> Read, Action<string> Write, Action OpenChat);

internal sealed class PromptDocuments(Store? store = null, bool forcePopover = false)
{
    private sealed record Draft(PromptDocumentTarget Target, TextEditor Editor, TabItem Tab)
    {
        public string? SavedText { get; set; }
    }
    private readonly List<Draft> drafts = [];
    private readonly HashSet<string> loaded = [];
    private TabControl? tabs;
    private Control? panel;
    private Window? window;
    private Flyout? popover;
    internal event Action? Changed;

    internal void Bind(ChatComposer composer, Func<PromptDocumentTarget?> target)
    {
        void Refresh()
        {
            var current = target();
            composer.PopOutPrompt.IsEnabled = current is not null;
            composer.OpenPromptDocuments.Children.Clear();
            composer.OpenPromptDocumentList.IsVisible = false;
            if (current is null) return;
            Restore(current);
            var number = 0;
            foreach (var draft in drafts.Where(d => d.Target.Id == current.Id))
            {
                var row = new Button { Name = "OpenPromptDocument", Content = $"Prompt {++number} · Open in editor",
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                row.Click += (_, _) => Show(draft, composer.PopOutPrompt);
                composer.OpenPromptDocuments.Children.Add(row);
            }
            composer.OpenPromptDocumentList.IsVisible = number > 0;
        }
        composer.RefreshPromptDocuments = Refresh;
        composer.PopOutPrompt.Click += (_, _) =>
        {
            if (target() is not { } chat) return;
            var text = chat.Read();
            var existing = drafts.LastOrDefault(d => d.Target.Id == chat.Id && (string.IsNullOrEmpty(text) || d.Editor.Text == text));
            if (existing is not null) { Show(existing, composer.PopOutPrompt); return; }
            var draft = Add(chat, text);
            chat.Write("");
            Show(draft, composer.PopOutPrompt);
        };
        composer.AttachedToVisualTree += (_, _) => { Changed += Refresh; Refresh(); };
        composer.DetachedFromVisualTree += (_, _) => Changed -= Refresh;
        Refresh();
    }

    private TabControl Tabs => tabs ??= new TabControl { Name = "PromptDocumentTabs" };
    private static string StorageKey(string id) => "promptDocuments:" + id;
    private void Restore(PromptDocumentTarget target)
    {
        if (store is null || !loaded.Add(target.Id)) return;
        try
        {
            if (JsonNode.Parse(store.Setting(StorageKey(target.Id)) ?? "[]") is JsonArray saved)
                foreach (var node in saved.OfType<JsonValue>())
                    if (node.TryGetValue<string>(out var text)) Add(target, text, restore: true);
        }
        catch (System.Text.Json.JsonException error) { AppDiagnostics.Record("Restore prompt documents", error); }
    }

    private void Persist(string id) => store?.Setting(StorageKey(id), new JsonArray(drafts.Where(d => d.Target.Id == id)
        .Select(d => (JsonNode)JsonValue.Create(d.Editor.Text)!).ToArray()).ToJsonString());

    private Draft Add(PromptDocumentTarget target, string text, bool restore = false)
    {
        var editor = new TextEditor { Name = "PromptDocumentEditor", Text = text, WordWrap = true, ShowLineNumbers = true, FontFamily = new FontFamily("monospace") };
        var chat = new IconButton { Name = "PromptDocumentChatLink", Icon = "chat", IconSize = 12, Label = "Go to chat: " + target.Title };
        var label = new TextBlock { Text = target.Title, MaxWidth = 165, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { label, chat } };
        var tab = new TabItem { Header = header, Content = editor };
        var draft = new Draft(target, editor, tab);
        chat.Click += (_, _) => { Select(draft); popover?.Hide(); target.OpenChat(); };
        drafts.Add(draft);
        Tabs.Items.Add(tab);
        editor.TextChanged += (_, _) => Persist(target.Id);
        if (!restore) { Persist(target.Id); Changed?.Invoke(); }
        return draft;
    }

    private void Save(Draft draft)
    {
        var existing = draft.Target.Read();
        if (!string.IsNullOrEmpty(existing) && existing != draft.Editor.Text && !drafts.Any(d => d.Target.Id == draft.Target.Id && d.Editor.Text == existing))
            Add(draft.Target, existing);
        draft.Target.Write(draft.Editor.Text);
        draft.SavedText = draft.Editor.Text;
    }

    private void Show(Draft draft, Control anchor)
    {
        var top = TopLevel.GetTopLevel(anchor);
        if (top is null) return;
        if (!forcePopover && top is Window owner && !OperatingSystem.IsAndroid() && !OperatingSystem.IsBrowser())
        {
            if (window is null)
            {
                var editorWindow = new Window { Title = "Prompt editor", Width = 800, Height = 580, MinWidth = 360, MinHeight = 300,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = EditorPanel() };
                window = editorWindow;
                editorWindow.Closed += (_, _) => { editorWindow.Content = null; window = null; };
                editorWindow.Show(owner);
            }
            else
            {
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
            }
        }
        else if (popover is null)
        {
            var content = EditorPanel();
            content.Width = Math.Clamp(top.Bounds.Width - 42, 220, 750);
            content.Height = Math.Clamp(top.Bounds.Height * .6, 180, 550);
            var flyout = new Flyout { Content = content, Placement = PlacementMode.Top };
            popover = flyout;
            FlyoutBase.SetAttachedFlyout(anchor, flyout);
            flyout.Closed += (_, _) => { flyout.Content = null; popover = null; FlyoutBase.SetAttachedFlyout(anchor, null); };
            FlyoutBase.ShowAttachedFlyout(anchor);
        }
        Select(draft);
    }

    private void Select(Draft draft)
    {
        Tabs.SelectedItem = draft.Tab;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(Tabs.SelectedItem, draft.Tab) && (window?.IsActive == true || popover?.IsOpen == true))
                draft.Editor.TextArea.Focus();
        }, DispatcherPriority.Loaded);
    }

    private Control EditorPanel()
    {
        if (panel is not null) return panel;
        var save = new Button { Name = "SavePromptDocument", Content = "Load into prompt" };
        var add = new IconButton { Icon = "add", Label = "New prompt tab" };
        var close = new IconButton { Icon = "remove", Label = "Close prompt tab" };
        Draft? Active() => drafts.FirstOrDefault(d => d.Tab == Tabs.SelectedItem);
        save.Click += (_, _) => { if (Active() is { } draft) { Save(draft); popover?.Hide(); } };
        add.Click += (_, _) => { if (Active() is { } draft) Select(Add(draft.Target, "")); };
        close.Click += (_, _) =>
        {
            if (Active() is not { } draft) return;
            if (draft.SavedText != draft.Editor.Text && draft.Editor.Text.Length > 0) Save(draft);
            drafts.Remove(draft); Tabs.Items.Remove(draft.Tab); Persist(draft.Target.Id); Changed?.Invoke();
            if (drafts.Count == 0) { window?.Close(); popover?.Hide(); }
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { save, add, close } };
        var root = new DockPanel { Margin = new Thickness(8), LastChildFill = true };
        DockPanel.SetDock(actions, Dock.Top);
        root.Children.Add(actions); root.Children.Add(Tabs);
        root.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.S || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 || Active() is not { } draft) return;
            Save(draft); e.Handled = true;
        }, RoutingStrategies.Tunnel);
        return panel = root;
    }
}
