using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.XUnit;

namespace CodexManager.Tests;

public class TranscriptOutlineTests
{
    private const int Total = 1000;
    private static readonly Message[] Chat = Enumerable.Range(0, Total).Select(i => new Message { Id = "m" + i, Sequence = i, Role = i % 2 == 0 ? "user" : "assistant", Text = "Message " + i }).ToArray();
    private static readonly TranscriptOutline Outline = new("chat", Chat.Select(m => new OutlineEntry(m.Sequence, m.Role, m.Text.Length, 0)).ToArray());
    // Fresh objects, as a page read from the store or the host would be.
    private static Message[] Page(int from, int count) => Chat.Skip(from).Take(count).Select(m => new Message { Id = m.Id, Sequence = m.Sequence, Role = m.Role, Text = m.Text }).ToArray();
    private static ListBox Create(IEnumerable<Message> messages) => new()
    {
        ItemsSource = messages,
        ItemsPanel = new FuncTemplate<Panel?>(() => new TranscriptPanel()),
        ItemTemplate = new FuncDataTemplate<Message>((m, _) => new TextBlock { Text = m!.Text, Height = 60 })
    };

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public async Task ScrollbarSpansTheWholeChatAndDraggingLoadsThatPartWithoutJumping()
    {
        var list = Create(Page(Total - 64, 64));
        TranscriptPanel.SetOutline(list, Outline);
        var requests = new List<HistoryRequest>();
        var navigation = new TranscriptNavigation(list, new IconButton(), () => true, request =>
        {
            requests.Add(request);
            var visible = list.Items.OfType<Message>().ToArray();
            var page = request.Around is { } around ? Page(Math.Max(0, around - 32), 64)
                : request.Newer ? Page(visible[^1].Sequence + 1, 32) : Page(Math.Max(0, visible[0].Sequence - 32), 32);
            TranscriptNavigation.ReplacePage(list, request.Around is null ? HistoryWindow.Navigate(visible, page, request.Newer) : page);
            return Task.CompletedTask;
        });
        var window = new Window { Content = list, Width = 600, Height = 400 }; window.Show();
        try
        {
            var panel = (TranscriptPanel)list.ItemsPanelRoot!;
            panel.FollowEnd(); window.UpdateLayout();
            var scroll = list.Scroll!;
            // Only 64 of 1000 rows are loaded, yet the scrollbar spans the whole chat.
            Assert.InRange(scroll.Extent.Height, Total * 60 * 0.8, Total * 60 * 1.25);
            Assert.InRange(scroll.Offset.Y, scroll.Extent.Height - scroll.Viewport.Height - 1, scroll.Extent.Height);

            // A streaming row can grow without paging or losing the bottom anchor.
            var newest = (Control)Assert.Single(list.GetRealizedContainers(), row => row.DataContext is Message { Sequence: Total - 1 });
            var text = Assert.IsType<TextBlock>(((ContentControl)newest).Presenter!.Child);
            var beforeGrowth = scroll.Extent.Height;
            text.Height += 100;
            window.UpdateLayout();
            Assert.Equal(beforeGrowth + 100, scroll.Extent.Height);
            Assert.Empty(requests);
            Assert.InRange(scroll.Offset.Y, scroll.Extent.Height - scroll.Viewport.Height - 1, scroll.Extent.Height);

            // Scrolling up asks for older messages while loaded ones are still on screen.
            for (var step = 0; step < 40 && requests.Count == 0; step++) { scroll.Offset = new Vector(0, scroll.Offset.Y - 150); window.UpdateLayout(); await Task.Delay(10); }
            Assert.Contains(requests, r => !r.Newer && r.Around is null);
            Assert.NotEmpty(list.GetRealizedContainers());
            // Let that page load settle; scrolling while a page is still loading is ignored.
            for (var i = 0; i < 5; i++) { await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background); window.UpdateLayout(); }

            // Dragging the thumb to the middle loads the messages there, and the view stays put.
            var middle = scroll.Extent.Height / 2;
            scroll.Offset = new Vector(0, middle); window.UpdateLayout();
            for (var wait = 0; wait < 100 && !requests.Any(r => r.Around is not null); wait++) await Task.Delay(20);
            window.UpdateLayout();
            var around = Assert.Single(requests, r => r.Around is not null).Around!.Value;
            Assert.InRange(around, Total / 2 - 100, Total / 2 + 100);
            Assert.InRange(scroll.Offset.Y, middle - scroll.Viewport.Height, middle + scroll.Viewport.Height);
            var shown = list.GetRealizedContainers().Select(c => c.DataContext).OfType<Message>().Select(m => m.Sequence).ToArray();
            Assert.Contains(shown, s => Math.Abs(s - around) < 40);
        }
        finally { window.Close(); }
    }
    // Wheel-sized steps: one row, a few rows, and a screenful at a time.
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(40)]
    [InlineData(150)]
    [InlineData(400)]
    public async Task ScrollingUpInStepsShowsEveryMessageWithoutSkipping(double step)
    {
        var list = Create(Page(Total - 64, 64));
        TranscriptPanel.SetOutline(list, Outline);
        _ = new TranscriptNavigation(list, new IconButton(), () => true, request =>
        {
            var visible = list.Items.OfType<Message>().ToArray();
            var page = request.Newer ? Page(visible[^1].Sequence + 1, 20) : Page(Math.Max(0, visible[0].Sequence - 20), Math.Min(20, visible[0].Sequence));
            TranscriptNavigation.ReplacePage(list, HistoryWindow.Navigate(visible, page, request.Newer));
            return Task.CompletedTask;
        });
        var window = new Window { Content = list, Width = 600, Height = 400 }; window.Show();
        try
        {
            ((TranscriptPanel)list.ItemsPanelRoot!).FollowEnd(); window.UpdateLayout();
            var scroll = list.Scroll!; var seen = new HashSet<int>();
            // What is actually on screen, not just realized rows kept warm above it.
            void Record()
            {
                foreach (var container in list.GetRealizedContainers())
                    if (container.DataContext is Message message && container.Bounds.Bottom > 0 && container.Bounds.Top < scroll.Viewport.Height) seen.Add(message.Sequence);
            }
            Record();
            for (var turn = 0; turn < 4000 && !seen.Contains(0); turn++)
            {
                scroll.Offset = new Vector(0, scroll.Offset.Y - step); window.UpdateLayout();
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background); window.UpdateLayout();
                Record();
            }
            var missing = Enumerable.Range(0, Total).Except(seen).ToArray(); Assert.True(missing.Length == 0, $"missing {missing.Length}: {string.Join(",", missing.Take(30))} seen0={seen.Contains(0)}");
        }
        finally { window.Close(); }
    }
    // Turns of a question, a long run of tool calls (one collapsed row), and an answer.
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(5)]
    [InlineData(30)]
    public async Task ScrollingThroughActionHeavyHistoryNeverShowsBlankSpace(int actionsPerTurn)
    {
        var chat = Enumerable.Range(0, 60).SelectMany(turn => new[] { "user" }.Concat(Enumerable.Repeat("tool", actionsPerTurn)).Append("assistant"))
            .Select((role, i) => new Message { Id = "x" + i, Sequence = i, Role = role, Text = role + " " + i }).ToArray();
        var outline = new TranscriptOutline("actions", chat.Select(m => new OutlineEntry(m.Sequence, m.Role, m.Text.Length, 0)).ToArray());
        Message[] Fresh(IEnumerable<Message> messages) => messages.Select(m => new Message { Id = m.Id, Sequence = m.Sequence, Role = m.Role, Text = m.Text }).ToArray();
        var list = Create(Fresh(HistoryWindow.Last(chat, CodexManager.Chat.HistoryPageSize)));
        TranscriptPanel.SetOutline(list, outline);
        _ = new TranscriptNavigation(list, new IconButton(), () => true, request =>
        {
            var visible = list.Items.OfType<Message>().ToArray();
            var page = request.Newer ? HistoryWindow.First(chat.Where(m => m.Sequence > visible[^1].Sequence).ToArray(), HistoryWindow.PageSize)
                : HistoryWindow.Last(chat.Where(m => m.Sequence < visible[0].Sequence).ToArray(), HistoryWindow.PageSize);
            TranscriptNavigation.ReplacePage(list, HistoryWindow.Navigate(visible, Fresh(page), request.Newer));
            return Task.CompletedTask;
        });
        var window = new Window { Content = list, Width = 600, Height = 400 }; window.Show();
        try
        {
            ((TranscriptPanel)list.ItemsPanelRoot!).FollowEnd(); window.UpdateLayout();
            var scroll = list.Scroll!; var worst = 0.0;
            for (var turn = 0; turn < 3000 && scroll.Offset.Y > 0; turn++)
            {
                scroll.Offset = new Vector(0, scroll.Offset.Y - 150); window.UpdateLayout();
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background); window.UpdateLayout();
                // How much of the view no row covers.
                double covered = 0, reached = 0;
                foreach (var row in list.GetRealizedContainers().Select(c => c.Bounds).Where(b => b.Bottom > 0 && b.Top < scroll.Viewport.Height).OrderBy(b => b.Top))
                {
                    var top = Math.Max(Math.Max(0, row.Top), reached); var bottom = Math.Min(scroll.Viewport.Height, row.Bottom);
                    if (bottom > top) covered += bottom - top;
                    reached = Math.Max(reached, bottom);
                }
                worst = Math.Max(worst, scroll.Viewport.Height - covered);
            }
            Assert.True(scroll.Offset.Y == 0, "did not reach the top");
            Assert.True(worst < 60, $"up to {worst:0} px of the view was blank");
        }
        finally { window.Close(); }
    }
}
