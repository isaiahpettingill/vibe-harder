using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexManager;

internal sealed record QueuedMessageActions(Func<Task> Remove, Func<Control, Task> Edit, Func<Task> Steer, Func<Task> SendNow);

// One row of the composer's queued messages, shared by the desktop chat pane and the remote view.
internal static class QueuedMessageRows
{
    internal static Grid Row(PendingInput input, bool canSteer, QueuedMessageActions actions, string steerName = "SteerQueued")
    {
        var row = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto,Auto"), Margin = new Thickness(2) };
        row.Children.Add(new TextBlock { Text = input.Text.Length > 0 ? CodexAsyncQuestions.Display(input.Text) : $"{input.Attachments.Length} attachments", TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 });
        void Action(int column, string icon, string label, Func<Task> action, string? name = null, bool visible = true)
        {
            var button = new IconButton { Icon = icon, Label = label, Name = name, IsVisible = visible };
            button.Click += async (_, _) => { button.IsEnabled = false; try { await action(); } finally { button.IsEnabled = true; } };
            Grid.SetColumn(button, column); row.Children.Add(button);
        }
        Action(1, "remove", "Remove queued message", actions.Remove);
        Action(2, "edit", "Edit queued message", () => actions.Edit(row), "EditQueued");
        Action(3, "steer", "Steer current turn (when supported by ACP)", actions.Steer, steerName, canSteer);
        Action(4, "send", "Send now (interrupt current turn)", actions.SendNow);
        return row;
    }

    // A host from before queue recovery edits the text in place.
    internal static void EditInPlace(Control anchor, string text, Func<string, Task> save)
    {
        var popup = new Flyout();
        var input = new TextBox { Text = text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinWidth = 240, MaxWidth = 420, MaxHeight = 200 };
        var confirm = new Button { Content = "Save" };
        confirm.Click += async (_, _) => { confirm.IsEnabled = false; try { await save(input.Text ?? ""); popup.Hide(); } finally { confirm.IsEnabled = true; } };
        popup.Content = new StackPanel { Spacing = 8, Children = { input, confirm } }; popup.ShowAt(anchor); input.Focus();
    }
}

internal static class RemoteQueue
{
    // The host keeps queued attachments; placeholders only carry their count to the client.
    internal static PendingInput[] Read(JsonNode result) => (result["queue"]?.AsArray() ?? []).OfType<JsonNode>().Select(item =>
        new PendingInput(item["text"]?.GetValue<string>() ?? "",
            Enumerable.Range(0, item["attachments"]?.GetValue<int>() ?? 0).Select(i => new Attachment("Attachment " + (i + 1), "application/octet-stream", "")).ToArray())
        { Id = item["id"]!.GetValue<string>() }).ToArray();

    internal static IReadOnlySet<string> Features(JsonNode list) =>
        (list["features"] as JsonArray)?.Select(f => f is JsonValue value && value.TryGetValue<string>(out var name) ? name : null).OfType<string>().ToHashSet() ?? [];

    // A queued message read whole from the host, with its attachments, to edit in the composer.
    internal static PendingInput Recovered(JsonNode result) =>
        new(result["text"]?.GetValue<string>() ?? "", result["attachments"]?.Deserialize(StoreJsonContext.Default.AttachmentArray) ?? []);
}
