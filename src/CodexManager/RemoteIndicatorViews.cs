using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexManager;

internal static class RemoteIndicatorViews
{
    internal static void ShowScheduled(ChatComposer composer, int count, IReadOnlyList<RemoteScheduledIndicator> scheduled)
    {
        composer.ScheduledItems.Children.Clear();
        composer.ScheduledPanel.IsVisible = count > 0;
        composer.ScheduledPanel.Header = $"Scheduled sends ({count})";
        foreach (var send in scheduled)
        {
            var timing = GitHubWorkflowRun.Parse(send.WorkflowUrl) is { } run
                ? $"{(send.Waiting ? "Waiting for" : "Finished:")} {run.Repository} · #{run.Id}"
                : send.Due?.ToLocalTime().ToString("g") ?? "";
            if (send.CheckFailed) timing += " · Can't check run; verify GitHub CLI access on the host";
            composer.ScheduledItems.Children.Add(new StackPanel { Children =
            {
                new TextBlock { Text = send.Preview, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = timing, TextWrapping = TextWrapping.Wrap, FontSize = 11, Classes = { "muted" } }
            } });
        }
    }
}
