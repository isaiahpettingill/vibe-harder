using System.Net;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Threading;
using AvaloniaEdit;
using ColorDocument.Avalonia;
using ColorDocument.Avalonia.DocumentElements;
using ColorTextBlock.Avalonia;
using LiveMarkdown.Avalonia;
using Markdown.Avalonia;

namespace CodexManager;

public sealed class ChatMarkdown : MarkdownScrollViewer
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<CTextBlock, object> decoratedBlocks = new();
    public static readonly StyledProperty<string> TextProperty = AvaloniaProperty.Register<ChatMarkdown, string>(nameof(Text), "");
    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public bool Muted { get; set; }
    public bool RenderMath { get; init; } = true;
    public bool SessionNotice { get; init; }
    private readonly DispatcherTimer renderTimer = new(DispatcherPriority.Background);
    private bool attached, pending;
    // The pinned renderer exposes selection only through its document. This
    // assembly is explicitly rooted for AOT along with its reflection templates.
    private static readonly FieldInfo? DocumentField = typeof(MarkdownScrollViewer).GetField("_document", BindingFlags.Instance | BindingFlags.NonPublic);
    private DocumentElement? Document => DocumentField?.GetValue(this) as DocumentElement;
    internal DocumentElement? SelectionDocument => Document;
    private readonly TouchSelection touchSelection;
    public TouchSelection TouchSelection => touchSelection;
    // Held on a link, a touch opens the link's own menu rather than the message's.
    internal bool HoldsLink { get; private set; }
    static ChatMarkdown() => TextProperty.Changed.AddClassHandler<ChatMarkdown>((view, _) => view.Refresh());
    public ChatMarkdown()
    {
        Engine = new ChatMarkdownEngine();
        SelectionEnabled = true; Focusable = true;
        renderTimer.Tick += (_, _) => FlushRender();
        AttachedToVisualTree += (_, _) => { attached = true; FlushRender(); ScheduleDecoration(); };
        AttachedToVisualTree += (_, _) => AppTheme.Changed += RefreshSyntax;
        DetachedFromVisualTree += (_, _) => { attached = false; renderTimer.Stop(); AppTheme.Changed -= RefreshSyntax; LayoutUpdated -= DecorateAfterLayout; };
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.C && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
            { e.Handled = true; await Copy(true); }
        }, RoutingStrategies.Tunnel);
        // The renderer's own drag selection is for a mouse; a finger drag scrolls, and touch selects by holding.
        AddHandler(PointerPressedEvent, (_, e) => { HoldsLink = false; SelectionEnabled = e.Pointer.Type == PointerType.Mouse; }, RoutingStrategies.Tunnel, true);
        touchSelection = new TouchSelection(this);
        var copy = new MenuItem { Header = "Copy selection with formatting" };
        copy.Click += async (_, _) => await Copy(true);
        var copyMessage = new MenuItem { Name = "CopyMessageMarkdown", Header = "Copy message as Markdown" };
        copyMessage.Click += async (_, _) => await Copy();
        ContextMenu = new ContextMenu { ItemsSource = new[] { copy, copyMessage } };
    }
    private void Refresh()
    {
        pending = true;
        if (!attached || renderTimer.IsEnabled) return;
        // Render after input, and rebuild large streaming replies less often.
        renderTimer.Interval = TimeSpan.FromMilliseconds(Text.Length >= 16_384 ? 100 : 33);
        renderTimer.Start();
    }
    private void FlushRender()
    {
        renderTimer.Stop();
        if (!attached || !pending) return;
        if (Engine is ChatMarkdownEngine engine)
        {
            engine.MathEnabled = RenderMath;
            engine.LinkAgentRules = !this.GetVisualAncestors().OfType<RemoteView>().Any() &&
                this.GetVisualAncestors().OfType<MainView>().FirstOrDefault()?.AgentRuleEditingEnabled == true;
        }
        pending = false; touchSelection.Clear(); Markdown = Text; ScheduleDecoration();
    }
    internal void RefreshRuleLinks()
    {
        Markdown = "";
        Refresh();
    }
    private void ScheduleDecoration()
    {
        LayoutUpdated -= DecorateAfterLayout;
        LayoutUpdated += DecorateAfterLayout;
    }
    private void DecorateAfterLayout(object? sender, EventArgs e)
    {
        LayoutUpdated -= DecorateAfterLayout;
        Decorate();
    }
    private void Decorate()
    {
        var codeBlocks = new List<Border>();
        var placeholders = new List<Border>();
        foreach (var control in this.GetVisualDescendants())
        {
            if (control is Border { Child: null } placeholder && (placeholder.Classes.Contains("ChatImage") || IsDiagram(placeholder))) placeholders.Add(placeholder);
            // Markdown.Avalonia adds scroll viewers after rendering. Let touch
            // panning continue into the transcript when they reach an edge.
            if (control is ScrollViewer scroll) ScrollViewer.SetIsScrollChainingEnabled(scroll, true);
            if (control is Border border && border.Classes.Contains("CodeBlock")) codeBlocks.Add(border);
            if (control is not CTextBlock block) continue;
            if (decoratedBlocks.TryGetValue(block, out _)) continue;
            decoratedBlocks.Add(block, new object());
            block.Bind(CTextBlock.SelectionBrushProperty, this.GetResourceObservable("ChatSelection"));
            if (block.Tag is ChatMarkdownEngine.CodeElement code)
            {
                block.Bind(CTextBlock.FontFamilyProperty, this.GetResourceObservable("CodeFont"));
                block.Bind(CTextBlock.FontSizeProperty, this.GetResourceObservable(Muted ? "ToolFontSize" : "CodeFontSize"));
                block.Bind(CTextBlock.ForegroundProperty, this.GetResourceObservable(Muted ? "AppMuted" : "AppText"));
                Highlight(code);
                continue;
            }
            block.Bind(CTextBlock.FontFamilyProperty, this.GetResourceObservable(Muted ? "CodeFont" : "ChatFont"));
            block.Bind(CTextBlock.FontSizeProperty, this.GetResourceObservable(SessionNotice ? "SessionFontSize" : Muted ? "ToolFontSize" : "ChatFontSize"));
            if (SessionNotice) block.FontStyle = FontStyle.Italic;
            StyleInlineCode(block.Content);
            DecorateLinks(block);
            block.Bind(CTextBlock.ForegroundProperty, this.GetResourceObservable(Muted || SessionNotice ? "AppMuted" : "AppText"));
        }
        foreach (var border in placeholders)
            if (IsDiagram(border)) ShowDiagram(border); else ShowImage(border);
        foreach (var border in codeBlocks)
        {
            if (border.Child is not CTextBlock { Tag: ChatMarkdownEngine.CodeElement code } block) continue;
            border.Child = null;
            border.Bind(Border.BackgroundProperty, this.GetResourceObservable("AppSurface"));
            var copy = new IconButton { Name = "CopyCode", Label = "Copy code", HorizontalAlignment = HorizontalAlignment.Right };
            copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(code.Text); };
            var header = new Grid { ColumnDefinitions = new("*,Auto") };
            header.Children.Add(new TextBlock { Text = code.Language, Margin = new Thickness(8, 4), FontSize = 11 });
            Grid.SetColumn(copy, 1); header.Children.Add(copy);
            var grid = new Grid { RowDefinitions = new("Auto,Auto") };
            grid.Children.Add(header); Grid.SetRow(block, 1); grid.Children.Add(block); border.Child = grid;
        }
    }
    private static bool IsDiagram(Border border) => border.Classes.Contains("MermaidBlock") || border.Classes.Contains("PikchrBlock");
    private static string DiagramLanguage(Border border) => border.Classes.Contains("PikchrBlock") ? "pikchr" : "mermaid";

    private MermaidPresenter Mermaid(string source)
    {
        var presenter = new MermaidPresenter { Text = source, Margin = new Thickness(8) };
        void Use(AvaloniaProperty property, string key) => presenter.Bind(property, this.GetResourceObservable(key));
        Use(MermaidPresenter.FontFamilyProperty, "ChatFont"); Use(MermaidPresenter.NodeLabelFontSizeProperty, "ChatFontSize");
        Use(MermaidPresenter.ForegroundProperty, "AppText"); Use(MermaidPresenter.SecondaryForegroundProperty, "AppMuted");
        Use(MermaidPresenter.NodeFillProperty, "AppBackground"); Use(MermaidPresenter.NodeStrokeProperty, "AppAccent");
        Use(MermaidPresenter.GroupFillProperty, "AppSurface"); Use(MermaidPresenter.GroupHeaderFillProperty, "AppBackground"); Use(MermaidPresenter.GroupStrokeProperty, "AppBorder");
        Use(MermaidPresenter.AccentFillProperty, "AppAccent"); Use(MermaidPresenter.AccentForegroundProperty, "AppOnAccent"); Use(MermaidPresenter.AccentStrokeProperty, "AppAccent");
        Use(MermaidPresenter.LineStrokeProperty, "AppMuted"); Use(MermaidPresenter.ThickLineStrokeProperty, "AppMuted"); Use(MermaidPresenter.DottedLineStrokeProperty, "AppMuted");
        Use(MermaidPresenter.ArrowFillProperty, "AppMuted"); Use(MermaidPresenter.EdgeLabelBackgroundProperty, "AppSurface"); Use(MermaidPresenter.EdgeLabelStrokeProperty, "AppBorder");
        return presenter;
    }

    private void ShowDiagram(Border border)
    {
        var source = border.Tag as string ?? "";
        var language = DiagramLanguage(border);
        var pikchr = language == "pikchr";
        var dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var rendered = new Lazy<Task<string>>(() => DiagramWork(() => DiagramSvg.Render(language, source, dark)));
        var preview = new ContentControl { Margin = new Thickness(8), Content = new LoadingSpinner() };
        // Wide diagrams shrink to the transcript width instead of scrolling inside it.
        var diagram = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, Child = pikchr ? preview : Mermaid(source) };
        var code = new SelectableTextBlock { Text = source, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), IsVisible = false };
        code.Bind(TextBlock.FontFamilyProperty, this.GetResourceObservable("CodeFont"));
        code.Bind(TextBlock.FontSizeProperty, this.GetResourceObservable(Muted ? "ToolFontSize" : "CodeFontSize"));
        var toggle = new IconButton { Name = pikchr ? "PikchrSource" : "MermaidSource", Label = "Show source", Icon = "code" };
        toggle.Click += (_, _) =>
        {
            code.IsVisible = !code.IsVisible; diagram.IsVisible = !code.IsVisible;
            toggle.Label = code.IsVisible ? "Show diagram" : "Show source"; toggle.Icon = code.IsVisible ? "preview" : "code";
        };
        var copy = new IconButton { Name = "CopyDiagramSource", Label = "Copy diagram source" };
        copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(source); };
        var copySvg = new IconButton { Name = "CopyDiagramSvg", Label = "Copy diagram as SVG", Icon = "file-media" };
        copySvg.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            copySvg.IsEnabled = false;
            try { await RichClipboard.SetSvg(clipboard, await rendered.Value); }
            catch (Exception error) when (!AppDiagnostics.IsUnrecoverable(error))
            {
                if (TopLevel.GetTopLevel(copySvg) is not null)
                    new Flyout { Content = new TextBlock { Text = "Could not copy SVG: " + error.Message, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 } }.ShowAt(copySvg);
            }
            finally { copySvg.IsEnabled = true; }
        };
        var header = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto") };
        header.Children.Add(new TextBlock { Text = language, Margin = new Thickness(8, 4), FontSize = 11 });
        Grid.SetColumn(toggle, 1); header.Children.Add(toggle); Grid.SetColumn(copy, 2); header.Children.Add(copy);
        Grid.SetColumn(copySvg, 3); header.Children.Add(copySvg);
        var grid = new Grid { RowDefinitions = new("Auto,Auto,Auto") };
        grid.Children.Add(header); Grid.SetRow(diagram, 1); grid.Children.Add(diagram); Grid.SetRow(code, 2); grid.Children.Add(code);
        border.Bind(Border.BackgroundProperty, this.GetResourceObservable("AppSurface"));
        border.Child = grid;
        if (pikchr) _ = LoadPreview();
        async Task LoadPreview()
        {
            try
            {
                var svg = await rendered.Value;
                var image = await DiagramWork(() => DiagramSvg.Preview(svg));
                preview.Content = new Image { Source = image, Width = image.Size.Width / 2, Stretch = Stretch.Uniform };
            }
            catch (Exception error) when (!AppDiagnostics.IsUnrecoverable(error))
            {
                preview.Content = new TextBlock { Text = "Pikchr: " + error.Message, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
            }
        }
    }
    private static async Task<T> DiagramWork<T>(Func<T> action)
    {
        if (!OperatingSystem.IsBrowser()) return await Task.Run(action);
        await Task.Yield();
        return action();
    }
    private async void ShowImage(Border border)
    {
        if (border.Tag is not ChatImage image) return;
        var status = new TextBlock { Text = "Loading image…", FontSize = 11 };
        status.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("AppMuted"));
        border.Child = status;
        var data = image.Url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
        if (!data)
        {
            ToolTip.SetTip(border, image.Url);
            var open = new MenuItem { Header = "Open image" }; open.Click += async (_, _) => await OpenLink(image.Url);
            var copy = new MenuItem { Header = "Copy image link" };
            copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(image.Url); };
            border.ContextMenu = new ContextMenu { ItemsSource = new[] { open, copy } };
        }
        try
        {
            var bitmap = await ChatImages.Load(image.Url, ImageScope(), ResolveImageFile);
            var view = new Image { Source = bitmap, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxHeight = 480, HorizontalAlignment = HorizontalAlignment.Left };
            Avalonia.Automation.AutomationProperties.SetName(view, image.Alt);
            if (!data)
            {
                view.Cursor = new Cursor(StandardCursorType.Hand);
                view.PointerReleased += async (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) { e.Handled = true; await OpenLink(image.Url); } };
            }
            border.Child = view;
        }
        catch (Exception error)
        {
            status.Text = "Image unavailable: " + (image.Alt.Length > 0 ? image.Alt : data ? "embedded image" : image.Url);
            ToolTip.SetTip(border, (data ? "" : image.Url + "\n") + error.Message);
        }
    }
    // Relative and absolute paths name files on the chat's host, which may be WSL or a remote machine.
    private string ImageScope() =>
        this.GetVisualAncestors().OfType<RemoteView>().FirstOrDefault() is { } remote ? "remote:" + remote.ImageScope
        : this.GetVisualAncestors().OfType<MainView>().FirstOrDefault()?.ImageScope ?? "";
    private Task<string> ResolveImageFile(string target, CancellationToken token) => Dispatcher.UIThread.InvokeAsync(() =>
        this.GetVisualAncestors().OfType<RemoteView>().FirstOrDefault() is { } remote ? remote.DownloadImage(target, token)
        : this.GetVisualAncestors().OfType<MainView>().FirstOrDefault() is { } main ? main.ResolveImageFile(target, token)
        : throw new IOException("Images on this host cannot be opened here."));
    private void Highlight(ChatMarkdownEngine.CodeElement code)
    {
        var syntax = Muted || !AppTheme.SyntaxHighlightingEnabled ? null : code.Syntax;
        AppTheme.StyleSyntax(syntax);
        code.Block.Content = new Avalonia.Collections.AvaloniaList<CInline>(ChatMarkdownEngine.CodeElement.Runs(code.Text, syntax));
    }
    private void RefreshSyntax()
    {
        ScheduleDecoration();
        foreach (var presenter in this.GetVisualDescendants().OfType<MermaidPresenter>()) presenter.InvalidateVisual();
        foreach (var block in this.GetVisualDescendants().OfType<CTextBlock>())
            if (block.Tag is ChatMarkdownEngine.CodeElement code) Highlight(code);
    }
    private void StyleInlineCode(IEnumerable<CInline> inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is CCode code)
            {
                // Selection is painted under ordinary text and then the code's background, so that
                // background is translucent: the selection shows through it and the code stays legible.
                // (Padding would make a decorated span, whose selection is washed over the glyphs.)
                inline.Bind(CInline.ForegroundProperty, this.GetResourceObservable("AppAccent")); inline.Bind(CInline.BackgroundProperty, this.GetResourceObservable("InlineCodeBackground"));
                inline.FontWeight = FontWeight.Normal;
                inline.Bind(CInline.FontFamilyProperty, this.GetResourceObservable("CodeFont"));
            }
            if (inline is CSpan span) StyleInlineCode(span.Content);
        }
    }
    private void DecorateLinks(CTextBlock block)
    {
        var links = new List<(CHyperlink Link, int From, int To)>();
        var offset = 0;
        void Walk(IEnumerable<CInline> content)
        {
            foreach (var inline in content)
            {
                var from = offset;
                if (inline is CSpan span) Walk(span.Content); else offset += inline.AsString().Length;
                if (inline is CHyperlink link)
                {
                    // Handle activation ourselves so a hold can copy without
                    // the renderer also opening the link on pointer release.
                    link.Command = _ => { };
                    links.Add((link, from, offset));
                }
            }
        }
        Walk(block.Content);
        if (links.Count == 0) return;
        CHyperlink? pressed = null;
        string? hoveredTarget = null;
        Point start = default;
        IDisposable? hold = null;
        Point selectionStart = default;
        bool selecting = false;
        CHyperlink? At(Point point)
        {
            var index = block.CalcuatePointerFrom(point.X, point.Y).Index;
            return links.FirstOrDefault(l => index >= l.From && index < l.To).Link;
        }
        void Cancel() { pressed = null; hold?.Dispose(); hold = null; }
        block.AddHandler(PointerPressedEvent, (_, e) =>
        {
            Cancel();
            if (!e.GetCurrentPoint(block).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(block); pressed = At(start);
            if (pressed is null) return;
            var openModifier = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            if (!openModifier && Document is { } document && e.Pointer.Type == PointerType.Mouse)
            {
                selecting = true; selectionStart = e.GetPosition(document.Control);
                document.Select(selectionStart, selectionStart); Focus(); e.Pointer.Capture(block);
            }
            HoldsLink = e.Pointer.Type == PointerType.Touch;
            if (e.Pointer.Type == PointerType.Touch)
                hold = Avalonia.Threading.DispatcherTimer.RunOnce(() =>
                {
                    if (pressed is not { } link) return;
                    Cancel(); ShowCopyMenu([link]);
                }, TimeSpan.FromMilliseconds(500));
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        block.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer.Type == PointerType.Mouse)
            {
                var target = At(e.GetPosition(block))?.CommandParameter;
                if (hoveredTarget != target)
                {
                    hoveredTarget = target;
                    Dispatcher.UIThread.Post(() => { if (hoveredTarget == target) ToolTip.SetTip(block, target); }, DispatcherPriority.Background);
                }
            }
            var delta = e.GetPosition(block) - start;
            if (delta.X * delta.X + delta.Y * delta.Y > 100) Cancel();
            if (selecting && Document is { } document) document.Select(selectionStart, e.GetPosition(document.Control));
        }, RoutingStrategies.Tunnel, true);
        block.PointerExited += (_, _) => { hoveredTarget = null; Dispatcher.UIThread.Post(() => ToolTip.SetTip(block, null), DispatcherPriority.Background); };
        block.AddHandler(PointerReleasedEvent, async (_, e) =>
        {
            var link = pressed; Cancel();
            if (selecting)
            {
                selecting = false;
                if (Document is { } document) document.Select(selectionStart, e.GetPosition(document.Control));
                e.Pointer.Capture(null); e.Handled = true;
                if (!string.IsNullOrWhiteSpace(Document?.GetSelectedText())) link = null;
            }
            if (link?.CommandParameter is { } target && ReferenceEquals(link, At(e.GetPosition(block)))) { e.Handled = true; await OpenLink(target); }
        }, RoutingStrategies.Tunnel, true);
        block.PointerCaptureLost += (_, _) => { selecting = false; Cancel(); };
        block.DetachedFromVisualTree += (_, _) => Cancel();
        void ShowCopyMenu(CHyperlink[] selected)
        {
            var menu = new ContextMenu();
            foreach (var link in selected)
            {
                var copy = new MenuItem { Header = selected.Length == 1 ? "Copy link" : "Copy link: " + link.AsString() };
                copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(link.CommandParameter); };
                menu.Items.Add(copy);
            }
            block.ContextMenu = menu; menu.Open(block);
        }
        block.ContextRequested += (_, e) =>
        {
            var choices = links.AsEnumerable();
            if (e.TryGetPosition(block, out var point))
            {
                var index = block.CalcuatePointerFrom(point.X, point.Y).Index;
                choices = links.Where(l => index >= l.From && index < l.To);
            }
            var selected = choices.ToArray();
            if (selected.Length == 0) return;
            ShowCopyMenu(selected.Select(l => l.Link).ToArray()); e.Handled = true;
        };
    }
    private async Task OpenLink(string target)
    {
        try
        {
            if (AgentRuleLinks.Parse(target) is { } rule)
            {
                if (this.GetVisualAncestors().OfType<RemoteView>().Any() ||
                    this.GetVisualAncestors().OfType<MainView>().FirstOrDefault() is not { } desktop)
                    throw new IOException("Open the rule in Vibe Harder on the desktop that runs Agent Wrangler.");
                await desktop.OpenAgentRule(rule);
                return;
            }
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
            { if (TopLevel.GetTopLevel(this) is { } top) await top.Launcher.LaunchUriAsync(uri); return; }
            if (Uri.TryCreate(target, UriKind.Absolute, out uri) && !uri.IsFile) throw new IOException("Unsupported link type.");
            if (this.GetVisualAncestors().OfType<RemoteView>().FirstOrDefault() is { } remote) await remote.OpenFileLink(target);
            else if (this.GetVisualAncestors().OfType<MainView>().FirstOrDefault() is { } main) await main.OpenFileLink(target);
        }
        catch (Exception error)
        {
            var popup = new Flyout { Content = new TextBlock { Text = "Could not open link: " + error.Message, MaxWidth = 300, TextWrapping = TextWrapping.Wrap } };
            popup.ShowAt(this);
        }
    }
    public async Task Copy(bool selection = false)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        if (!selection) { await clipboard.SetTextAsync(Text); return; }
        if (Document is not { } document) return;
        var selected = SelectedText();
        var plainSelection = this.GetVisualDescendants().OfType<SelectableTextBlock>().FirstOrDefault(b => b.IsEffectivelyVisible && !string.IsNullOrEmpty(b.SelectedText));
        if (plainSelection is not null)
        { selected = plainSelection.SelectedText; await RichClipboard.Set(clipboard, selected, "<pre><code>" + Encode(selected) + "</code></pre>"); return; }
        if (string.IsNullOrEmpty(selected)) return;
        await RichClipboard.Set(clipboard, selected, Html(document, true, selected));
    }
    internal string SelectedText()
    {
        if (Document is not { } document) return "";
        var selected = document.GetSelectedText().TrimEnd('\n');
        var cursor = 0;
        var logicalBlocks = new List<string>();
        // The document renderer repeats wrapped visual lines in GetSelectedText.
        // Selection offsets still refer to the logical text, so replace each
        // rendered block's contribution with that exact range.
        foreach (var block in this.GetVisualDescendants().OfType<CTextBlock>())
        {
            if (block.Selection is not { } range) continue;
            // Math document elements already supplied their source in document order.
            if (SelectionGeometry(block).Any(IsFormulaGeometry))
            {
                var source = SelectedBlockSource(block);
                if (source.Length == 0) continue;
                logicalBlocks.Add(source);
                var sourceIndex = selected.IndexOf(source, cursor, StringComparison.Ordinal);
                if (sourceIndex >= 0) cursor = sourceIndex + source.Length;
                continue;
            }
            var rendered = block.GetSelectedText();
            if (rendered.Length == 0) continue;
            var (from, to) = CopyRange(block, range.From, range.To);
            var logical = block.Text[from..to];
            logicalBlocks.Add(logical);
            var index = selected.IndexOf(rendered, cursor, StringComparison.Ordinal);
            if (index < 0) continue;
            selected = selected[..index] + logical + selected[(index + rendered.Length)..];
            cursor = index + logical.Length;
        }
        return selected.Length == 0 ? string.Join("\n", logicalBlocks) : selected;
    }
    internal static string SelectedBlockSource(CTextBlock block)
    {
        if (block.Selection is not { } range) return "";
        var (from, to) = CopyRange(block, range.From, range.To);
        return block.Text[from..to];
    }

    // The renderer records the leading index even when the pointer hits the trailing half of a glyph.
    // Include its trailing length when translating the selection to clipboard text.
    private static (int From, int To) CopyRange(CTextBlock block, int from, int to)
    {
        from += BeginSelection(block) is { } begin ? TrailingLength(begin) : 0;
        to += EndSelection(block) is { } end ? TrailingLength(end) : 0;
        // Each embedded formula occupies one caret position but adds its full
        // LaTeX source to the logical text. Translate both endpoints for plain and HTML copy.
        var caret = 0;
        var sourceFrom = from;
        var sourceTo = to;
        foreach (var geometry in SelectionGeometry(block))
        {
            caret += geometry.CaretLength;
            if (caret > Math.Max(from, to)) break;
            if (!IsFormulaGeometry(geometry)) continue;
            var extra = geometry.Owner.AsString().Length - geometry.CaretLength;
            if (from >= caret) sourceFrom += extra;
            if (to >= caret) sourceTo += extra;
        }
        return (Math.Clamp(Math.Min(sourceFrom, sourceTo), 0, block.Text.Length), Math.Clamp(Math.Max(sourceFrom, sourceTo), 0, block.Text.Length));
    }

    private static bool IsFormulaGeometry(ColorTextBlock.Avalonia.Geometries.CGeometry geometry) =>
        geometry.Owner is ChatMath.FormulaInline && geometry.CaretLength > 0;

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_metries")]
    private static extern ref List<ColorTextBlock.Avalonia.Geometries.CGeometry> SelectionGeometry(CTextBlock block);
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_beginSelect")]
    private static extern ref ColorTextBlock.Avalonia.TextPointer? BeginSelection(CTextBlock block);
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_endSelect")]
    private static extern ref ColorTextBlock.Avalonia.TextPointer? EndSelection(CTextBlock block);
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "get_TrailingLength")]
    private static extern int TrailingLength(ColorTextBlock.Avalonia.TextPointer pointer);

    public string ExportHtml() => Document is { } document ? Html(document, false, "") : "";
    private static string Html(DocumentElement element, bool selection, string selected)
    {
        if (element.Control is CTextBlock block)
        {
            if (selection && block.Selection is null) return "";
            var (from, to) = selection ? CopyRange(block, block.Selection!.From, block.Selection.To) : (0, int.MaxValue);
            var offset = 0;
            return $"<p style=\"font-family:{Encode(block.FontFamily.Name)};font-size:{block.FontSize}px\">" + string.Concat(block.Content.Select(i => Inline(i, from, to, ref offset))) + "</p>";
        }
        if (element.Control is Border { Tag: ChatImage image })
            return !selection || selected.Contains(image.Url, StringComparison.Ordinal) ? (ChatImages.IsWeb(image.Url) ? $"<img src=\"{Encode(image.Url)}\" alt=\"{Encode(image.Alt)}\">" : "<p>" + Encode(image.Alt.Length > 0 ? image.Alt : image.Url) + "</p>") : "";
        if (element.Control is Border { Tag: string diagram } border && IsDiagram(border))
            return !selection || selected.Contains(diagram, StringComparison.Ordinal) ? $"<pre><code class=\"language-{DiagramLanguage(border)}\">{Encode(diagram)}</code></pre>" : "";
        if (element is ChatMarkdownEngine.CodeElement code)
        {
            var text = selection ? code.Block.GetSelectedText() : code.Text;
            return text.Length == 0 ? "" : "<pre><code>" + Encode(text) + "</code></pre>";
        }
        if (element is ChatMarkdownEngine.CopyableTable table)
        {
            var rows = string.Concat(table.Rows.Select(row => string.Concat(row.Select(cell => Html(cell, selection, selected))))
                .Where(row => row.Length > 0).Select(row => "<tr>" + row + "</tr>"));
            return rows.Length == 0 ? "" : "<table>" + rows + "</table>";
        }
        var body = string.Concat(element.Children.Select(c => Html(c, selection, selected)));
        var tag = element is TableBlockElement ? "table" : element.GetType().Name switch { "TableCellElement" => "td", "ListBlockElement" => "ul", "ListItemElement" => "li", "BlockquoteElement" => "blockquote", _ => "div" };
        return body.Length == 0 ? "" : $"<{tag}>{body}</{tag}>";
    }
    private static string Inline(CInline inline, int from, int to, ref int offset)
    {
        string body;
        if (inline is CSpan span)
        {
            var result = new StringBuilder();
            foreach (var child in span.Content) result.Append(Inline(child, from, to, ref offset));
            body = result.ToString();
        }
        else
        {
            var text = inline.AsString(); var start = Math.Clamp(from - offset, 0, text.Length); var end = Math.Clamp(to - offset, 0, text.Length);
            body = Encode(text[start..Math.Max(start, end)]); offset += text.Length;
        }
        if (inline is CHyperlink link && Uri.TryCreate(link.CommandParameter, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return $"<a href=\"{Encode(uri.AbsoluteUri)}\">{body}</a>";
        var tag = inline switch { CBold => "strong", CItalic => "em", CCode => "code", CUnderline => "u", CStrikethrough => "s", _ => "span" };
        return $"<{tag}>{body}</{tag}>";
    }
    private static string Encode(string? value) => WebUtility.HtmlEncode(value) ?? "";
}

public static class RichClipboard
{
    public static Task Set(Avalonia.Input.Platform.IClipboard clipboard, string text, string html)
    {
        var item = new DataTransferItem(); item.Set(DataFormat.Text, text);
        item.Set(DataFormat.CreateBytesPlatformFormat(OperatingSystem.IsWindows() ? "HTML Format" : OperatingSystem.IsMacOS() ? "public.html" : "text/html"), Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? WindowsHtml(html) : html));
        var data = new DataTransfer(); data.Add(item); return clipboard.SetDataAsync(data);
    }
    internal static Task SetSvg(Avalonia.Input.Platform.IClipboard clipboard, string svg)
    {
        // Browser clipboard permissions commonly allow text but not a custom SVG format.
        if (OperatingSystem.IsBrowser()) return clipboard.SetTextAsync(svg);
        var item = new DataTransferItem(); item.Set(DataFormat.Text, svg);
        item.Set(DataFormat.CreateBytesPlatformFormat(OperatingSystem.IsMacOS() ? "public.svg-image" : "image/svg+xml"), Encoding.UTF8.GetBytes(svg));
        var data = new DataTransfer(); data.Add(item); return clipboard.SetDataAsync(data);
    }
    public static string WindowsHtml(string fragment)
    {
        const string header = "Version:0.9\r\nStartHTML:{0:0000000000}\r\nEndHTML:{1:0000000000}\r\nStartFragment:{2:0000000000}\r\nEndFragment:{3:0000000000}\r\n";
        const string start = "<html><body><!--StartFragment-->";
        const string end = "<!--EndFragment--></body></html>";
        var first = Encoding.UTF8.GetByteCount(string.Format(System.Globalization.CultureInfo.InvariantCulture, header, 0, 0, 0, 0));
        var from = first + Encoding.UTF8.GetByteCount(start); var to = from + Encoding.UTF8.GetByteCount(fragment);
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, header, first, to + Encoding.UTF8.GetByteCount(end), from, to) + start + fragment + end + "\0";
    }
}
