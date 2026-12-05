using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Cloakwing.App.Review;
using Block = Cloakwing.App.Review.Block;
using Span = Cloakwing.App.Review.Span;

namespace Cloakwing.App.Views;

/// <summary>
/// Paints the document under review. Text documents use a flow document (so text can be selected
/// and masked everywhere); spreadsheets and CSV use a grid per sheet with clickable headings.
/// </summary>
public partial class MaskView
{
    private const int MaxPreviewLines = 400;   // per page; longer text is paged
    private const int MaxPreviewRows = 250;
    private const int MaxPreviewCols = 40;

    private FlowDocumentScrollViewer? _textViewer;
    private ScrollViewer? _tableScroll;
    private (int Start, int End)? _selection;
    private int _page;            // which slice of a long document is on screen
    private bool _pageChanged;

    /// <summary>Marks the tiny type label after a highlight; <see cref="At"/> is the highlight's end offset.</summary>
    private sealed record LabelTag(int At);

    private void ResetDocumentView()
    {
        DocHost.Children.Clear();
        _textViewer = null;
        _tableScroll = null;
        _page = 0;
        SelectionPopup.IsOpen = false;
    }

    private void RenderDocument()
    {
        if (_model is null) return;
        if (_model.IsTabular) RenderTables(); else RenderText();
    }

    // =============================================================================================
    // Highlights (shared by both layouts)
    // =============================================================================================

    /// <summary>Adds the text of [start, end) to <paramref name="inlines"/>, with its highlights.</summary>
    private void AddInlines(InlineCollection inlines, int start, int end)
    {
        var model = _model!;
        var spans = model.Spans;
        int pos = start;

        // First span that ends after the start of this range (spans are sorted and never overlap).
        int lo = 0, hi = spans.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (spans[mid].End <= start) lo = mid + 1; else hi = mid; }

        for (int i = lo; i < spans.Count && spans[i].Start < end; i++)
        {
            var s = spans[i];
            int a = Math.Max(s.Start, start), b = Math.Min(s.End, end);
            if (a < pos) continue;
            if (a > pos) inlines.Add(new Run(model.FullText[pos..a]) { Tag = pos });
            AddMark(inlines, s, a, b);
            pos = b;
        }
        if (pos < end) inlines.Add(new Run(model.FullText[pos..end]) { Tag = pos });
    }

    private void AddMark(InlineCollection inlines, Span s, int a, int b)
    {
        Brush line = B(s.Review ? "Review" : s.Mask ? "MaskLine" : "KeepLine");
        var underline = new TextDecoration
        {
            Location = TextDecorationLocation.Underline,
            Pen = new Pen(line, s.Mask ? 2 : 1) { DashStyle = s.Mask ? DashStyles.Solid : DashStyles.Dash },
            PenThicknessUnit = TextDecorationUnit.Pixel,
            PenOffset = 2,
            PenOffsetUnit = TextDecorationUnit.Pixel,
        };
        string tip = $"{s.Type} — {s.Reason}. Click to {(s.Mask ? "keep it" : "mask it")}.";

        var text = new Run(_model!.FullText[a..b])
        {
            Tag = a,
            Cursor = Cursors.Hand,
            ToolTip = tip,
            TextDecorations = new TextDecorationCollection { underline },
        };
        var label = new Run(" " + s.Type)
        {
            Tag = new LabelTag(b),
            Cursor = Cursors.Hand,
            ToolTip = tip,
            FontFamily = (FontFamily)FindResource("AppFont"),
            FontSize = 8.5,
            FontWeight = FontWeights.SemiBold,
            BaselineAlignment = BaselineAlignment.Superscript,
            Foreground = B(s.Review ? "Review" : s.Mask ? "MaskInk" : "Muted"),
        };
        if (s.Mask)
        {
            text.Background = B("Mask");
            label.Background = B("Mask");
        }
        else text.Foreground = B("Muted");

        void Flip(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true; // a click on a highlight toggles it; it does not start a text selection
            _model!.Toggle(s);
            Changed();
        }
        text.MouseLeftButtonDown += Flip;
        label.MouseLeftButtonDown += Flip;

        inlines.Add(text);
        inlines.Add(label);
    }

    /// <summary>A heading button that cycles automatic → mask all → keep all.</summary>
    private Button HeadToggle(RuleKind kind, string value, string label, string title, string? subtitle, bool compact = false)
    {
        var rule = _model!.RuleFor(kind, value);
        string state = rule is null ? "auto" : rule.Action == RuleAction.Mask ? "mask" : "keep";

        var name = new TextBlock { Text = title, FontSize = 12, FontWeight = compact ? FontWeights.Normal : FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var pillText = new TextBlock { Text = state, FontSize = 10 };
        var pill = new Border { CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Padding = new Thickness(4, 0, 4, 1), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = pillText };

        var top = new StackPanel { Orientation = Orientation.Horizontal };
        top.Children.Add(name);
        top.Children.Add(pill);
        var content = new StackPanel();
        content.Children.Add(top);
        if (!string.IsNullOrEmpty(subtitle))
        {
            var sub = new TextBlock { Text = subtitle, FontSize = 11, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Left };
            sub.Foreground = B("Muted");
            content.Children.Add(sub);
        }

        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("FlatButton"),
            Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ToolTip = "Click: mask all → keep all → automatic",
            Foreground = B("Ink"),
        };
        if (rule is null)
        {
            if (compact) name.Foreground = B("Muted");
            pill.BorderBrush = B("Line");
            pillText.Foreground = B("Muted");
        }
        else
        {
            bool mask = rule.Action == RuleAction.Mask;
            button.Background = B(mask ? "Mask" : "Keep");
            pill.Background = B("Panel");
            pill.BorderBrush = B(mask ? "MaskLine" : "KeepLine");
            pillText.Foreground = B(mask ? "MaskInk" : "Ink");
        }
        button.Click += (_, _) => { _model!.Cycle(kind, value, label); Changed(); };
        return button;
    }

    // =============================================================================================
    // Text documents
    // =============================================================================================

    private void RenderText()
    {
        var model = _model!;
        if (_textViewer is null)
        {
            _textViewer = new FlowDocumentScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                IsToolBarVisible = false,
                SelectionOpacity = 0.35,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
            };
            _textViewer.PreviewMouseLeftButtonUp += (_, _) =>
                Dispatcher.BeginInvoke(ShowSelectionPopup, DispatcherPriority.Background);
            DocHost.Children.Clear();
            DocHost.Children.Add(_textViewer);
        }
        _textViewer.SelectionBrush = B("Brand");

        double offset = FindScrollViewer(_textViewer)?.VerticalOffset ?? 0;

        bool prose = model.Extension == ".docx";
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0, 0, 10, 8),
            FontFamily = (FontFamily)FindResource(prose ? "AppFont" : "MonoFont"),
            FontSize = prose ? 14 : 13,
            Foreground = B("Ink"),
            Background = Brushes.Transparent,
            TextAlignment = TextAlignment.Left,
        };

        var block = model.Blocks.FirstOrDefault(b => !b.Tabular);
        int shown = 0;
        int totalLines = block?.Units.Count ?? 0;
        UpdatePager(totalLines, MaxPreviewLines, "Lines");
        if (_pageChanged) { offset = 0; _pageChanged = false; }
        foreach (var unit in (block?.Units ?? Array.Empty<Unit>()).Skip(_page * MaxPreviewLines))
        {
            if (shown++ >= MaxPreviewLines) break;
            var p = new Paragraph { Margin = new Thickness(0), Padding = new Thickness(0, 3, 0, 3), LineHeight = prose ? 22 : 20 };
            p.BorderThickness = new Thickness(0, 0, 0, 1);
            p.BorderBrush = B("PanelAlt");

            var toggle = HeadToggle(RuleKind.Row, $"{block!.Name}!{unit.Row}", "line " + unit.Row, unit.Row.ToString(), null, compact: true);
            toggle.MinWidth = 62;
            toggle.Margin = new Thickness(0, 0, 10, 0);
            toggle.Padding = new Thickness(6, 1, 6, 1);
            toggle.HorizontalAlignment = HorizontalAlignment.Left;
            p.Inlines.Add(new InlineUIContainer(toggle) { BaselineAlignment = BaselineAlignment.Center });

            AddInlines(p.Inlines, unit.Start, unit.End);
            doc.Blocks.Add(p);
        }

        if (block is null || block.Units.Count == 0)
            doc.Blocks.Add(new Paragraph(new Run("This document has no text.")) { Foreground = B("Muted") });

        _textViewer.Document = doc;

        // Replacing the document resets scrolling; put the reader back where they were.
        if (offset > 0)
            Dispatcher.BeginInvoke(() => FindScrollViewer(_textViewer)?.ScrollToVerticalOffset(offset), DispatcherPriority.Loaded);
    }

    // =============================================================================================
    // Paging: long documents are shown a slice at a time so every part can be reviewed
    // =============================================================================================

    private void UpdatePager(int total, int pageSize, string unit)
    {
        int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
        if (_page >= pages) _page = pages - 1;
        Pager.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        int first = _page * pageSize + 1, last = Math.Min(total, (_page + 1) * pageSize);
        PagerText.Text = $"{unit} {first:N0}-{last:N0} of {total:N0}";
        PrevPage.IsEnabled = _page > 0;
        NextPage.IsEnabled = _page < pages - 1;
    }

    private void PrevPage_OnClick(object sender, RoutedEventArgs e) => GoToPage(_page - 1);

    private void NextPage_OnClick(object sender, RoutedEventArgs e) => GoToPage(_page + 1);

    private void GoToPage(int page)
    {
        _page = Math.Max(0, page);
        _pageChanged = true;
        RenderDocument();
    }

    private Paragraph ShortenedNote(int hidden, string what) =>
        new(new Run($"Preview shortened: {hidden} more {what}(s) are not shown, but every rule still applies to them."))
        {
            Foreground = B("Muted"),
            FontFamily = (FontFamily)FindResource("AppFont"),
            FontSize = 12,
            Margin = new Thickness(0, 10, 0, 0),
        };

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    // ----- select text → mask it everywhere ------------------------------------------------------

    private void ShowSelectionPopup()
    {
        _selection = null;
        var sel = _textViewer?.Selection;
        if (_model is null || sel is null || sel.IsEmpty) return;

        int? a = ResolveOffset(sel.Start, LogicalDirection.Forward);
        int? b = ResolveOffset(sel.End, LogicalDirection.Backward);
        if (a is null || b is null || b <= a || b > _model.FullText.Length) return;

        string text = _model.FullText[a.Value..b.Value];
        if (text.Length > 200 || text.Contains('\n') || string.IsNullOrWhiteSpace(text)) return;

        _selection = (a.Value, b.Value);
        SelectionPopup.IsOpen = true;
    }

    /// <summary>Maps a position in the flow document back to an offset in the document's full text.</summary>
    private static int? ResolveOffset(TextPointer pointer, LogicalDirection direction)
    {
        TextPointer? p = pointer;
        for (int step = 0; step < 40 && p is not null; step++)
        {
            if (p.Parent is Run run)
            {
                if (run.Tag is int start) return start + run.ContentStart.GetOffsetToPosition(p);
                if (run.Tag is LabelTag label) return label.At;
            }
            p = p.GetNextContextPosition(direction);
        }
        return null;
    }

    private void MaskSelection_OnClick(object sender, RoutedEventArgs e) => ApplySelection(RuleAction.Mask);

    private void KeepSelection_OnClick(object sender, RoutedEventArgs e) => ApplySelection(RuleAction.Keep);

    private void ApplySelection(RuleAction action)
    {
        SelectionPopup.IsOpen = false;
        if (_model is null || _selection is not { } sel) return;
        _model.AddRule(action, RuleKind.Keyword, _model.FullText[sel.Start..sel.End].Trim());
        _selection = null;
        Changed();
    }

    // =============================================================================================
    // Spreadsheets and CSV
    // =============================================================================================

    private void RenderTables()
    {
        var model = _model!;
        if (_tableScroll is null)
        {
            _tableScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            DocHost.Children.Clear();
            DocHost.Children.Add(_tableScroll);
        }

        // Remember each sheet's sideways scroll position so a click does not jump the view.
        var previous = (_tableScroll.Content as StackPanel)?.Children.OfType<StackPanel>()
            .Select(sp => sp.Children.OfType<ScrollViewer>().FirstOrDefault()?.HorizontalOffset ?? 0).ToList() ?? new List<double>();

        UpdatePager(model.Blocks.Where(b => b.Tabular).Select(b => b.Units.Select(u => u.Row).Distinct().Count())
                                .DefaultIfEmpty(0).Max(), MaxPreviewRows, "Rows");
        if (_pageChanged) { _tableScroll.ScrollToTop(); _pageChanged = false; }

        var host = new StackPanel { Margin = new Thickness(0, 0, 10, 8) };
        int index = 0;
        foreach (var block in model.Blocks)
        {
            if (block.Units.Count == 0) continue;
            var section = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
            section.Children.Add(new TextBlock { Text = block.Name, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });

            var scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = BuildGrid(block, out int hiddenRows),
            };
            // Let the mouse wheel scroll the page rather than stop at this sideways scroller.
            scroller.PreviewMouseWheel += (s, e) =>
            {
                e.Handled = true;
                _tableScroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
            };
            if (index < previous.Count && previous[index] > 0)
            {
                double x = previous[index];
                scroller.Loaded += (_, _) => scroller.ScrollToHorizontalOffset(x);
            }
            section.Children.Add(scroller);

            if (hiddenRows > 0)
                section.Children.Add(new TextBlock
                {
                    Style = (Style)FindResource("Hint"),
                    Margin = new Thickness(0, 6, 0, 0),
                    Text = $"Preview shortened: {hiddenRows} more row(s) are not shown, but every rule still applies to them.",
                });
            host.Children.Add(section);
            index++;
        }
        _tableScroll.Content = host;
    }

    private UIElement BuildGrid(Block block, out int hiddenRows)
    {
        var model = _model!;
        var allRows = block.Units.Select(u => u.Row).Distinct().OrderBy(r => r).ToList();
        var rows = allRows.Skip(_page * MaxPreviewRows).Take(MaxPreviewRows).ToList();
        var cols = block.Units.Select(u => u.Col).Distinct().OrderBy(c => c).Take(MaxPreviewCols).ToList();
        hiddenRows = 0; // long sheets are paged (see UpdatePager) rather than cut off

        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var _ in cols) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var _ in rows) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Border Cell(int r, int c, UIElement? child, Brush? background)
        {
            var border = new Border { BorderBrush = B("Line"), BorderThickness = new Thickness(0, 0, 1, 1), Child = child };
            if (background is not null) border.Background = background;
            Grid.SetRow(border, r);
            Grid.SetColumn(border, c);
            grid.Children.Add(border);
            return border;
        }

        // Heading row: one toggle per column.
        Cell(0, 0, null, B("GridHead"));
        for (int ci = 0; ci < cols.Count; ci++)
        {
            int col = cols[ci];
            string letter = ReviewModel.ColumnLetter(col);
            string header = model.HeaderOf(block, col);
            string label = "column " + letter + (header.Length > 0 ? " (" + header + ")" : "") + " in " + block.Name;
            Cell(0, ci + 1, HeadToggle(RuleKind.Column, $"{block.Name}!#{col}", label, "Column " + letter, header), B("GridHead"));
        }

        var byCell = block.Units.ToLookup(u => (u.Row, u.Col));
        for (int ri = 0; ri < rows.Count; ri++)
        {
            int row = rows[ri];
            string rowValue = $"{block.Name}!{row}";
            Cell(ri + 1, 0, HeadToggle(RuleKind.Row, rowValue, "row " + row + " in " + block.Name, "Row " + row, null), B("GridHead"));
            var rowRule = model.RuleFor(RuleKind.Row, rowValue);

            for (int ci = 0; ci < cols.Count; ci++)
            {
                int col = cols[ci];
                var colRule = model.RuleFor(RuleKind.Column, $"{block.Name}!#{col}");
                Brush? background =
                    rowRule?.Action == RuleAction.Keep || colRule?.Action == RuleAction.Keep ? B("CellKeep")
                    : rowRule is not null || colRule is not null ? B("CellMask")
                    : null;

                TextBlock? text = null;
                foreach (var unit in byCell[(row, col)])
                {
                    text ??= new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 300, Margin = new Thickness(8, 4, 8, 4), LineHeight = 20 };
                    if (text.Inlines.Count > 0) text.Inlines.Add(new LineBreak());
                    AddInlines(text.Inlines, unit.Start, unit.End);
                }
                Cell(ri + 1, ci + 1, text, background);
            }
        }

        return new Border { BorderBrush = B("Line"), BorderThickness = new Thickness(1, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Child = grid, Margin = new Thickness(0, 0, 0, 2) };
    }
}
