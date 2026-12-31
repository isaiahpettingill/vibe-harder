using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexManager;

internal sealed class HookIndicatorPanel : Expander
{
    protected override Type StyleKeyOverride => typeof(Expander);
    private readonly StackPanel rows = new() { Spacing = 8 };
    private string displayed = "";

    internal HookIndicatorPanel()
    {
        Name = "HookPanel";
        IsVisible = false;
        Content = new ScrollViewer { Content = rows, MaxHeight = 150, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    // Hooks the chat waits for, and background commands Vibe Harder runs for it. Commands can
    // be stopped when stop is given.
    internal void ShowHooks(string[] hooks, BackgroundJob[]? commands = null, Func<string, Task>? stop = null)
    {
        commands ??= [];
        var signature = string.Join("\n", hooks) + "\n\n" + string.Join("\n", commands.Select(c => c.Id + " " + c.Label)) + "\n" + (stop is not null);
        if (displayed == signature) return;
        displayed = signature;
        IsVisible = hooks.Length + commands.Length > 0;
        Header = AppIcons.Label("schedule", commands.Length == 0 ? $"Waiting for hooks ({hooks.Length})"
            : hooks.Length == 0 ? $"Background commands ({commands.Length})" : $"Waiting for hooks and commands ({hooks.Length + commands.Length})");
        rows.Children.Clear();
        foreach (var hook in hooks)
            rows.Children.Add(new SelectableTextBlock { Text = $"Trigger: {hook}", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
        foreach (var command in commands)
        {
            var row = new DockPanel();
            if (stop is not null)
            {
                var button = new IconButton { Name = "StopBackgroundCommand", Icon = "stop", IconSize = 11, Label = "Stop background command", VerticalAlignment = VerticalAlignment.Top };
                button.Click += async (_, _) =>
                {
                    button.IsEnabled = false;
                    try { await stop(command.Id); }
                    catch (Exception error) when (error is IOException or InvalidOperationException) { AppDiagnostics.Record("Stop background command", error); }
                    finally { button.IsEnabled = true; }
                };
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
            }
            row.Children.Add(new SelectableTextBlock { Text = $"Running: {command.Label}", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
            rows.Children.Add(row);
        }
    }
}
