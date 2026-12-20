using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace CodexManager.Tests;

public class TranscriptGroupingTests
{
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(37, 25)]
    [InlineData(141, 117)]
    public void LargeActionGroupsPageSearchResultsAndCollapseWhenScrolledAway(int actions, int hit)
    {
        var messages = new ObservableCollection<Message>(new[] { new Message { Role = "user", Text = "Request" } }
            .Concat(Enumerable.Range(0, actions).Select(i => new Message { Role = "thought", Text = "Action " + i }))
            .Concat(Enumerable.Range(0, 35).Select(i => new Message { Role = "assistant", Text = "Response " + i })));
        var list = new ListBox { ItemsSource = messages, ItemsPanel = new FuncTemplate<Panel?>(() => new TranscriptPanel()), ItemTemplate = new FuncDataTemplate<Message>((m, _) => new MessageView { Message = m }) };
        var window = new Window { Content = list, Width = 600, Height = 475 }; window.Show();
        try
        {
            window.UpdateLayout();
            var group = Assert.Single(list.GetVisualDescendants().OfType<TranscriptActionGroup>());
            group.Expand(); window.UpdateLayout();
            Assert.Contains(group.GetVisualDescendants().OfType<MessageView>(), v => v.Message == messages[1]);
            Assert.DoesNotContain(group.GetVisualDescendants().OfType<MessageView>(), v => v.Message == messages[hit + 1]);
            var panel = (TranscriptPanel)list.ItemsPanelRoot!;
            panel.RevealMessage(hit + 1); window.UpdateLayout();
            group = Assert.Single(list.GetVisualDescendants().OfType<TranscriptActionGroup>());
            Assert.True(Assert.Single(group.GetVisualDescendants().OfType<MessageView>(), v => v.Message == messages[hit + 1]).IsExpandedOutput);
            Assert.DoesNotContain(group.GetVisualDescendants().OfType<MessageView>(), v => v.Message == messages[1]);
            var selected = Assert.Single(group.GetVisualDescendants().OfType<MessageView>(), v => v.Message == messages[hit + 1]);
            messages.Insert(actions + 1, new Message { Role = "tool", Text = "New streamed action" });
            window.UpdateLayout();
            Assert.Contains(selected, group.GetVisualDescendants().OfType<MessageView>());
            list.Scroll!.Offset = new Vector(0, list.Scroll.Extent.Height - list.Scroll.Viewport.Height);
            window.UpdateLayout();
            Assert.False(messages[1].ActionGroupExpanded);
            Assert.False(messages[hit + 1].OutputExpanded);
            list.Scroll.Offset = default; window.UpdateLayout();
            group = Assert.Single(list.GetVisualDescendants().OfType<TranscriptActionGroup>());
            Assert.Empty(group.GetVisualDescendants().OfType<MessageView>());
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void GroupsAreLazyNestedExpandableAndSearchRevealsTheirMembers()
    {
        var messages = new ObservableCollection<Message>
        {
            new() { Role = "user", Text = "Request" },
            new() { Role = "thought", Text = "Reasoning" },
            new() { Role = "tool", Text = "A tool result" },
            new() { Role = "thought", Text = "More reasoning" },
            new() { Role = "assistant", Text = "Answer" }
        };
        var list = new ListBox { ItemsSource = messages, ItemsPanel = new FuncTemplate<Panel?>(() => new TranscriptPanel()), ItemTemplate = new FuncDataTemplate<Message>((m, _) => new MessageView { Message = m }) };
        TranscriptPanel.SetShowProgress(list, true);
        var window = new Window { Content = list, Width = 600, Height = 650 }; window.Show();
        try
        {
            window.UpdateLayout();
            var group = Assert.Single(list.GetVisualDescendants().OfType<TranscriptActionGroup>());
            Assert.Empty(group.GetVisualDescendants().OfType<MessageView>());
            group.Expand(); window.UpdateLayout();
            Assert.Equal(3, group.GetVisualDescendants().OfType<MessageView>().Count());
            Assert.All(group.GetVisualDescendants().OfType<MessageView>(), v => Assert.False(v.IsExpandedOutput));
            Assert.Empty(group.GetVisualDescendants().OfType<ChatMarkdown>());
            var panel = (TranscriptPanel)list.ItemsPanelRoot!;
            panel.RevealMessage(2); window.UpdateLayout();
            group = Assert.Single(list.GetVisualDescendants().OfType<TranscriptActionGroup>());
            Assert.True(group.GetVisualDescendants().OfType<MessageView>().Single(v => v.Message == messages[2]).IsExpandedOutput);
            Assert.Single(group.GetVisualDescendants().OfType<ChatMarkdown>());
            group.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToggleActionGroup").RaiseEvent(new(Button.ClickEvent));
            window.UpdateLayout(); Assert.Empty(group.GetVisualDescendants().OfType<MessageView>());
            Assert.Equal(messages.Count, list.ItemCount);
        }
        finally { window.Close(); }
    }
}
