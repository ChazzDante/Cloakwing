using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Cloakwing.Client;

namespace Cloakwing.App.Views;

/// <summary>
/// The Rehydrate tab: put the original values back, locally, into a model's answer (pasted text)
/// or into a masked Word or Excel file (written as a restored copy next to it).
/// </summary>
public partial class RehydrateView : UserControl
{
    private readonly Task<LocalServiceClient> _service;
    private readonly Action<string> _toast;

    public RehydrateView(Task<LocalServiceClient> service, Action<string> toast)
    {
        _service = service;
        _toast = toast;
        InitializeComponent();
    }

    /// <summary>
    /// Reload the session list: "find automatically" first, then the sessions this app and the
    /// Word/Excel sidebar created (newest first).
    /// </summary>
    public async Task RefreshAsync()
    {
        string? current = (SessionBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var entries = new List<(string Id, string Label, DateTime When)>();
        var seen = new HashSet<string>();
        foreach (var s in AppSettings.Current.Sessions)
            if (seen.Add(s.Id)) entries.Add((s.Id, $"{s.Source}  ·  {s.Entries} value(s)", s.CreatedUtc.ToLocalTime()));

        // Sessions from the Word/Excel sidebar live in the engine, not in this app's settings.
        try
        {
            var client = await _service;
            var (info, _) = await ServiceManager.TryCallAsync(client, "get_info");
            foreach (var node in info?["sessions"] as JsonArray ?? new JsonArray())
            {
                if (node is not JsonObject o || (string?)o["id"] is not { } id || !seen.Add(id)) continue;
                DateTime when = DateTime.TryParse((string?)o["created"], null,
                                                  System.Globalization.DateTimeStyles.RoundtripKind, out var w)
                    ? w.ToLocalTime() : DateTime.Now;
                entries.Add((id, $"{(string?)o["source"]}  ·  {(int?)o["entries"] ?? 0} value(s)", when));
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            // The engine is not reachable: list what this app knows.
        }

        SessionBox.Items.Clear();
        SessionBox.Items.Add(new ComboBoxItem
        {
            Tag = "",
            Content = "Find automatically (from the placeholders)",
            ToolTip = "Uses the session that masked the text or file. Choose one below only if this picks the wrong one.",
        });
        foreach (var e in entries.OrderByDescending(e => e.When))
            SessionBox.Items.Add(new ComboBoxItem
            {
                Tag = e.Id,
                Content = $"{e.Label}  ·  {e.When:yyyy-MM-dd HH:mm}",
                ToolTip = e.Id,
            });

        var match = SessionBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == current);
        SessionBox.SelectedItem = match ?? SessionBox.Items[0];
    }

    /// <summary>The chosen session, or null for "find automatically".</summary>
    private string? ChosenSession() =>
        (SessionBox.SelectedItem as ComboBoxItem)?.Tag is string { Length: > 0 } id ? id : null;

    private async void Restore_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(InputBox.Text)) { _toast("Paste the model's answer first."); return; }

        var args = new JsonObject { ["text"] = InputBox.Text };
        if (ChosenSession() is { } sessionId) args["session_id"] = sessionId;
        var client = await _service;
        var (result, error) = await ServiceManager.TryCallAsync(client, "rehydrate", args);
        if (error is not null) { _toast(error); return; }

        string restored = (string?)result!["original_text"] ?? "";
        OutputBox.Text = restored;
        MessageText.Text = restored == InputBox.Text
            ? "No placeholders from a masking session were found."
            : "Original values restored.";
    }

    private void RestoreDocument_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose the masked Word or Excel file to restore",
            Filter = "Word or Excel|*.docx;*.xlsx",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        _ = RestoreDocumentAsync(dlg.FileName);
    }

    /// <summary>Restore a masked .docx/.xlsx into "name.restored.ext" next to it, then open it.</summary>
    private async Task RestoreDocumentAsync(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".docx" or ".xlsx")) { _toast("Choose a .docx or .xlsx file."); return; }

        MessageText.Text = "Restoring " + Path.GetFileName(path) + "...";
        var args = new JsonObject { ["path"] = path };
        if (ChosenSession() is { } sessionId) args["session_id"] = sessionId;
        var client = await _service;
        var (result, error) = await ServiceManager.TryCallAsync(client, "rehydrate_file", args);
        if (error is not null) { MessageText.Text = ""; _toast(error); return; }

        int restored = (int?)result!["restored"] ?? 0;
        int unknown = (int?)result["unknown"] ?? 0;
        string? output = (string?)result["output_path"];
        if (restored == 0 || output is null)
        {
            MessageText.Text = unknown > 0
                ? $"{unknown} placeholder(s) found, but no masking session on this computer knows them."
                : "No placeholders from a masking session were found in this file.";
            return;
        }

        MessageText.Text = $"{restored} value(s) restored into {Path.GetFileName(output)}" +
                           (unknown > 0 ? $"; {unknown} placeholder(s) were not from this session." : ".");
        OutputBox.Text = "Restored copy (it holds the original values and stays on this computer):" +
                         Environment.NewLine + output;
        string? problem = OfficeLauncher.Open(ext == ".docx" ? "Word" : "Excel", output);
        _toast(problem ?? "Opened " + Path.GetFileName(output));
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (DroppedOfficeFile(e) is null) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (DroppedOfficeFile(e) is not { } path) return;
        e.Handled = true;
        _ = RestoreDocumentAsync(path);
    }

    private static string? DroppedOfficeFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
        Path.GetExtension(files[0]).ToLowerInvariant() is ".docx" or ".xlsx"
            ? files[0] : null;

    private void OpenFile_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open the model's answer",
            Filter = "Text, Word or Excel|*.txt;*.md;*.csv;*.json;*.docx;*.xlsx|All files|*.*",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (Path.GetExtension(dlg.FileName).ToLowerInvariant() is ".docx" or ".xlsx")
        {
            _ = RestoreDocumentAsync(dlg.FileName);
            return;
        }
        try { InputBox.Text = File.ReadAllText(dlg.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _toast("Could not read the file: " + ex.Message); }
    }

    private void Paste_OnClick(object sender, RoutedEventArgs e)
    {
        if (Clipboard.ContainsText()) InputBox.Text = Clipboard.GetText();
        else _toast("The clipboard has no text.");
    }

    private void Copy_OnClick(object sender, RoutedEventArgs e)
    {
        if (OutputBox.Text.Length == 0) return;
        Clipboard.SetText(OutputBox.Text);
        _toast("Copied.");
    }

    private void SaveAs_OnClick(object sender, RoutedEventArgs e)
    {
        if (OutputBox.Text.Length == 0) { _toast("Nothing to save yet."); return; }
        var dlg = new SaveFileDialog
        {
            Title = "Save restored text",
            FileName = "restored.txt",
            Filter = "Text file|*.txt|Markdown|*.md|All files|*.*",
            DefaultExt = ".txt",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (AppSettings.Current.LastSaveFolder is { } dir && Directory.Exists(dir)) dlg.InitialDirectory = dir;
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, OutputBox.Text);
            _toast("Saved to " + dlg.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _toast("Could not save: " + ex.Message); }
    }
}
