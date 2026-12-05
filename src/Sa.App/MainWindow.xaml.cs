using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Cloakwing.App.Views;
using Cloakwing.Client;

namespace Cloakwing.App;

public partial class MainWindow : Window
{
    private readonly MaskView _maskView;
    private readonly RehydrateView _rehydrateView;
    private readonly PolicyView _policyView;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };

    public MainWindow(Task<LocalServiceClient> service, string? initialFile)
    {
        InitializeComponent();

        NoticeText.Text = Disclaimers.MaskingRisk + " " + Disclaimers.HumanReview;

        _maskView = new MaskView(service, ShowToast);
        _rehydrateView = new RehydrateView(service, ShowToast) { Visibility = Visibility.Collapsed };
        _policyView = new PolicyView(service) { Visibility = Visibility.Collapsed };
        PageHost.Children.Add(_maskView);
        PageHost.Children.Add(_rehydrateView);
        PageHost.Children.Add(_policyView);

        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        ThemeManager.Changed += UpdateThemeButton;
        Closed += (_, _) => ThemeManager.Changed -= UpdateThemeButton;
        UpdateThemeButton();

        if (initialFile is not null)
            Loaded += async (_, _) => await _maskView.OpenPathAsync(initialFile);

        _policyView.OfficeChanged += RefreshOfficeBar;
        Loaded += (_, _) => RefreshOfficeBar();
        RefreshSupportBar();
    }

    // ----- Donation bar ------------------------------------------------------------------------------

    private void RefreshSupportBar() =>
        SupportBar.Visibility = AppSettings.Current.SupportBarHiddenUntilUtc is { } until && until > DateTime.UtcNow
            ? Visibility.Collapsed
            : Visibility.Visible;

    private void SupportDonate_OnClick(object sender, RoutedEventArgs e)
    {
        if (!Links.Open(Links.Donate)) ShowToast("Open " + Links.Donate + " in your browser to donate.");
    }

    private void SupportSource_OnClick(object sender, RoutedEventArgs e)
    {
        if (!Links.Open(Links.Source)) ShowToast("The source code is at " + Links.Source);
    }

    private void SupportHide_OnClick(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.SupportBarHiddenUntilUtc = DateTime.UtcNow.AddDays(60);
        AppSettings.Current.Save();
        RefreshSupportBar();
        ShowToast("Hidden for now. You can still donate from Policy & audit, any time.");
    }

    /// <summary>A later launch (Explorer, "Open with") handed files to this window.</summary>
    public async void OpenFromOutside(string[] paths)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        string? file = paths.FirstOrDefault(File.Exists);
        if (file is null) return;
        TabMask.IsChecked = true;
        await _maskView.OpenPathAsync(file);
    }

    public void SelectTab(string name)
    {
        if (name == "rehydrate") TabRehydrate.IsChecked = true;
        else if (name == "policy") TabPolicy.IsChecked = true;
        else TabMask.IsChecked = true;
    }

    // ----- Word / Excel bar ------------------------------------------------------------------------

    private enum BarMode { Hidden, Offer, Reenable, OtherCopy, Restart }
    private BarMode _bar = BarMode.Hidden;
    private bool _offerPutOff;                        // the sidebar is not in Office and the offer was put off
    private readonly OfficeIntegration _office = OfficeIntegration.ForThisApp();

    /// <summary>Decide from the registry whether the bar is needed, and which one.</summary>
    private void RefreshOfficeBar()
    {
        if (_bar == BarMode.Restart) return;          // keep "restart Word and Excel" until dismissed
        OfficeBarKind kind;
        try
        {
            var status = _office.Status();
            kind = OfficeIntegration.BarFor(status, AppSettings.Current.OfficeOfferDismissed, _office.AddinAvailable);
            _offerPutOff = kind == OfficeBarKind.None && AppSettings.Current.OfficeOfferDismissed && !AppSettings.Current.OfficeTurnedOff &&
                           OfficeIntegration.BarFor(status, dismissed: false, _office.AddinAvailable) == OfficeBarKind.Offer;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            kind = OfficeBarKind.None;                // registry not readable: say nothing
            _offerPutOff = false;
        }
        ShowBar(kind switch
        {
            OfficeBarKind.Offer => BarMode.Offer,
            OfficeBarKind.Reenable => BarMode.Reenable,
            OfficeBarKind.OtherCopy => BarMode.OtherCopy,
            _ => BarMode.Hidden,
        });
    }

    private void ShowBar(BarMode mode)
    {
        _bar = mode;
        OfficeBar.Visibility = mode == BarMode.Hidden ? Visibility.Collapsed : Visibility.Visible;
        // The header button keeps the offer one click away after "Not now".
        OfficeChip.Visibility = mode == BarMode.Hidden && _offerPutOff ? Visibility.Visible : Visibility.Collapsed;
        OfficeBarSecondary.Visibility = Visibility.Visible;
        OfficeBarIcon.Text = "";                // document
        switch (mode)
        {
            case BarMode.Offer:
                OfficeBarTitle.Text = "Mask documents right inside Word and Excel";
                OfficeBarText.Text = "Turn on the Cloakwing sidebar: a button on the Home tab that scans the open document, " +
                                     "highlights what will be masked and creates the masked copy, without leaving Word or Excel.";
                OfficeBarPrimary.Content = "Enable in Word & Excel";
                OfficeBarSecondary.Content = "Not now";
                break;
            case BarMode.Reenable:
                OfficeBarIcon.Text = "";        // warning
                OfficeBarTitle.Text = "The Word/Excel sidebar was switched off";
                OfficeBarText.Text = "Word or Excel turned the Cloakwing sidebar off, usually after a slow start or a crash.";
                OfficeBarPrimary.Content = "Re-enable";
                OfficeBarSecondary.Content = "Not now";
                break;
            case BarMode.OtherCopy:
                OfficeBarTitle.Text = "Word and Excel use another copy of the sidebar";
                OfficeBarText.Text = "They are loading the sidebar from another copy of Cloakwing, not this one.";
                OfficeBarPrimary.Content = "Use this version";
                OfficeBarSecondary.Content = "Not now";
                break;
            case BarMode.Restart:
                OfficeBarIcon.Text = "";        // check mark
                bool running = OfficeIntegration.RunningOffice().Count > 0;
                OfficeBarTitle.Text = running ? "Almost done: restart Word and Excel" : "The sidebar is on";
                OfficeBarText.Text = running
                    ? "Word and Excel pick this up when they start: close and reopen them. \"Apply now\" asks them to close; they still offer to save your work."
                    : "The Cloakwing button is on the Home tab the next time you open Word or Excel.";
                OfficeBarPrimary.Content = running ? "Apply now" : "OK";
                OfficeBarSecondary.Content = "Later";
                OfficeBarSecondary.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
        Glow(mode == BarMode.Offer || mode == BarMode.Reenable);
    }

    /// <summary>A soft pulse around the main button, a few times, to draw the eye without nagging.</summary>
    private void Glow(bool on)
    {
        OfficeBarGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, null);
        OfficeBarGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, null);
        OfficeBarGlow.Opacity = 0;
        if (!on || !SystemParameters.ClientAreaAnimation) return;   // respects "show animations" being off
        var pulse = new System.Windows.Media.Animation.DoubleAnimation(0, 0.9, TimeSpan.FromSeconds(0.9))
        {
            AutoReverse = true,
            RepeatBehavior = new System.Windows.Media.Animation.RepeatBehavior(4),
            BeginTime = TimeSpan.FromSeconds(0.6),
            EasingFunction = new System.Windows.Media.Animation.SineEase(),
        };
        var blur = new System.Windows.Media.Animation.DoubleAnimation(4, 22, TimeSpan.FromSeconds(0.9))
        {
            AutoReverse = true,
            RepeatBehavior = new System.Windows.Media.Animation.RepeatBehavior(4),
            BeginTime = TimeSpan.FromSeconds(0.6),
            EasingFunction = new System.Windows.Media.Animation.SineEase(),
        };
        OfficeBarGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, pulse);
        OfficeBarGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, blur);
    }

    /// <summary>The header button: bring the offer back after "Not now".</summary>
    private void OfficeChip_OnClick(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.OfficeOfferDismissed = false;
        AppSettings.Current.OfficeTurnedOff = false;
        AppSettings.Current.Save();
        RefreshOfficeBar();
    }

    private void OfficeBarPrimary_OnClick(object sender, RoutedEventArgs e)
    {
        if (_bar == BarMode.Restart)
        {
            if (OfficeIntegration.RunningOffice().Count > 0) OfficeIntegration.AskOfficeToClose();
            _bar = BarMode.Hidden;
            RefreshOfficeBar();
            return;
        }
        try
        {
            _office.Enable();
            ShowBar(BarMode.Restart);
            _policyView.RefreshOffice();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or BadImageFormatException)
        {
            ShowToast("Could not add the sidebar: " + ex.Message);
        }
    }

    private void OfficeBarSecondary_OnClick(object sender, RoutedEventArgs e)
    {
        // "Not now" to the offer is remembered. For the others it only hides the bar for this run.
        if (_bar is BarMode.Offer or BarMode.OtherCopy)
        {
            AppSettings.Current.OfficeOfferDismissed = true;
            AppSettings.Current.Save();
            _bar = BarMode.Hidden;
            RefreshOfficeBar();                       // hides the card; the header button stays
            return;
        }
        ShowBar(BarMode.Hidden);
    }

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ----- tabs ----------------------------------------------------------------------------------

    private void Tab_OnChecked(object sender, RoutedEventArgs e)
    {
        if (_maskView is null) return; // fired by InitializeComponent before the views exist
        _maskView.Visibility = TabMask.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _rehydrateView.Visibility = TabRehydrate.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _policyView.Visibility = TabPolicy.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (TabRehydrate.IsChecked == true) _ = _rehydrateView.RefreshAsync();
        if (TabPolicy.IsChecked == true) _ = _policyView.RefreshAsync();
    }

    // ----- keyboard + drag and drop --------------------------------------------------------------

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && TabMask.IsChecked == true)
        {
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            if (e.Key == Key.O) { e.Handled = true; await _maskView.OpenWithDialogAsync(); }
            else if (e.Key == Key.S) { e.Handled = true; await _maskView.SaveAsync(saveAs: shift); }
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        string? file = files.FirstOrDefault(File.Exists);
        if (file is null) return;
        TabMask.IsChecked = true;
        await _maskView.OpenPathAsync(file);
    }

    // ----- window chrome -------------------------------------------------------------------------

    private void OnSourceInitialized(object? sender, EventArgs e) => ThemeManager.ApplyTitleBar(this);

    private void OnStateChanged(object? sender, EventArgs e)
    {
        // A maximized borderless window overhangs the screen by the resize border; pad it back in.
        if (WindowState == WindowState.Maximized)
        {
            var t = SystemParameters.WindowResizeBorderThickness;
            RootBorder.Margin = new Thickness(t.Left + 4, t.Top + 4, t.Right + 4, t.Bottom + 4);
            RootBorder.BorderThickness = new Thickness(0);
            MaximizeButton.Content = "";
            MaximizeButton.ToolTip = "Restore";
        }
        else
        {
            RootBorder.Margin = new Thickness(0);
            RootBorder.BorderThickness = new Thickness(1);
            MaximizeButton.Content = "";
            MaximizeButton.ToolTip = "Maximize";
        }
    }

    private void UpdateThemeButton()
    {
        // Sun while dark (click for bright), moon while bright (click for dark).
        ThemeButton.Content = ThemeManager.IsDark ? "" : "";
        ThemeButton.ToolTip = ThemeManager.IsDark ? "Switch to the bright theme" : "Switch to the dark theme";
    }

    private void Theme_OnClick(object sender, RoutedEventArgs e) => ThemeManager.Toggle();

    private void Minimize_OnClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_OnClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
