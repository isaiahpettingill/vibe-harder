using Avalonia.Controls;
using Avalonia.Media;

namespace CodexManager;

internal sealed class HookIndicatorPanel : Expander
{
    protected override Type StyleKeyOverride => typeof(Expander);
    private readonly StackPanel rows = new() { Spacing = 8 };
    private string[] displayed = [];

    internal HookIndicatorPanel()
    {
        Name = "HookPanel";
        IsVisible = false;
        Content = new ScrollViewer { Content = rows, MaxHeight = 150, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    internal void ShowHooks(string[] hooks)
    {
        if (displayed.SequenceEqual(hooks)) return;
        displayed = hooks;
        IsVisible = hooks.Length > 0;
        Header = AppIcons.Label("schedule", $"Waiting for hooks ({hooks.Length})");
        rows.Children.Clear();
        foreach (var hook in hooks)
            rows.Children.Add(new StackPanel { Spacing = 2, Children =
            {
                new TextBlock { Text = $"Trigger: {hook}", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold },
                new SelectableTextBlock { Text = HookWaits.Prompt(hook), TextWrapping = TextWrapping.Wrap }
            } });
    }
}
