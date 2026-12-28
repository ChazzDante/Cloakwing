using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cloakwing.Client;

namespace Cloakwing.App.Views;

/// <summary>The Policy &amp; audit tab: what the engine is running, where data lives, and app settings.</summary>
public partial class PolicyView : UserControl
{
    private readonly Task<LocalServiceClient> _service;

    public PolicyView(Task<LocalServiceClient> service)
    {
        _service = service;
        InitializeComponent();

        VersionText.Text = "Version " + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0") +
                           "  ·  local, offline masking for documents you share with an LLM";
        DisclaimerText.Text = Disclaimers.Full;
        SelectTheme(AppSettings.Current.Theme);
        UpdateIntegrationStatus();
    }

    private readonly OfficeIntegration _office = OfficeIntegration.ForThisApp();

    /// <summary>Raised after the sidebar is switched here, so the main window can update its bar.</summary>
    public event Action? OfficeChanged;

    private void UpdateIntegrationStatus()
    {
        bool on = ShellIntegration.IsRegistered();
        IntegrationStatus.Text = on
            ? "On. Right-click a document in File Explorer and choose \"Review with Cloakwing\"."
            : "Off.";
        RegisterButton.IsEnabled = !on;
        UnregisterButton.IsEnabled = on;
        RefreshOffice();
    }

    /// <summary>Show, per Office app, where the sidebar stands.</summary>
    public void RefreshOffice()
    {
        var status = _office.Status();
        var installed = status.Where(s => s.Installed).ToList();
        if (installed.Count == 0)
        {
            OfficeStatus.Text = "Word and Excel were not found on this computer.";
            OfficeOnButton.IsEnabled = OfficeOffButton.IsEnabled = false;
            return;
        }
        if (!_office.AddinAvailable)
        {
            OfficeStatus.Text = "The sidebar files are missing from this installation (the Addin folder next to the app).";
            OfficeOnButton.IsEnabled = OfficeOffButton.IsEnabled = false;
            return;
        }
        OfficeStatus.Text = string.Join("   ", installed.Select(s => s.App + ": " + s.State switch
        {
            AddinState.On => "on",
            AddinState.Off => "off",
            AddinState.NotRegistered => "not added",
            AddinState.DisabledByOffice => "switched off by " + s.App,
            AddinState.OtherCopy => "on, from another copy of Cloakwing",
            _ => "unknown",
        }));
        OfficeOnButton.IsEnabled = installed.Any(s => s.State != AddinState.On);
        OfficeOffButton.IsEnabled = installed.Any(s => s.State is AddinState.On or AddinState.OtherCopy or AddinState.DisabledByOffice);
    }

    private void OfficeOn_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _office.Enable();
            AppSettings.Current.OfficeTurnedOff = false;
            AppSettings.Current.Save();
            RefreshOffice();
            OfficeStatus.Text += "   Close and reopen Word and Excel to see the change.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or BadImageFormatException)
        {
            OfficeStatus.Text = "Could not add the sidebar: " + ex.Message;
        }
        OfficeChanged?.Invoke();
    }

    private void OfficeOff_OnClick(object sender, RoutedEventArgs e)
    {
        _office.Disable();
        // Turning it off here is a choice: do not offer it again at the top of the window.
        AppSettings.Current.OfficeOfferDismissed = true;
        AppSettings.Current.OfficeTurnedOff = true;
        AppSettings.Current.Save();
        RefreshOffice();
        OfficeStatus.Text += "   Close and reopen Word and Excel to see the change.";
        OfficeChanged?.Invoke();
    }

    private void Register_OnClick(object sender, RoutedEventArgs e)
    {
        ShellIntegration.Register();
        UpdateIntegrationStatus();
    }

    private void Unregister_OnClick(object sender, RoutedEventArgs e)
    {
        ShellIntegration.Unregister();
        UpdateIntegrationStatus();
    }

    // ----- Support ---------------------------------------------------------------------------------

    private void ShowSupportMessage(string text)
    {
        SupportMessage.Text = text;
        SupportMessage.Visibility = Visibility.Visible;
    }

    private void Donate_OnClick(object sender, RoutedEventArgs e)
    {
        if (!Links.Open(Links.Donate)) ShowSupportMessage("Open " + Links.Donate + " in your browser to donate.");
    }

    private void Source_OnClick(object sender, RoutedEventArgs e)
    {
        if (!Links.Open(Links.Source)) ShowSupportMessage("The source code is at " + Links.Source);
    }

    // ----- Plan ----------------------------------------------------------------------------------

    private string _pricingUrl = "https://api.pantelis.us/cw/";

    /// <summary>Show the free allowance or the subscription.</summary>
    private void ShowPlan(JsonObject? s, string? error)
    {
        if (s is null) { PlanTitle.Text = "Plan unknown"; PlanDetail.Text = error ?? "The engine is not connected."; return; }
        _pricingUrl = (string?)s["pricing_url"] ?? _pricingUrl;
        string plan = (string?)s["plan"] ?? "";
        PlanTitle.Text = plan switch
        {
            "free" => "Free allowance",
            "limit" => "Free allowance used",
            "subscribed" => "Subscribed",
            _ => "No limits in this copy",
        };
        PlanDetail.Text = (string?)s["message"] ?? "";
        bool counted = plan is "free" or "limit";
        PlanBar.Visibility = counted ? Visibility.Visible : Visibility.Collapsed;
        if (counted)
        {
            PlanBar.Maximum = s["free_tokens"]?.GetValue<long>() ?? 1_000_000;
            PlanBar.Value = s["tokens_used"]?.GetValue<long>() ?? 0;
        }
        bool limited = plan != "unlimited";
        LicenceHint.Visibility = LicenceRow.Visibility = limited ? Visibility.Visible : Visibility.Collapsed;
        RemoveLicenceButton.Visibility = plan == "subscribed" ? Visibility.Visible : Visibility.Collapsed;
        SubscribeButton.Visibility = limited ? Visibility.Visible : Visibility.Collapsed;
        SubscribeButton.Content = plan == "subscribed" ? "Manage" : "Subscribe";
    }

    private async Task RefreshPlanAsync()
    {
        var client = await _service;
        var (status, error) = await ServiceManager.TryCallAsync(client, "licence_status");
        ShowPlan(status, error);
    }

    private async void Activate_OnClick(object sender, RoutedEventArgs e)
    {
        string key = LicenceKeyBox.Text.Trim();
        if (key.Length == 0) { LicenceMessage.Text = "Paste the licence key from your email first."; return; }
        LicenceMessage.Text = "Checking the key...";
        var client = await _service;
        var (status, error) = await ServiceManager.TryCallAsync(client, "licence_activate", new JsonObject { ["key"] = key });
        if (error is not null) { LicenceMessage.Text = error; return; }
        LicenceKeyBox.Text = "";
        LicenceMessage.Text = "Licence activated. Thank you!";
        ShowPlan(status, null);
    }

    private async void RemoveLicence_OnClick(object sender, RoutedEventArgs e)
    {
        var client = await _service;
        var (status, error) = await ServiceManager.TryCallAsync(client, "licence_remove");
        LicenceMessage.Text = error ?? "Licence removed from this computer.";
        ShowPlan(status, error);
    }

    private void Subscribe_OnClick(object sender, RoutedEventArgs e)
    {
        string url = SubscribeButton.Content as string == "Manage" ? "https://api.pantelis.us/cw/find" : _pricingUrl;
        if (!Links.Open(url)) LicenceMessage.Text = "Open " + url + " in your browser.";
    }

    public async Task RefreshAsync()
    {
        SelectTheme(AppSettings.Current.Theme);

        _ = RefreshPlanAsync();
        var client = await _service;
        var (info, error) = await ServiceManager.TryCallAsync(client, "get_info");

        InfoGrid.Children.Clear();
        InfoGrid.RowDefinitions.Clear();
        if (info is null)
        {
            AddRow("Engine", error ?? "Not connected", danger: true);
            return;
        }

        var policy = info["policy"] as JsonObject;
        AddRow("Policy", $"{policy?["name"]} {policy?["version"]}");
        AddRow("Rule packs", Join(info["rule_packs"]));
        AddRow("Name recognition (BERT NER)", info["ner_enabled"]?.GetValue<bool>() == true ? "On" : "Off — model files not found");
        AddRow("Vault retention", $"{policy?["expiry_days"]} days");
        bool auditOk = info["audit_ok"]?.GetValue<bool>() != false;
        AddRow("Audit log", $"{info["audit_mode"]} — {info["audit_records"]} record(s) this run" +
                            (auditOk ? "" : " — TAMPERING DETECTED"), danger: !auditOk);
        AddRow("Data folder (vault, settings)", (string?)info["data_folder"] ?? "");
        AddRow("Supported files", Join(info["supported"], " "));
    }

    private static string Join(JsonNode? array, string separator = ", ") =>
        array is JsonArray a ? string.Join(separator, a.Select(x => (string?)x)) : "";

    private void AddRow(string label, string value, bool danger = false)
    {
        int row = InfoGrid.RowDefinitions.Count;
        InfoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var key = new TextBlock { Text = label, Margin = new Thickness(0, 4, 12, 4), TextWrapping = TextWrapping.Wrap };
        key.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var val = new TextBlock
        {
            Text = value,
            Margin = new Thickness(0, 4, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 12.5,
        };
        if (danger) val.SetResourceReference(TextBlock.ForegroundProperty, "Danger");

        Grid.SetRow(key, row);
        Grid.SetRow(val, row);
        Grid.SetColumn(val, 1);
        InfoGrid.Children.Add(key);
        InfoGrid.Children.Add(val);
    }

    private void SelectTheme(string theme)
    {
        foreach (ComboBoxItem item in ThemeBox.Items)
            if ((string)item.Tag == theme) { ThemeBox.SelectedItem = item; return; }
        ThemeBox.SelectedIndex = 0;
    }

    private void Theme_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ThemeBox.SelectedItem is not ComboBoxItem item) return;
        string theme = (string)item.Tag;
        if (AppSettings.Current.Theme == theme) return;
        AppSettings.Current.Theme = theme;
        AppSettings.Current.Save();
        ThemeManager.Apply(theme);
    }

    private void OpenLegal_OnClick(object sender, RoutedEventArgs e)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "legal");
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }
}
