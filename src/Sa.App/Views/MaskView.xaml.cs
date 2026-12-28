using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Cloakwing.App.Review;
using Cloakwing.Client;

namespace Cloakwing.App.Views;

/// <summary>
/// The Mask tab: open a file (or paste text), review the highlights, and save a masked copy.
/// Document painting lives in MaskView.Document.cs.
/// </summary>
public partial class MaskView : UserControl
{
    private const string OpenFilter =
        "Supported documents|*.docx;*.xlsx;*.csv;*.tsv;*.txt;*.md|Word|*.docx|Excel|*.xlsx|CSV / TSV|*.csv;*.tsv|Text / Markdown|*.txt;*.md|All files|*.*";

    private readonly Task<LocalServiceClient> _service;
    private readonly Action<string> _toast;

    private ReviewModel? _model;
    private string? _pastedText;      // the source when the review came from pasted text
    private string? _outputPath;      // where this document's masked copy was last saved
    private string? _sessionId;       // reused on re-save so placeholders stay the same
    private string? _lastMaskedText;
    private bool _busy;

    public MaskView(Task<LocalServiceClient> service, Action<string> toast)
    {
        _service = service;
        _toast = toast;
        InitializeComponent();

        SelectStyle(AppSettings.Current.MaskStyle);
        UpdateRuleHint();
        RenderRecent();

        ThemeManager.Changed += OnThemeChanged;
        Unloaded += (_, _) => ThemeManager.Changed -= OnThemeChanged;
    }

    private void OnThemeChanged()
    {
        if (_model is not null) RenderDocument();
        RenderRecent();
        RenderChips();
    }

    // =============================================================================================
    // Open
    // =============================================================================================

    private async void Open_OnClick(object sender, RoutedEventArgs e) => await OpenWithDialogAsync();

    public async Task OpenWithDialogAsync()
    {
        var settings = AppSettings.Current;
        var dlg = new OpenFileDialog { Title = "Choose a document to mask", Filter = OpenFilter, CheckFileExists = true };
        if (settings.LastOpenFolder is { } dir && Directory.Exists(dir)) dlg.InitialDirectory = dir;
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            await OpenPathAsync(dlg.FileName);
    }

    public async Task OpenPathAsync(string path)
    {
        if (_busy) return;

        // Word and Excel documents open in Word/Excel with the Cloakwing sidebar.
        // CSV, text and Markdown are reviewed here: Excel would reformat IDs and dates in a CSV.
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".docx" or ".xlsx")
        {
            OpenInOffice(path, ext);
            return;
        }

        var opened = await CallAsync("Reading " + System.IO.Path.GetFileName(path) + "…", "review_open",
                                     new JsonObject { ["path"] = path });
        if (opened is null)
        {
            if (!File.Exists(path)) { AppSettings.Current.RemoveRecentFile(path); RenderRecent(); }
            return;
        }
        _pastedText = null;
        AppSettings.Current.AddRecentFile(path);
        var model = new ReviewModel(opened);
        StartReview(model);
        _ = FinishNameCheckAsync(model, opened["names"] as JsonObject, new JsonObject { ["path"] = path });
    }

    /// <summary>
    /// Word/Excel documents are opened in their native app with the Cloakwing sidebar,
    /// instead of the in-app viewer. The sidebar is switched on from the bar at the top of the
    /// window or from the Policy &amp; audit page.
    /// </summary>
    private void OpenInOffice(string path, string ext)
    {
        AppSettings.Current.AddRecentFile(path);
        RenderRecent();
        string app = ext == ".docx" ? "Word" : "Excel";
        // Word/Excel are started directly: handing the file to Windows could come straight back
        // to this app (see OfficeLauncher) and loop.
        string? problem = OfficeLauncher.Open(app, path);
        if (problem is not null) { _toast(problem); return; }
        bool sidebarOn = OfficeIntegration.ForThisApp().Status().Any(s => s.App == app && s.State == AddinState.On);
        _toast(sidebarOn
            ? $"Opened in {app}. Use the Cloakwing button on the Home tab."
            : $"Opened in {app}. The Cloakwing sidebar is not switched on there yet: see Policy & audit.");
    }

    private async void ReviewPasted_OnClick(object sender, RoutedEventArgs e)
    {
        string text = PasteBox.Text;
        if (string.IsNullOrWhiteSpace(text)) { _toast("Paste some text first."); return; }
        var opened = await CallAsync("Reading pasted text…", "review_open", new JsonObject { ["text"] = text });
        if (opened is null) return;
        _pastedText = text;
        var model = new ReviewModel(opened);
        StartReview(model);
        _ = FinishNameCheckAsync(model, opened["names"] as JsonObject, new JsonObject { ["text"] = text });
    }

    private void PasteClipboard_OnClick(object sender, RoutedEventArgs e)
    {
        if (Clipboard.ContainsText()) PasteBox.Text = Clipboard.GetText();
        else _toast("The clipboard has no text.");
    }

    private void StartReview(ReviewModel model)
    {
        _model = model;
        _model.FirstRowIsHeader = HeaderCheck.IsChecked == true;
        _outputPath = null;
        _sessionId = null;
        _lastMaskedText = null;

        FileNameText.Text = model.Name;
        FilePathText.Text = model.Path is null ? "Pasted text (not a file)" : System.IO.Path.GetDirectoryName(model.Path);
        FilePathText.ToolTip = model.Path;
        HeaderCheck.Visibility = model.IsTabular ? Visibility.Visible : Visibility.Collapsed;
        ((ComboBoxItem)RuleKindBox.Items[1]).Visibility = model.IsTabular ? Visibility.Visible : Visibility.Collapsed;
        ((ComboBoxItem)RuleKindBox.Items[2]).Content = model.IsTabular ? "row(s)" : "line(s)";
        RuleKindBox.SelectedIndex = 0;
        LegendText.Text = model.IsTabular
            ? "Click a highlight to switch it. Click a column or row heading to mask or keep all of it."
            : "Click a highlight to switch it. Click a line number to mask or keep the whole line. Select any text to mask it everywhere.";

        ResultCard.Visibility = Visibility.Collapsed;
        StartPanel.Visibility = Visibility.Collapsed;
        ReviewPanel.Visibility = Visibility.Visible;
        SaveButton.IsEnabled = SaveAsButton.IsEnabled = true;
        RevealButton.IsEnabled = false;
        ResetDocumentView();
        Render();
        SetStatus(model.Detections.Count == 0
            ? "Nothing detected automatically — add rules to choose what to mask."
            : "Not saved yet");
    }

    /// <summary>
    /// The file opens after a one-second name check. This finishes the check in the background, a
    /// couple of seconds at a time, adding names to the review as they are found.
    /// </summary>
    private async Task FinishNameCheckAsync(ReviewModel model, JsonObject? names, JsonObject source)
    {
        _namesDone = names?["done"]?.GetValue<bool>() != false;
        if (_namesDone) return;

        var client = await _service;
        int next = names!["next"]!.GetValue<int>();
        while (ReferenceEquals(model, _model))
        {
            SetStatus($"Checking the rest of the file for names... {100.0 * next / Math.Max(1, model.FullText.Length):F0}%");
            var request = (JsonObject)source.DeepClone();
            request["from"] = next;
            var (result, error) = await ServiceManager.TryCallAsync(client, "review_names", request);
            if (!ReferenceEquals(model, _model)) return;       // the user opened something else
            if (result is null) { SetStatus("Name check stopped: " + error); return; }

            if (model.AddDetections(result["detections"] as JsonArray) > 0) Render();
            var progress = result["names"] as JsonObject;
            next = progress?["next"]?.GetValue<int>() ?? model.FullText.Length;
            if (progress?["done"]?.GetValue<bool>() != false) break;
        }
        if (!ReferenceEquals(model, _model)) return;
        _namesDone = true;
        SetStatus(_outputPath is null ? "Name check complete. Not saved yet" : "Name check complete");
    }

    private bool _namesDone = true;

    private void Reset_OnClick(object sender, RoutedEventArgs e)
    {
        _model = null;
        _pastedText = null;
        _outputPath = null;
        _sessionId = null;
        ReviewPanel.Visibility = Visibility.Collapsed;
        StartPanel.Visibility = Visibility.Visible;
        SaveButton.IsEnabled = SaveAsButton.IsEnabled = RevealButton.IsEnabled = false;
        PasteBox.Text = "";
        DocHost.Children.Clear();
        SetStatus("");
        RenderRecent();
    }

    // =============================================================================================
    // Recent files
    // =============================================================================================

    private void RenderRecent()
    {
        RecentList.Children.Clear();
        var recent = AppSettings.Current.RecentFiles;
        RecentSection.Visibility = recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (string path in recent)
            RecentList.Children.Add(RecentRow(path));
    }

    private Button RecentRow(string path)
    {
        var name = new TextBlock { Text = System.IO.Path.GetFileName(path), FontWeight = FontWeights.SemiBold };
        var folder = new TextBlock { Text = System.IO.Path.GetDirectoryName(path), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        folder.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var icon = new TextBlock { Text = "", Margin = new Thickness(2, 0, 12, 0), FontSize = 16, Style = (Style)FindResource("Icon") };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");

        var text = new StackPanel();
        text.Children.Add(name);
        text.Children.Add(folder);
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(text);

        var button = new Button { Content = row, Style = (Style)FindResource("FlatButton"), ToolTip = path, Padding = new Thickness(10, 8, 10, 8) };
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Click += async (_, _) => await OpenPathAsync(path);
        return button;
    }

    private void Recent_OnClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = RecentButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var recent = AppSettings.Current.RecentFiles;
        if (recent.Count == 0)
            menu.Items.Add(new MenuItem { Header = "No recent files yet", IsEnabled = false });
        foreach (string path in recent)
        {
            var item = new MenuItem { Header = System.IO.Path.GetFileName(path), ToolTip = path };
            item.Click += async (_, _) => await OpenPathAsync(path);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    // =============================================================================================
    // Rules
    // =============================================================================================

    private RuleKind SelectedKind => RuleKindBox.SelectedIndex switch { 1 => RuleKind.Column, 2 => RuleKind.Row, _ => RuleKind.Keyword };

    private void RuleKind_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RuleHint is not null && RulePlaceholder is not null) UpdateRuleHint();
    }

    private void UpdateRuleHint()
    {
        bool tabular = _model?.IsTabular ?? true;
        RuleHint.Text = SelectedKind switch
        {
            RuleKind.Column => "Column letter (B), header text (Patient Name), or Sheet1!B to limit it to one sheet.",
            RuleKind.Row => tabular ? "Row number or range: 5, 10-12, or Sheet1!5." : "Line number or range: 5 or 10-12.",
            _ => "Every occurrence is matched, ignoring case. Start with re: for a pattern, e.g. re:QC-\\d+",
        };
        RulePlaceholder.Text = SelectedKind switch
        {
            RuleKind.Column => "e.g. B or Patient Name",
            RuleKind.Row => "e.g. 5 or 10-12",
            _ => "e.g. Project Falcon or 40213",
        };
    }

    private void RuleValue_OnTextChanged(object sender, TextChangedEventArgs e) =>
        RulePlaceholder.Visibility = RuleValueBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void RuleValue_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; AddRule_OnClick(sender, e); }
    }

    private void AddRule_OnClick(object sender, RoutedEventArgs e)
    {
        if (_model is null || string.IsNullOrWhiteSpace(RuleValueBox.Text)) return;
        var action = RuleActionBox.SelectedIndex == 1 ? RuleAction.Keep : RuleAction.Mask;
        _model.AddRule(action, SelectedKind, RuleValueBox.Text);
        RuleValueBox.Text = "";
        Changed();
    }

    private void Header_OnClick(object sender, RoutedEventArgs e)
    {
        if (_model is null) return;
        _model.FirstRowIsHeader = HeaderCheck.IsChecked == true;
        _model.Evaluate();
        Changed();
    }

    private void Style_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StyleBox?.SelectedItem is not ComboBoxItem item || !IsLoaded) return;
        AppSettings.Current.MaskStyle = (string)item.Tag;
        AppSettings.Current.Save();
        if (_model is not null) MarkDirty();
    }

    private void SelectStyle(string style) => StyleBox.SelectedIndex = style == "realistic" ? 1 : 0;

    private string MaskStyle => (string)((ComboBoxItem)StyleBox.SelectedItem).Tag;

    /// <summary>The user changed a decision: repaint and flag unsaved changes.</summary>
    private void Changed()
    {
        Render();
        MarkDirty();
    }

    private void MarkDirty()
    {
        if (_outputPath is not null) SetStatus("Changes not saved  ·  " + System.IO.Path.GetFileName(_outputPath));
    }

    private void SetStatus(string text) => StatusText.Text = text;

    // =============================================================================================
    // Side panel
    // =============================================================================================

    private void Render()
    {
        if (_model is null) return;
        MaskCount.Text = _model.MaskedCount.ToString();
        KeepCount.Text = _model.KeptCount.ToString();
        ReviewCount.Text = _model.ReviewCount.ToString();
        RenderChips();
        RenderTypes();
        RenderDocument();
    }

    private void RenderChips()
    {
        ChipsPanel.Children.Clear();
        if (_model is null) return;
        foreach (var rule in _model.Rules.ToList())
        {
            string kind = rule.Kind switch { RuleKind.Column => "column", RuleKind.Row => _model.IsTabular ? "row" : "line", RuleKind.Type => "type", _ => "keyword" };
            var label = new TextBlock
            {
                Text = (rule.Action == RuleAction.Mask ? "Mask " : "Keep ") + kind + ": " + rule.Label,
                FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 4, 0, 4),
            };
            var close = new Button { Style = (Style)FindResource("FlatButton"), Padding = new Thickness(7, 3, 7, 3), ToolTip = "Remove rule", VerticalAlignment = VerticalAlignment.Center };
            var x = new TextBlock { Text = "", FontSize = 9, Style = (Style)FindResource("Icon") };
            x.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            close.Content = x;
            close.Click += (_, _) => { _model.RemoveRule(rule); Changed(); };

            var row = new DockPanel();
            DockPanel.SetDock(close, Dock.Right);
            row.Children.Add(close);
            row.Children.Add(label);

            var stripe = new Border { Width = 4, CornerRadius = new CornerRadius(5, 0, 0, 5) };
            stripe.SetResourceReference(Border.BackgroundProperty, rule.Action == RuleAction.Mask ? "MaskLine" : "KeepLine");
            var inner = new DockPanel();
            DockPanel.SetDock(stripe, Dock.Left);
            inner.Children.Add(stripe);
            inner.Children.Add(row);

            var chip = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 0, 4), Child = inner };
            chip.SetResourceReference(Border.BorderBrushProperty, "Line");
            ChipsPanel.Children.Add(chip);
        }
    }

    private void RenderTypes()
    {
        TypesPanel.Children.Clear();
        if (_model is null) return;
        var types = _model.Types();
        if (types.Count == 0)
        {
            TypesPanel.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Hint"),
                Text = "Nothing detected automatically. Add rules above to mask specific columns, rows or keywords.",
            });
            return;
        }

        foreach (var t in types)
        {
            var name = new TextBlock { Text = t.Type, FontSize = 12.5 };
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(name);
            if (t.Review)
            {
                var rv = new TextBlock { Text = "review", FontSize = 11, Margin = new Thickness(8, 1, 0, 0) };
                rv.SetResourceReference(TextBlock.ForegroundProperty, "Review");
                line.Children.Add(rv);
            }
            var check = new CheckBox { Content = line, IsChecked = !t.Kept, ToolTip = "Untick to keep every " + t.Type + " value" };
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true)
                {
                    if (_model.RuleFor(RuleKind.Type, t.Type) is { } rule) _model.RemoveRule(rule);
                }
                else _model.AddRule(RuleAction.Keep, RuleKind.Type, t.Type);
                Changed();
            };

            var count = new TextBlock { Text = t.Count.ToString(), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            count.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
            row.Children.Add(check);
            TypesPanel.Children.Add(row);
        }
    }

    // =============================================================================================
    // Save / Save as / copy
    // =============================================================================================

    private async void Save_OnClick(object sender, RoutedEventArgs e) => await SaveAsync(saveAs: false);

    private async void SaveAs_OnClick(object sender, RoutedEventArgs e) => await SaveAsync(saveAs: true);

    /// <summary>
    /// Save writes to the last place this document's masked copy was saved. The first time, a file
    /// goes next to the original as "name.masked.ext" unless that already exists; in every other
    /// case (pasted text, existing file, Save as) the user picks the location.
    /// </summary>
    public async Task SaveAsync(bool saveAs)
    {
        if (_model is null) { _toast("Open a document first."); return; }
        if (_busy) return;

        string? target = saveAs ? null : _outputPath;
        if (target is null && !saveAs && _model.Path is not null)
        {
            string candidate = DefaultOutputPath(_model.Path);
            if (!File.Exists(candidate)) target = candidate;
        }
        target ??= AskForSavePath();
        if (target is null) return;

        if (_model.Path is not null &&
            string.Equals(System.IO.Path.GetFullPath(target), System.IO.Path.GetFullPath(_model.Path), StringComparison.OrdinalIgnoreCase))
        {
            _toast("That is the original file. Choose a different name so the original is never overwritten.");
            return;
        }

        var result = await ApplyAsync(target);
        if (result is null) return;

        _outputPath = target;
        AppSettings.Current.LastSaveFolder = System.IO.Path.GetDirectoryName(target);
        AppSettings.Current.Save();
        RevealButton.IsEnabled = true;
        ShowResult(result, target);
        SetStatus("Saved " + DateTime.Now.ToString("HH:mm") + "  ·  " + target);
    }

    private static string DefaultOutputPath(string source) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(source) ?? "",
                               System.IO.Path.GetFileNameWithoutExtension(source) + ".masked" + System.IO.Path.GetExtension(source));

    private string? AskForSavePath()
    {
        if (_model is null) return null;
        string ext = _model.Extension;
        string suggested = _outputPath ?? (_model.Path is not null ? DefaultOutputPath(_model.Path) : "pasted-text.masked.txt");
        string? folder = _outputPath is not null ? System.IO.Path.GetDirectoryName(_outputPath)
                       : _model.Path is not null ? System.IO.Path.GetDirectoryName(_model.Path)
                       : AppSettings.Current.LastSaveFolder;

        var dlg = new SaveFileDialog
        {
            Title = "Save masked copy",
            FileName = System.IO.Path.GetFileName(suggested),
            Filter = $"{ext.TrimStart('.').ToUpperInvariant()} file|*{ext}",
            DefaultExt = ext,
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (folder is not null && Directory.Exists(folder)) dlg.InitialDirectory = folder;
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return null;

        // The masked copy keeps the source format, so keep the source extension too.
        string path = dlg.FileName;
        if (!string.Equals(System.IO.Path.GetExtension(path), ext, StringComparison.OrdinalIgnoreCase)) path += ext;
        return path;
    }

    /// <summary>Ask the engine to mask the approved spans; writes the file when a path is given.</summary>
    private async Task<JsonObject?> ApplyAsync(string? outputPath)
    {
        if (_model is null) return null;
        var p = new JsonObject
        {
            ["spans"] = _model.ApprovedSpans(),
            ["mask_style"] = MaskStyle,
            ["name"] = _model.Name,
        };
        if (_model.Path is not null) p["path"] = _model.Path; else p["text"] = _pastedText ?? "";
        if (outputPath is not null) p["output_path"] = outputPath;
        if (_sessionId is not null) p["session_id"] = _sessionId;

        var result = await CallAsync(outputPath is null ? "Masking…" : "Saving masked copy…", "review_apply", p);
        if (result is null) return null;

        _sessionId = (string?)result["session_id"];
        _lastMaskedText = (string?)result["masked_text"];
        if (_sessionId is not null)
            AppSettings.Current.AddSession(_sessionId, _model.Name, result["masked"]?.GetValue<int>() ?? 0);
        return result;
    }

    private void ShowResult(JsonObject result, string path)
    {
        int masked = result["masked"]?.GetValue<int>() ?? 0;
        int kept = _model?.KeptCount ?? 0;
        ResultTitle.Text = $"Masked copy saved — {masked} value(s) masked" + (kept > 0 ? $", {kept} kept by your choices." : ".");
        ResultPath.Text = path;
        ResultSession.Text = $"Session {_sessionId} — pick it on the Rehydrate tab to restore the model's answer." +
            (_namesDone ? "" : " The name check was still running when you saved; save again when it finishes to include later names.");
        ResultCard.Visibility = Visibility.Visible;
    }

    private async void CopyMasked_OnClick(object sender, RoutedEventArgs e)
    {
        if (_model is null || _busy) return;
        var result = await ApplyAsync(outputPath: null);
        if (result is null || _lastMaskedText is null) return;
        Clipboard.SetText(_lastMaskedText);
        _toast($"Masked text copied — {result["masked"]} value(s) masked. Session {_sessionId}.");
    }

    private void CopyLastMasked_OnClick(object sender, RoutedEventArgs e)
    {
        if (_lastMaskedText is null) return;
        Clipboard.SetText(_lastMaskedText);
        _toast("Masked text copied.");
    }

    private void DismissResult_OnClick(object sender, RoutedEventArgs e) => ResultCard.Visibility = Visibility.Collapsed;

    private void OpenResult_OnClick(object sender, RoutedEventArgs e)
    {
        if (_outputPath is null || !File.Exists(_outputPath)) { _toast("The masked copy is no longer at that location."); return; }
        string ext = System.IO.Path.GetExtension(_outputPath).ToLowerInvariant();
        if (ext is ".docx" or ".xlsx")
        {
            // Started directly, never through Windows' file-type default (that can be this app).
            string? problem = OfficeLauncher.Open(ext == ".docx" ? "Word" : "Excel", _outputPath);
            if (problem is not null) _toast(problem);
            return;
        }
        try { Process.Start(new ProcessStartInfo(_outputPath) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { _toast("Could not open the file: " + ex.Message); }
    }

    private void Reveal_OnClick(object sender, RoutedEventArgs e)
    {
        if (_outputPath is null || !File.Exists(_outputPath)) { _toast("Save the masked copy first."); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_outputPath}\"") { UseShellExecute = true });
    }

    // =============================================================================================
    // Engine calls
    // =============================================================================================

    private async Task<JsonObject?> CallAsync(string busyText, string method, JsonObject parameters)
    {
        _busy = true;
        BusyText.Text = busyText;
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            var client = await _service;
            var (result, error) = await ServiceManager.TryCallAsync(client, method, parameters);
            if (error is not null && error.Contains("free tokens on this computer"))
            {
                // The free allowance is used: say so plainly and offer the plan, not just a toast.
                var answer = MessageBox.Show(Window.GetWindow(this),
                    "You've used Cloakwing's 1,000,000 free tokens on this computer, so this masked copy wasn't made. " +
                    "Scanning, editing and restoring keep working.\n\nUnlimited masking is $5 a month. Your licence key arrives by " +
                    "email; paste it on the Policy & audit tab under Plan.\n\nOpen the plan page now?",
                    "Cloakwing: free allowance used", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (answer == MessageBoxResult.Yes && !Links.Open("https://api.pantelis.us/cw/"))
                    _toast("Open https://api.pantelis.us/cw/ in your browser.");
            }
            else if (error is not null) _toast(error);
            return result;
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            _busy = false;
        }
    }

    private Brush B(string key) => (Brush)FindResource(key);
}
