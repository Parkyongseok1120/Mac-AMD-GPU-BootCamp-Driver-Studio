using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AMD.BootCamp.WinUI.Models;
using AMD.BootCamp.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace AMD.BootCamp.WinUI;

public sealed partial class MainWindow : Window
{
    private const string Dash = "—";

    private readonly AppLogger _log = new();
    private readonly ProfileCatalog _profiles;
    private readonly HardwareService _hardware = new();
    private readonly PowerShellBridge _bridge;
    private readonly PackageService _packages;
    private readonly SystemOperationsService _system;
    private readonly DriverDownloadService _downloads;
    private readonly AppSettingsService _settingsService = new();
    private readonly LocalizationService _localization = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly ConcurrentQueue<string> _pendingLogLines = new();
    private int _logFlushScheduled;
    private ScrollViewer? _logScrollViewer;
    private bool _logFollow = true;
    private bool _logAdjusting;

    private AppSettings _settings = new();
    private IReadOnlyList<DriverProfile> _loadedProfiles = [];
    private PackageAuditResult? _audit;
    private string? _auditGpuName;
    private string? _preparedRoot;
    private string? _lastDownloadedInstaller;

    // System status is queried in the background and rendered from this cache, so a language
    // change or a page switch never needs another multi-second query.
    private SecurityStatus? _status;
    private string? _statusError;
    private bool _statusLoading;
    private int _statusVersion;
    private bool _restartPending;
    private bool _restartPendingIsRestore;

    private bool _initialized;
    private bool _activationHandled;
    private bool _busy;
    private bool _busyProgressLocked;
    private CancellationTokenSource? _operationCts;
    private bool _dialogOpen;
    private bool _infoBarSticky;
    private bool _syncingLanguage;
    private bool _syncingProfileSelection;
    private bool _syncingToggles;
    private Action? _guideAction;

    private DriverProfile? SelectedProfile => ProfilePicker.SelectedItem as DriverProfile;

    private static bool ShowHiddenProfiles =>
        string.Equals(Environment.GetEnvironmentVariable("AMD_BOOTCAMP_SHOW_LEGACY_PROFILES"), "1", StringComparison.Ordinal);

    private static string AppVersion =>
        typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.1.1";

    private IEnumerable<DriverProfile> GetUserFacingProfiles() =>
        _loadedProfiles.Where(x => x.IsUserVisible || ShowHiddenProfiles);

    private DriverProfile? ResolveSelectableProfile(DriverProfile? preferred) =>
        preferred is { IsUserVisible: true } || (preferred is not null && ShowHiddenProfiles)
            ? preferred
            : GetUserFacingProfiles().FirstOrDefault();

    private string L(string key) => _localization[key];

    private string L(string key, params object?[] arguments)
    {
        try
        {
            return string.Format(CultureInfo.CurrentCulture, _localization[key], arguments);
        }
        catch (FormatException)
        {
            return _localization[key];
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        _profiles = new ProfileCatalog(_log);
        _bridge = new PowerShellBridge(_log);
        _packages = new PackageService(_log, _bridge);
        _system = new SystemOperationsService(_log, _bridge);
        _downloads = new DriverDownloadService(_log);
        ConfigureWindow();
        _log.LineAdded += Log_LineAdded;
        var recentLog = _log.ReadRecentLines();
        if (recentLog.Count > 0)
            LogTextBox.Text = string.Join(Environment.NewLine, recentLog) + Environment.NewLine;
        LogTextBox.Loaded += (_, _) => ScrollLogToEnd();
        Closed += (_, _) => _shutdown.Cancel();
        Activated += MainWindow_Activated;
    }

    private async void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_activationHandled) return;
        _activationHandled = true;
        await InitializeAsync();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private void ConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var id = Win32Interop.GetWindowIdFromWindow(hwnd);
        var window = AppWindow.GetFromWindowId(id);

        // AppWindow sizes are physical pixels: without the DPI scale the window is tiny on a
        // Retina panel, and without the work-area clamp it can be larger than a small screen.
        var scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
        var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Nearest).WorkArea;
        var width = (int)Math.Min(1180 * scale, area.Width);
        var height = (int)Math.Min(900 * scale, area.Height);
        window.Resize(new Windows.Graphics.SizeInt32(width, height));
        window.Move(new Windows.Graphics.PointInt32(
            area.X + Math.Max(0, (area.Width - width) / 2),
            area.Y + Math.Max(0, (area.Height - height) / 2)));
        if (window.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Min(920 * scale, area.Width);
            presenter.PreferredMinimumHeight = (int)Math.Min(640 * scale, area.Height);
        }
        MainNavigation.SelectedItem = OverviewNav;
    }

    // ---------------------------------------------------------------- start-up

    private async Task InitializeAsync()
    {
        try
        {
            var ct = _shutdown.Token;
            _settings = await _settingsService.LoadAsync(ct);
            var language = _settings.Language is "ko-KR" or "en-US"
                ? _settings.Language
                : CultureInfo.CurrentUICulture.Name.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? "ko-KR" : "en-US";
            _syncingLanguage = true;
            LanguagePicker.SelectedIndex = language == "ko-KR" ? 0 : 1;
            _syncingLanguage = false;
            await _localization.LoadAsync(language, ct);
            ApplyLanguage();

            _loadedProfiles = await _profiles.LoadAsync(ct);
            ProfilePicker.ItemsSource = GetUserFacingProfiles().ToList();
            var pendingResult = await _system.LoadInstallResultAsync(ct);

            DownloadFolderBox.Text = _settings.DownloadFolder;
            SourcePathBox.Text = string.IsNullOrWhiteSpace(_settings.SourceFolder) ? @"C:\AMD" : _settings.SourceFolder;
            if (File.Exists(_settings.LastDownloadedInstaller))
                _lastDownloadedInstaller = _settings.LastDownloadedInstaller;
            _syncingToggles = true;
            BlockWindowsUpdateToggle.IsOn = _settings.BlockWindowsUpdateDrivers;
            SettingsBlockWindowsUpdateToggle.IsOn = _settings.BlockWindowsUpdateDrivers;
            SuppressAdrenalinToggle.IsOn = _settings.SuppressAdrenalinUpdates;
            SettingsSuppressAdrenalinToggle.IsOn = _settings.SuppressAdrenalinUpdates;
            SecurityConsentCheck.IsChecked = _settings.SecurityConsentAccepted;
            _syncingToggles = false;

            // The profile of a just-finished install wins, then the one a package was prepared for.
            DriverProfile? initialProfile = null;
            if (pendingResult is { ProfileId.Length: > 0 })
                initialProfile = FindProfile(pendingResult.ProfileId);
            if (initialProfile is null && Directory.Exists(_settings.PreparedFolder))
                initialProfile = FindProfile(_settings.PreparedProfileId);
            SelectProfile(initialProfile);

            _initialized = true;
            ApplyLanguage();
            RefreshBackups();
            _log.Info($"AMD Boot Camp Driver Studio {AppVersion} started.");

            await RefreshStatusAsync();
            if (pendingResult is not null) await HandleWorkerResultAsync(pendingResult);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _initialized = true;
            _log.Error($"Start-up failed: {ex.Message}");
            ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
    }

    private DriverProfile? FindProfile(string id) =>
        _loadedProfiles.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Called by App for an exception nothing else handled. True if it was shown.</summary>
    public bool ReportUnhandledError(Exception exception)
    {
        if (!_initialized || _shutdown.IsCancellationRequested) return false;
        try
        {
            _log.Error($"Unhandled error: {exception}");
            ShowStatus(L("message.unexpectedError", exception.Message), InfoBarSeverity.Error);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------ busy / status bar

    /// <summary>
    /// Runs one long operation at a time and shows what it is doing in the bar above the page.
    /// Navigation stays available; only the actions that would conflict are disabled.
    /// </summary>
    private async Task<bool> RunBusyAsync(string text, Func<CancellationToken, Task> action, bool cancellable = false)
    {
        if (_busy)
        {
            ShowStatus(L("busy.inProgress"), InfoBarSeverity.Informational);
            return false;
        }

        _busy = true;
        _busyProgressLocked = false;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _operationCts = operation;
        BusyText.Text = text;
        OperationProgress.IsIndeterminate = true;
        OperationProgress.Value = 0;
        CancelBusyButton.Visibility = cancellable ? Visibility.Visible : Visibility.Collapsed;
        CancelBusyButton.IsEnabled = true;
        BusyRing.IsActive = true;
        BusyPanel.Visibility = Visibility.Visible;
        UpdateActionAvailability();
        try
        {
            await action(operation.Token);
            return true;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            _log.Warning("The operation was cancelled by the user.");
            ShowStatus(L("message.cancelled"), InfoBarSeverity.Informational);
            return false;
        }
        catch (Exception ex)
        {
            _log.Error(ex.Message);
            ShowStatus(DescribeError(ex), InfoBarSeverity.Error);
            return false;
        }
        finally
        {
            _operationCts = null;
            _busy = false;
            if (!_shutdown.IsCancellationRequested)
            {
                BusyRing.IsActive = false;
                BusyPanel.Visibility = Visibility.Collapsed;
                UpdateActionAvailability();
            }
        }
    }

    private void SetBusyText(string text)
    {
        if (_busy) BusyText.Text = text;
    }

    /// <param name="fraction">0 to 1.</param>
    private void SetBusyProgress(double fraction)
    {
        if (!_busy || _busyProgressLocked) return;
        OperationProgress.IsIndeterminate = false;
        OperationProgress.Value = Math.Clamp(fraction, 0, 1) * 100;
    }

    /// <summary>For a phase whose length is unknown: the bar runs until the operation ends.</summary>
    private void SetBusyIndeterminate()
    {
        if (!_busy) return;
        _busyProgressLocked = true;
        OperationProgress.IsIndeterminate = true;
    }

    private void CancelBusyButton_Click(object sender, RoutedEventArgs e)
    {
        CancelBusyButton.IsEnabled = false;
        _operationCts?.Cancel();
    }

    private void UpdateActionAvailability()
    {
        var idle = !_busy;
        var profile = SelectedProfile;
        var hasProfile = profile is not null;
        var requiresTestSigning = profile is not null && GetProfileMode(profile).RequiresTestSigning;
        var testSigningConfigured = _status is { TestSigningConfigured: true };

        ProfilePicker.IsEnabled = idle;
        DriverVersionList.IsEnabled = idle;
        BrowseDownloadedInstallerButton.IsEnabled = idle;
        RunDownloadedInstallerButton.IsEnabled = idle && hasProfile;
        DetectPackageButton.IsEnabled = idle && hasProfile;
        AuditButton.IsEnabled = idle && hasProfile;
        PrepareButton.IsEnabled = idle && hasProfile;
        InstallButton.IsEnabled = idle && hasProfile && _preparedRoot is not null;
        RestoreBackupButton.IsEnabled = idle && hasProfile && BackupList.SelectedItem is BackupEntry;
        EnableTestModeButton.IsEnabled = idle && requiresTestSigning && !testSigningConfigured;
        DisableTestModeButton.IsEnabled = idle && hasProfile && testSigningConfigured;
        ApplyDefaultsButton.IsEnabled = idle && hasProfile;
        RemoveCertificateButton.IsEnabled = idle && hasProfile && _status is { CertificateImported: true };
        RefreshStatusButton.IsEnabled = hasProfile && !_statusLoading;
    }

    private void ShowStatus(string message, InfoBarSeverity severity, string? actionText = null, Action? action = null)
    {
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        if (actionText is not null && action is not null)
        {
            var button = new Button { Content = actionText };
            button.Click += (_, _) => action();
            StatusInfoBar.ActionButton = button;
        }
        else
        {
            StatusInfoBar.ActionButton = null;
        }
        // A warning or an error stays until it is dismissed; a plain confirmation goes away
        // when the user moves on to another page.
        _infoBarSticky = severity is InfoBarSeverity.Error or InfoBarSeverity.Warning;
        StatusInfoBar.IsOpen = true;
    }

    private string DescribeError(Exception exception) => exception switch
    {
        HttpRequestException or TimeoutException => L("error.network", exception.Message),
        UnauthorizedAccessException => L("error.accessDenied", exception.Message),
        _ => exception.Message
    };

    private async Task<bool> ConfirmAsync(string title, string body, string? primaryText = null) =>
        await ShowDialogAsync(title, body, primaryText ?? L("action.continue"), L("action.cancel"))
        == ContentDialogResult.Primary;

    private async Task<ContentDialogResult> ShowDialogAsync(string title, string body, string? primaryText, string closeText)
    {
        // Only one ContentDialog may be open at a time; a second ShowAsync throws.
        if (_dialogOpen) return ContentDialogResult.None;
        _dialogOpen = true;
        try
        {
            for (var attempt = 0; MainNavigation.XamlRoot is null && attempt < 40; attempt++)
                await Task.Delay(50, _shutdown.Token);
            if (MainNavigation.XamlRoot is null) return ContentDialogResult.None;

            var font = (FontFamily)Application.Current.Resources["NanumRegular"];
            var dialog = new ContentDialog
            {
                XamlRoot = MainNavigation.XamlRoot,
                Title = title,
                FontFamily = font,
                Content = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    MaxWidth = 560,
                    Content = new TextBlock
                    {
                        Text = body,
                        FontFamily = font,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    }
                },
                CloseButtonText = closeText,
                DefaultButton = ContentDialogButton.Close
            };
            if (primaryText is not null) dialog.PrimaryButtonText = primaryText;
            return await dialog.ShowAsync();
        }
        catch (OperationCanceledException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // ------------------------------------------------------------------ system status

    private async Task RefreshStatusAsync()
    {
        var profile = SelectedProfile;
        var version = ++_statusVersion;
        if (profile is null)
        {
            _status = null;
            _statusError = null;
            _statusLoading = false;
            RenderStatus();
            return;
        }

        _statusLoading = true;
        _statusError = null;
        RenderStatus();
        try
        {
            var status = await _system.GetStatusAsync(profile, _shutdown.Token);
            if (version != _statusVersion) return;
            _status = status;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (version != _statusVersion) return;
            _status = null;
            _statusError = ex.Message;
            _log.Error($"System status query failed: {ex.Message}");
            ShowStatus(L("status.refreshFailed", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            if (version == _statusVersion && !_shutdown.IsCancellationRequested)
            {
                _statusLoading = false;
                RenderStatus();
            }
        }
    }

    private static bool DriverMatchesProfile(SecurityStatus status, DriverProfile profile) =>
        status.HardwarePresent &&
        string.Equals(status.DriverVersion, profile.DriverVersion, StringComparison.OrdinalIgnoreCase);

    private void RenderStatus()
    {
        var profile = SelectedProfile;
        if (profile is null)
        {
            ProfileStatusText.Text = L("profile.none");
            ProfileSummaryText.Text = string.Empty;
        }
        else
        {
            ProfileStatusText.Text = profile.DisplayName;
            ProfileSummaryText.Text = L("overview.profileSummary",
                profile.MarketingVersion, profile.DriverVersion, profile.SupportStatus);
        }

        var status = _status;
        if (profile is null || status is null)
        {
            var placeholder = _statusLoading ? L("common.checking") : Dash;
            GpuNameText.Text = placeholder;
            GpuStateText.Text = _statusError is null ? string.Empty : L("status.refreshFailed", _statusError);
            GpuCodeText.Text = string.Empty;
            DriverVersionText.Text = placeholder;
            DriverMatchText.Text = string.Empty;
            DriverInfText.Text = string.Empty;
            SecureBootText.Text = placeholder;
            TestModeText.Text = string.Empty;
        }
        else
        {
            if (status.HardwarePresent)
            {
                GpuNameText.Text = status.GpuName;
                var state = status.ProblemCode switch
                {
                    0 => L("status.deviceOk"),
                    43 => L("status.deviceProblem43"),
                    _ => L("status.deviceProblem", status.ProblemCode)
                };
                if (status.DeviceRebootRequired) state += $" · {L("status.deviceRebootRequired")}";
                GpuStateText.Text = state;
                // The instance suffix after the last backslash says nothing to the user.
                var hardwareId = status.HardwareId;
                var cut = hardwareId.LastIndexOf('\\');
                GpuCodeText.Text = cut > 4 ? hardwareId[..cut] : hardwareId;
            }
            else
            {
                GpuNameText.Text = L("status.notDetected");
                GpuStateText.Text = string.Empty;
                GpuCodeText.Text = L("status.supportedHardware", string.Join(", ", profile.SupportedHardwareIds));
            }

            if (!status.HardwarePresent || string.IsNullOrWhiteSpace(status.DriverVersion))
            {
                DriverVersionText.Text = status.HardwarePresent ? L("status.driverNone") : Dash;
                DriverMatchText.Text = string.Empty;
                DriverInfText.Text = string.Empty;
            }
            else
            {
                DriverVersionText.Text = status.DriverVersion;
                DriverMatchText.Text = DriverMatchesProfile(status, profile)
                    ? L("status.driverMatches", profile.MarketingVersion)
                    : L("status.driverDiffers", profile.MarketingVersion, profile.DriverVersion);
                var meta = new List<string>();
                if (!string.IsNullOrWhiteSpace(status.DriverProvider)) meta.Add(L("overview.driverMetaProvider", status.DriverProvider));
                if (!string.IsNullOrWhiteSpace(status.DriverDate)) meta.Add(L("overview.driverMetaDate", status.DriverDate));
                if (!string.IsNullOrWhiteSpace(status.DriverInf)) meta.Add(status.DriverInf);
                DriverInfText.Text = string.Join(" · ", meta);
            }

            SecureBootText.Text = L(status.SecureBootEnabled ? "status.secureBootOn" : "status.secureBootOff");
            TestModeText.Text = profile.KernelDriverModified
                ? DescribeTestSigning(status)
                : L(status.CertificateImported ? "status.certImported" : "status.certNotImported");
        }

        RenderSecurityCards();
        UpdateWorkflowGuide();
        UpdateActionAvailability();
    }

    private string DescribeTestSigning(SecurityStatus status) =>
        status.TestSigningActive
            ? L("status.testModeOn")
            : status.TestSigningConfigured
                ? L("status.testModePending")
                : L("status.testModeOff");

    /// <summary>The test-signing card on the Install page and the certificate card in Settings.</summary>
    private void RenderSecurityCards()
    {
        var profile = SelectedProfile;
        var status = _status;
        var requiresTestSigning = profile is not null && GetProfileMode(profile).RequiresTestSigning;
        var testSigningOn = status is { TestSigningConfigured: true } or { TestSigningActive: true };
        TestSigningCard.Visibility = requiresTestSigning || testSigningOn ? Visibility.Visible : Visibility.Collapsed;
        var testSigningText = status is null ? string.Empty : DescribeTestSigning(status);
        if (profile is not null && !requiresTestSigning && testSigningOn)
            testSigningText += $"\n{L("message.certModeNotRequired")}";
        TestSigningStateText.Text = testSigningText;

        var placeholder = _statusLoading ? L("common.checking") : Dash;
        var certificateState = status is null
            ? placeholder
            : L(status.CertificateImported ? "settings.certificatePresent" : "settings.certificateAbsent");
        CertificateStateText.Text = profile is null || string.IsNullOrWhiteSpace(profile.CertificateSubject)
            ? certificateState
            : $"{certificateState} · {profile.CertificateSubject}";
    }

    /// <summary>The "next step" card: tells the user where they are in the workflow.</summary>
    private void UpdateWorkflowGuide()
    {
        var profile = SelectedProfile;
        var status = _status;
        string text;
        string? actionText = null;
        Action? action = null;

        if (profile is null)
        {
            text = L("install.mode.selectProfile");
        }
        else if (status is null && _statusLoading)
        {
            text = L("common.checking");
        }
        else if (status is { HardwarePresent: false })
        {
            text = L("guide.noGpu");
        }
        else if (_restartPending ||
                 (status is not null && DriverMatchesProfile(status, profile) && status.DeviceRebootRequired))
        {
            text = L("guide.restart");
            actionText = L("action.restartNow");
            action = () => _ = RestartWithConfirmAsync();
        }
        else if (status is not null && DriverMatchesProfile(status, profile))
        {
            if (status.ProblemCode == 0)
            {
                text = L("guide.done");
            }
            else
            {
                text = L("guide.problem", status.ProblemCode);
                actionText = L("guide.action.backups");
                action = () => Navigate(BackupsNav);
            }
        }
        else if (_preparedRoot is not null)
        {
            text = L("guide.install");
            actionText = L("guide.action.install");
            action = () => Navigate(InstallNav);
        }
        else if (_audit is not null)
        {
            text = L("guide.prepare");
            actionText = L("guide.action.prepare");
            action = () => Navigate(PrepareNav);
        }
        else if (_lastDownloadedInstaller is not null)
        {
            text = L("guide.extract");
            actionText = L("guide.action.download");
            action = () => Navigate(DownloadsNav);
        }
        else
        {
            text = L("guide.download");
            actionText = L("guide.action.download");
            action = () => Navigate(DownloadsNav);
        }

        GuideText.Text = text;
        _guideAction = action;
        GuideActionButton.Content = actionText ?? string.Empty;
        GuideActionButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GuideActionButton_Click(object sender, RoutedEventArgs e) => _guideAction?.Invoke();

    private async void RefreshStatusButton_Click(object sender, RoutedEventArgs e) => await RefreshStatusAsync();

    // --------------------------------------------------- result of a detached install / restore

    private async Task HandleWorkerResultAsync(InstallResultSnapshot result)
    {
        var profile = FindProfile(result.ProfileId) ?? SelectedProfile;
        var status = _status;
        // Without a timestamp the restart cannot be told apart: verify against the live state.
        var restarted = result.CompletedAt is not { } completedAt || SystemOperationsService.BootTime > completedAt;

        if (!result.Success)
        {
            _system.ClearInstallResult();
            var lines = new List<string>();
            string title;
            if (result.IsRestore)
            {
                title = L("dialog.restoreResultFailureTitle");
                lines.Add(L("dialog.restoreResultFailureIntro"));
            }
            else
            {
                title = L("dialog.installResultFailureTitle");
                lines.Add(L(result.RollbackFailed
                    ? "dialog.installResultRollbackFailed"
                    : result.RolledBack
                        ? "dialog.installResultRolledBack"
                        : "dialog.installResultUnchanged"));
            }
            var summary = lines[0];
            lines.Add(string.Empty);
            if (!string.IsNullOrWhiteSpace(result.Error)) lines.Add(L("dialog.installResultError", result.Error));
            AppendCurrentDriver(lines, status);
            if (!string.IsNullOrWhiteSpace(result.BackupFolder)) lines.Add(L("dialog.installResultBackup", result.BackupFolder));
            if (!string.IsNullOrWhiteSpace(result.LogPath)) lines.Add(L("dialog.installResultLog", result.LogPath));

            if (result.RollbackFailed || result.IsRestore)
                ShowStatus(summary, InfoBarSeverity.Error, L("guide.action.backups"), () => Navigate(BackupsNav));
            else if (result.RolledBack && result.RebootRequired && !restarted)
                ShowStatus(summary, InfoBarSeverity.Error, L("action.restartNow"), () => _ = RestartWithConfirmAsync());
            else
                ShowStatus(summary, InfoBarSeverity.Error);
            await ShowDialogAsync(title, string.Join(Environment.NewLine, lines), null, L("action.close"));
            return;
        }

        if (result.RebootRequired && !restarted)
        {
            // Kept on disk: the outcome is verified the first time the app opens after the restart.
            _restartPending = true;
            _restartPendingIsRestore = result.IsRestore;
            UpdateWorkflowGuide();
            ShowRestartPendingNotice();
            return;
        }

        if (status is null) return; // The status query failed and said so; verify on the next start.
        _system.ClearInstallResult();

        if (result.IsRestore)
        {
            if (status.HardwarePresent && status.ProblemCode == 0)
            {
                ShowStatus(L("message.restoreVerified", status.DriverVersion), InfoBarSeverity.Success);
            }
            else
            {
                ShowStatus(L("message.restoreNeedsReview", status.ProblemCode), InfoBarSeverity.Warning,
                    L("guide.action.backups"), () => Navigate(BackupsNav));
            }
            return;
        }
        if (profile is null) return;

        var issues = new List<string>();
        var actualVersion = string.IsNullOrWhiteSpace(status.DriverVersion) ? Dash : status.DriverVersion;
        if (!status.HardwarePresent)
            issues.Add(L("dialog.installResultHardwareMissing"));
        else if (!DriverMatchesProfile(status, profile))
            issues.Add(L("dialog.installResultVersionMismatch", profile.DriverVersion, actualVersion));
        if (status.HardwarePresent && status.ProblemCode != 0)
            issues.Add(L("dialog.installResultProblemCode", status.ProblemCode));
        if (profile.KernelDriverModified && !status.TestSigningActive)
            issues.Add(L("dialog.installResultTestModeOff"));

        var details = new List<string>
        {
            L(issues.Count == 0 ? "dialog.installResultSuccessIntro" : "dialog.installResultWarningIntro"),
            string.Empty,
            L("dialog.installResultExpectedVersion", profile.DriverVersion)
        };
        AppendCurrentDriver(details, status);
        if (issues.Count > 0)
        {
            details.Add(string.Empty);
            details.Add(L("dialog.installResultDetectedIssues"));
            details.AddRange(issues.Select(x => $"• {x}"));
            details.Add(string.Empty);
        }
        if (!string.IsNullOrWhiteSpace(result.PackageRoot)) details.Add(L("dialog.installResultPackageRoot", result.PackageRoot));
        if (!string.IsNullOrWhiteSpace(result.BackupFolder)) details.Add(L("dialog.installResultBackup", result.BackupFolder));
        if (!string.IsNullOrWhiteSpace(result.LogPath)) details.Add(L("dialog.installResultLog", result.LogPath));

        if (issues.Count == 0)
        {
            ShowStatus(L("message.installResultApplied"), InfoBarSeverity.Success);
            await ShowDialogAsync(L("dialog.installResultSuccessTitle"), string.Join(Environment.NewLine, details),
                null, L("action.close"));
        }
        else
        {
            ShowStatus(L("message.installResultNeedsReview"), InfoBarSeverity.Warning,
                L("guide.action.backups"), () => Navigate(BackupsNav));
            var answer = await ShowDialogAsync(L("dialog.installResultWarningTitle"),
                string.Join(Environment.NewLine, details), L("guide.action.backups"), L("action.close"));
            if (answer == ContentDialogResult.Primary) Navigate(BackupsNav);
        }
    }

    private void ShowRestartPendingNotice() =>
        ShowStatus(L(_restartPendingIsRestore ? "message.restorePendingRestart" : "message.installPendingRestart"),
            InfoBarSeverity.Warning, L("action.restartNow"), () => _ = RestartWithConfirmAsync());

    private void AppendCurrentDriver(List<string> lines, SecurityStatus? status)
    {
        if (status is null) return;
        lines.Add(L("dialog.installResultActualVersion",
            string.IsNullOrWhiteSpace(status.DriverVersion) ? Dash : status.DriverVersion));
        lines.Add(L("dialog.installResultDriverInf",
            string.IsNullOrWhiteSpace(status.DriverInf) ? Dash : status.DriverInf));
    }

    // ------------------------------------------------------------------- navigation

    private void Navigate(NavigationViewItem item) => MainNavigation.SelectedItem = item;

    private void MainNavigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is not string tag) return;
        OverviewView.Visibility = tag == "overview" ? Visibility.Visible : Visibility.Collapsed;
        PackageView.Visibility = tag == "package" ? Visibility.Visible : Visibility.Collapsed;
        DownloadsView.Visibility = tag == "downloads" ? Visibility.Visible : Visibility.Collapsed;
        PrepareView.Visibility = tag == "prepare" ? Visibility.Visible : Visibility.Collapsed;
        InstallView.Visibility = tag == "install" ? Visibility.Visible : Visibility.Collapsed;
        BackupsView.Visibility = tag == "backups" ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        if (StatusInfoBar.IsOpen && !_infoBarSticky) StatusInfoBar.IsOpen = false;
        if (tag == "backups" && _initialized) RefreshBackups();
    }

    // --------------------------------------------------------------------- language

    private async void LanguagePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _syncingLanguage ||
            LanguagePicker.SelectedItem is not ComboBoxItem { Tag: string language }) return;
        try
        {
            await _localization.LoadAsync(language, _shutdown.Token);
            _settings.Language = language;
            ApplyLanguage();
            RefreshBackups();
            // A notice written in the previous language would stay on screen otherwise.
            if (_restartPending) ShowRestartPendingNotice();
            else StatusInfoBar.IsOpen = false;
            await SaveSettingsQuietlyAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Error($"The language could not be changed: {ex.Message}");
            ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void ApplyLanguage()
    {
        Title = L("app.title");
        AppTitleText.Text = L("app.title");
        AppSubtitleText.Text = L("app.subtitle");
        OverviewNav.Content = L("nav.overview");
        PackageNav.Content = L("nav.package");
        DownloadsNav.Content = L("nav.downloads");
        PrepareNav.Content = L("nav.prepare");
        InstallNav.Content = L("nav.install");
        BackupsNav.Content = L("nav.backups");
        SettingsNav.Content = L("nav.settings");
        CancelBusyButton.Content = L("action.cancelOperation");

        OverviewHeading.Text = L("overview.heading");
        RefreshStatusButton.Content = L("action.refresh");
        GuideHeading.Text = L("guide.heading");
        GpuCardLabel.Text = L("overview.gpu");
        DriverCardLabel.Text = L("overview.driver");
        SecurityCardLabel.Text = L("overview.security");
        VersionHintText.Text = L("overview.versionHint");
        ProfileStatusLabel.Text = L("overview.profile");
        ProfileStatusDetail.Text = L("overview.profileDetail");
        DriverBasisNoticeText.Text = L("overview.driverBasis");
        CreatorLink.Content = L("action.creatorLink");

        DownloadsHeading.Text = L("downloads.heading");
        DownloadsDescription.Text = L("downloads.description");
        DetectedWindowsText.Text = L("downloads.detectedWindows", DriverProfile.CurrentWindowsDisplayName);
        UnifiedPackageNoticeText.Text = L("downloads.unifiedPackage");
        DownloadBasisNoticeText.Text = L("downloads.driverBasis");
        DownloadFolderLabel.Text = L("downloads.folder");
        BrowseDownloadFolderButton.Content = L("action.browse");
        DownloadResultLabel.Text = L("downloads.result");
        RunDownloadedInstallerButton.Content = L("action.runInstaller");
        BrowseDownloadedInstallerButton.Content = L("action.chooseInstaller");
        DetectPackageButton.Content = L("action.detectPackage");

        PackageHeading.Text = L("package.heading");
        PackageDescription.Text = L("package.description");
        ProfilePickerLabel.Text = L("package.profile");
        SourceFolderLabel.Text = L("package.source");
        SourcePathBox.PlaceholderText = L("package.placeholder");
        AdditionalSourcePathBox.PlaceholderText = L("package.placeholder");
        BrowseSourceButton.Content = L("action.browse");
        BrowseAdditionalSourceButton.Content = L("action.browse");
        AuditButton.Content = L("action.audit");
        AuditResultLabel.Text = L("package.result");

        PrepareHeading.Text = L("prepare.heading");
        PrepareDescription.Text = L("prepare.description");
        OutputFolderLabel.Text = L("prepare.output");
        BrowseOutputButton.Content = L("action.browse");
        PrepareButton.Content = L("action.prepare");
        PreparedPackageLabel.Text = L("prepare.result");

        InstallHeading.Text = L("install.heading");
        InstallDescription.Text = L("install.description");
        InstallPreparedLabel.Text = L("install.prepared");
        InstallWhatHappensText.Text = L("install.whatHappens");
        InstallUpdatesNoteText.Text = L("install.updatesNote");
        BlockWindowsUpdateToggle.Header = L("install.blockWu");
        SuppressAdrenalinToggle.Header = L("install.blockAdrenalin");
        InstallButton.Content = L("action.install");
        RestartButton.Content = L("action.restart");
        TestSigningLabel.Text = L("install.testSigning");
        EnableTestModeButton.Content = L("action.testMode");
        DisableTestModeButton.Content = L("action.disableTestMode");

        BackupsHeading.Text = L("backups.heading");
        BackupsDescription.Text = L("backups.description");
        BackupsEmptyText.Text = L("backups.empty");
        RefreshBackupsButton.Content = L("action.refreshBackups");
        OpenBackupFolderButton.Content = L("action.openBackupFolder");
        RestoreBackupButton.Content = L("action.restore");

        SettingsHeading.Text = L("settings.heading");
        SettingsDescription.Text = L("settings.description");
        SettingsUpdatesLabel.Text = L("settings.updates");
        SettingsBlockWindowsUpdateToggle.Header = L("install.blockWu");
        SettingsSuppressAdrenalinToggle.Header = L("install.blockAdrenalin");
        SettingsUpdatesDetail.Text = L("settings.updatesDetail");
        ApplyDefaultsButton.Content = L("action.applyDefaults");
        CertificateLabel.Text = L("settings.certificate");
        CertificateDetailText.Text = L("settings.certificateDetail");
        RemoveCertificateButton.Content = L("action.removeCertificate");
        SetupGuideLabel.Text = L("settings.setup");
        SetupGuideText.Text = L("settings.setupGuide");

        LogsHeading.Text = L("logs.heading");
        LogsDescription.Text = L("logs.description");
        OpenLogFolderButton.Content = L("action.openLogFolder");
        ClearLogButton.Content = L("action.clearLog");
        SetLogPanelExpanded(_settings.LogPanelExpanded);

        foreach (var profile in _loadedProfiles)
        {
            profile.DownloadDisplayName = $"AMD {profile.MarketingVersion}";
            profile.DownloadActionText = L("action.downloadFor", DriverProfile.CurrentWindowsDisplayName);
            profile.OfficialPageActionText = L("action.officialPage");
            profile.WindowsCompatibilityText = L("downloads.compatibility");
        }
        // The cards bind to plain properties, so the list is rebuilt to pick up the new text.
        DriverVersionList.ItemsSource = _loadedProfiles.Count > 0 ? GetDownloadProfiles() : null;

        UpdateProfileModeUi();
        RenderDownloadState();
        RenderAuditState();
        RenderPreparedState();
        RenderStatus();
    }

    // --------------------------------------------------------------------- settings

    private void CollectSettings()
    {
        var downloadFolder = DownloadFolderBox.Text.Trim();
        if (downloadFolder.Length > 0) _settings.DownloadFolder = downloadFolder;
        var sourceFolder = SourcePathBox.Text.Trim();
        _settings.SourceFolder = sourceFolder.Length == 0 ? @"C:\AMD" : sourceFolder;
        var additional = AdditionalSourcePathBox.Text.Trim();
        if (additional.Length > 0 && SelectedProfile is { RequiresAdditionalSource: true } profile)
        {
            foreach (var source in profile.AdditionalSources)
                _settings.AdditionalSourceFolders[source.Id] = additional;
        }
    }

    private async Task SaveSettingsAsync(CancellationToken cancellationToken)
    {
        await _settingsGate.WaitAsync(cancellationToken);
        try
        {
            await _settingsService.SaveAsync(_settings, cancellationToken);
        }
        finally
        {
            _settingsGate.Release();
        }
    }

    private async Task SaveSettingsQuietlyAsync()
    {
        try
        {
            await SaveSettingsAsync(_shutdown.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Warning($"Settings could not be saved: {ex.Message}");
        }
    }

    /// <summary>The Install page and the Settings page show the same two switches.</summary>
    private async void UpdateToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingToggles || !_initialized || sender is not ToggleSwitch toggle) return;
        _syncingToggles = true;
        try
        {
            if (ReferenceEquals(toggle, BlockWindowsUpdateToggle) || ReferenceEquals(toggle, SettingsBlockWindowsUpdateToggle))
            {
                _settings.BlockWindowsUpdateDrivers = toggle.IsOn;
                BlockWindowsUpdateToggle.IsOn = toggle.IsOn;
                SettingsBlockWindowsUpdateToggle.IsOn = toggle.IsOn;
            }
            else
            {
                _settings.SuppressAdrenalinUpdates = toggle.IsOn;
                SuppressAdrenalinToggle.IsOn = toggle.IsOn;
                SettingsSuppressAdrenalinToggle.IsOn = toggle.IsOn;
            }
        }
        finally
        {
            _syncingToggles = false;
        }
        await SaveSettingsQuietlyAsync();
    }

    private async void SecurityConsentCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.SecurityConsentAccepted = SecurityConsentCheck.IsChecked.GetValueOrDefault();
        await SaveSettingsQuietlyAsync();
    }

    private async void ApplyDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(L("busy.applyDefaults"), async ct =>
        {
            var profile = RequireProfile();
            await _system.ConfigureDefaultsAsync(profile,
                _settings.BlockWindowsUpdateDrivers, _settings.SuppressAdrenalinUpdates, ct);
            ShowStatus(L("message.defaultsApplied"), InfoBarSeverity.Success);
        });
    }

    private async void RemoveCertificateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (SelectedProfile is { } selected && _status is { } current && DriverMatchesProfile(current, selected))
        {
            ShowStatus(L("message.certificateInUse"), InfoBarSeverity.Warning,
                L("guide.action.backups"), () => Navigate(BackupsNav));
            return;
        }
        if (!await ConfirmAsync(L("dialog.removeCertificateTitle"), L("dialog.removeCertificateBody"),
                L("action.removeCertificate"))) return;

        var completed = await RunBusyAsync(L("busy.removeCertificate"), async ct =>
        {
            var profile = RequireProfile();
            var removed = await _system.RemoveCertificateAsync(profile, ct);
            // The prepared package was signed with that certificate and can no longer be installed.
            _preparedRoot = null;
            _settings.PreparedFolder = string.Empty;
            _settings.PreparedProfileId = string.Empty;
            await SaveSettingsAsync(ct);
            RenderPreparedState();
            ShowStatus(removed > 0 ? L("message.certificateRemoved", removed) : L("message.certificateNone"),
                removed > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
        });
        if (completed) await RefreshStatusAsync();
    }

    // -------------------------------------------------------------------- downloads

    private List<DriverProfile> GetDownloadProfiles() =>
        GetUserFacingProfiles()
            .Where(x => x.HasInstallerForCurrentWindows)
            .GroupBy(x => $"{x.InstallerFileName}|{x.InstallerSha256}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderBy(ProfileSelectionPriority)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .First())
            .OrderByDescending(x => x.MarketingVersion, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void RenderDownloadState()
    {
        var path = _lastDownloadedInstaller;
        if (path is null || !File.Exists(path))
        {
            LastDownloadedText.Text = L("downloads.notDownloaded");
            DownloadProgressText.Text = L("downloads.progressIdle");
            DownloadProgressBar.Value = 0;
            return;
        }
        LastDownloadedText.Text = path;
        DownloadProgressBar.Value = 100;
        DownloadProgressText.Text = L("downloads.progressComplete", FormatBytes(new FileInfo(path).Length));
    }

    private void SetDownloadedInstaller(string path)
    {
        _lastDownloadedInstaller = path;
        _settings.LastDownloadedInstaller = path;
        RenderDownloadState();
        UpdateWorkflowGuide();
    }

    private void BrowseDownloadFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = SelectFolder(DownloadFolderBox.Text, L("downloads.folder"));
        if (folder is not null) DownloadFolderBox.Text = folder;
    }

    private async void BrowseDownloadedInstallerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var selectedPath = SelectInstallerFile(_lastDownloadedInstaller ?? DownloadFolderBox.Text.Trim());
        if (selectedPath is null) return;
        await RunBusyAsync(L("busy.verifyInstaller"), async ct =>
        {
            var (profile, result) = await _downloads.IdentifyInstallerAsync(selectedPath, _loadedProfiles, ct);
            SelectInstallProfileForDownloadedPackage(profile);
            SetDownloadedInstaller(result.Path);
            await SaveSettingsAsync(ct);
            ShowStatus(L("message.selectedInstallerVerified"), InfoBarSeverity.Success);
        }, cancellable: true);
    }

    private async void DownloadVersionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DriverProfile profile }) return;
        await RunBusyAsync(L("busy.download"), async ct =>
        {
            SelectInstallProfileForDownloadedPackage(profile);
            var result = await EnsureInstallerAsync(profile, ct);
            ShowStatus(L(result.ReusedExisting ? "message.reusedInstaller" : "message.downloadSuccess"),
                InfoBarSeverity.Success);
        }, cancellable: true);
    }

    private async Task<DriverDownloadResult> EnsureInstallerAsync(DriverProfile profile, CancellationToken cancellationToken)
    {
        var folder = DownloadFolderBox.Text.Trim();
        if (folder.Length == 0) throw new InvalidOperationException(L("error.downloadFolderRequired"));
        CollectSettings();
        DownloadProgressBar.Value = 0;
        DownloadProgressText.Text = L("downloads.progressStarting");
        try
        {
            var progress = new Progress<DownloadProgress>(UpdateDownloadProgress);
            var result = await _downloads.DownloadAsync(profile, folder, progress, cancellationToken);
            SetDownloadedInstaller(result.Path);
            await SaveSettingsAsync(cancellationToken);
            return result;
        }
        catch
        {
            // Do not leave a half-filled bar behind after a failure or a cancellation.
            RenderDownloadState();
            throw;
        }
    }

    private void UpdateDownloadProgress(DownloadProgress progress)
    {
        if (!_busy) return;
        DownloadProgressBar.Value = progress.Percent;
        if (progress.IsVerifying)
        {
            DownloadProgressText.Text = L("downloads.progressVerifying");
            SetBusyText(L("busy.verifyInstaller"));
            SetBusyIndeterminate();
            return;
        }

        SetBusyProgress(progress.Percent / 100);
        var total = progress.TotalBytes is > 0 ? FormatBytes(progress.TotalBytes.Value) : L("downloads.unknownSize");
        var eta = progress.EstimatedRemaining is { } remaining
            ? remaining.ToString(remaining.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss")
            : "--:--";
        DownloadProgressText.Text = L("downloads.progress",
            progress.Percent,
            FormatBytes(progress.BytesReceived),
            total,
            FormatBytes(progress.BytesPerSecond),
            eta);
    }

    private void OfficialPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DriverProfile profile }) return;
        try
        {
            DriverDownloadService.OpenOfficialPage(profile);
        }
        catch (Exception ex)
        {
            _log.Error(ex.Message);
            ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void RunDownloadedInstallerButton_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(L("busy.verifyInstaller"), async ct =>
        {
            var profile = RequireProfile();
            // An installer the user picked from another folder is used as it is; downloading the
            // same 600 MB file again into the download folder would be pointless.
            var installer = _lastDownloadedInstaller;
            if (installer is null || !await IsInstallerForProfileAsync(installer, profile, ct))
            {
                SetBusyText(L("busy.download"));
                installer = (await EnsureInstallerAsync(profile, ct)).Path;
            }
            DriverDownloadService.LaunchInstaller(installer);
            ShowStatus(L("message.extractorStarted"), InfoBarSeverity.Informational);
        }, cancellable: true);
    }

    private async Task<bool> IsInstallerForProfileAsync(string path, DriverProfile profile, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return false;
        try
        {
            await _downloads.IdentifyInstallerAsync(path, [profile], cancellationToken);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private async void DetectPackageButton_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(L("busy.detect"), async ct =>
        {
            var profile = RequireProfile();
            var searchRoots = new List<string>();
            var typed = SourcePathBox.Text.Trim();
            if (Directory.Exists(typed)) searchRoots.Add(typed);
            if (!searchRoots.Contains(@"C:\AMD", StringComparer.OrdinalIgnoreCase)) searchRoots.Add(@"C:\AMD");

            // Walking the disk can take a while: keep it off the UI thread.
            var candidates = await Task.Run(() => _packages.DiscoverPackageRoots(profile, searchRoots), ct);
            if (candidates.Count == 0)
            {
                ShowStatus(L("message.packageNotFound"), InfoBarSeverity.Warning);
                return;
            }

            SetBusyText(L("busy.audit"));
            var audit = await AuditCandidatesAsync(profile, candidates, ct);
            if (audit is null)
            {
                ShowStatus(L("message.packageNotValid"), InfoBarSeverity.Warning);
                return;
            }
            SetAudit(audit, null);
            await SaveSettingsAsync(ct);
            Navigate(PackageNav);
            ShowStatus(L("message.packageDetected"), InfoBarSeverity.Success);
        }, cancellable: true);
    }

    // ---------------------------------------------------------------------- package

    private void BrowseSourceButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = SelectFolder(SourcePathBox.Text, L("package.source"));
        if (folder is not null) SourcePathBox.Text = folder;
    }

    private void BrowseAdditionalSourceButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = SelectFolder(AdditionalSourcePathBox.Text, AdditionalSourceLabel.Text);
        if (folder is not null) AdditionalSourcePathBox.Text = folder;
    }

    private void BrowseOutputButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = SelectFolder(OutputPathBox.Text, L("prepare.output"));
        if (folder is not null) OutputPathBox.Text = folder;
    }

    private async Task<PackageAuditResult?> AuditCandidatesAsync(
        DriverProfile profile,
        IReadOnlyList<string> candidates,
        CancellationToken cancellationToken)
    {
        var progress = new Progress<double>(SetBusyProgress);
        foreach (var candidate in candidates)
        {
            try
            {
                return await _packages.AuditAsync(profile, candidate, progress, cancellationToken,
                    GetSupplementalSourcePaths(profile));
            }
            catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
            {
                _log.Warning($"Skipped non-matching package candidate {candidate}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// Verifies the package in the chosen folder. When the folder is a parent of the package
    /// (for example C:\AMD with several extracted versions), the right subfolder is searched for.
    /// </summary>
    private async Task<PackageAuditResult> AuditSelectedSourceAsync(DriverProfile profile, CancellationToken cancellationToken)
    {
        var path = SourcePathBox.Text.Trim();
        if (path.Length == 0) path = @"C:\AMD";
        try
        {
            try
            {
                return await _packages.AuditAsync(profile, path, new Progress<double>(SetBusyProgress),
                    cancellationToken, GetSupplementalSourcePaths(profile));
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or InvalidDataException && Directory.Exists(path))
            {
                SetBusyText(L("busy.detect"));
                var candidates = await Task.Run(() => _packages.DiscoverPackageRoots(profile, [path]), cancellationToken);
                SetBusyText(L("busy.audit"));
                var audit = await AuditCandidatesAsync(profile, candidates, cancellationToken);
                if (audit is not null) return audit;
                throw;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException(L("error.packageMissing", ex.Message), ex);
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("SHA-256", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(L("error.hashMismatch", ex.Message), ex);
        }
    }

    private void SetAudit(PackageAuditResult audit, string? gpuName)
    {
        _audit = audit;
        if (gpuName is not null) _auditGpuName = gpuName;
        SourcePathBox.Text = audit.PackageRoot;
        _settings.SourceFolder = audit.PackageRoot;
        RenderAuditState();
        UpdateWorkflowGuide();
    }

    private void RenderAuditState()
    {
        if (_audit is null)
        {
            AuditResultText.Text = L("package.notVerified");
            AuditDetailText.Text = string.Empty;
            return;
        }
        AuditResultText.Text = L("package.verified");
        var fileCount = _audit.Files.Count + (_audit.AdditionalSources?.Values.Sum(x => x.Files.Count) ?? 0);
        var detail = L("package.auditDetail", _audit.PackageRoot, fileCount);
        AuditDetailText.Text = _auditGpuName is null ? detail : $"{_auditGpuName}\n{detail}";
    }

    private async Task<DetectedGpu> RequireSupportedGpuAsync(DriverProfile profile, CancellationToken cancellationToken)
    {
        var gpus = await _hardware.DetectGpusAsync(cancellationToken);
        var match = gpus.FirstOrDefault(gpu => profile.SupportedHardwareIds.Any(id =>
            gpu.PnpDeviceId.StartsWith(id, StringComparison.OrdinalIgnoreCase)));
        return match ?? throw new InvalidOperationException(
            L("error.gpuMissing", string.Join(", ", profile.SupportedHardwareIds)));
    }

    private async void AuditButton_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(L("busy.audit"), async ct =>
        {
            var profile = RequireProfile();
            CollectSettings();
            var gpu = await RequireSupportedGpuAsync(profile, ct);
            var audit = await AuditSelectedSourceAsync(profile, ct);
            SetAudit(audit, gpu.Name);
            await SaveSettingsAsync(ct);
            Navigate(PrepareNav);
            ShowStatus(L("message.auditSuccess"), InfoBarSeverity.Success);
        }, cancellable: true);
    }

    // ---------------------------------------------------------------------- prepare

    private static string DefaultOutputPath(DriverProfile profile) =>
        $@"C:\AMD\BootCampDriverStudio\Prepared\AMD-{profile.MarketingVersion}-{profile.Id.Split('-').Last()}";

    private void RenderPreparedState()
    {
        if (_preparedRoot is null)
        {
            PreparedRootText.Text = L("prepare.notPrepared");
            InstallPreparedText.Text = L("install.notPrepared");
        }
        else
        {
            PreparedRootText.Text = _preparedRoot;
            InstallPreparedText.Text = _preparedRoot;
        }
        UpdateWorkflowGuide();
        UpdateActionAvailability();
    }

    private async void PrepareButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!SecurityConsentCheck.IsChecked.GetValueOrDefault())
        {
            ShowStatus(L("message.consentRequired"), InfoBarSeverity.Warning);
            return;
        }
        var prepared = await RunBusyAsync(L("busy.audit"), async ct =>
        {
            var profile = RequireProfile();
            CollectSettings();
            var output = OutputPathBox.Text.Trim();
            if (output.Length == 0) throw new InvalidOperationException(L("error.outputRequired"));

            var audit = await AuditSelectedSourceAsync(profile, ct);
            SetAudit(audit, null);

            var progress = new Progress<double>(SetBusyProgress);
            var stage = new Progress<string>(name =>
            {
                SetBusyText(L($"busy.prepare.{name}"));
                // Building the catalog reports no progress of its own.
                if (name == "sign") SetBusyIndeterminate();
            });
            var result = await _packages.PrepareAsync(audit, output, progress, ct, stage);

            _preparedRoot = result.OutputRoot;
            OutputPathBox.Text = result.OutputRoot;
            _settings.PreparedFolder = result.OutputRoot;
            _settings.PreparedProfileId = profile.Id;
            await SaveSettingsAsync(ct);
            RenderPreparedState();
            Navigate(InstallNav);
            ShowStatus(L("message.prepareSuccess"), InfoBarSeverity.Success);
        }, cancellable: true);
        // Preparing imports the signing certificate, which the status cards show.
        if (prepared) await RefreshStatusAsync();
    }

    // ---------------------------------------------------------------------- install

    private async void EnableTestModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (SelectedProfile is not { } selected) return;
        if (!GetProfileMode(selected).RequiresTestSigning)
        {
            ShowStatus(L("message.certModeNotRequired"), InfoBarSeverity.Informational);
            return;
        }
        if (!await ConfirmAsync(L("dialog.enableTestModeTitle"), L("dialog.enableTestModeBody"))) return;
        var changed = await RunBusyAsync(L("busy.testMode"), async ct =>
        {
            await _system.EnableTestSigningAsync(RequireProfile(), ct);
            ShowStatus(L("message.testModeSuccess"), InfoBarSeverity.Success,
                L("action.restartNow"), () => _ = RestartWithConfirmAsync());
        });
        if (changed) await RefreshStatusAsync();
    }

    private async void DisableTestModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await ConfirmAsync(L("dialog.disableTestModeTitle"), L("dialog.disableTestModeBody"))) return;
        var changed = await RunBusyAsync(L("busy.testMode"), async ct =>
        {
            await _system.DisableTestSigningAsync(RequireProfile(), ct);
            ShowStatus(L("message.disableTestModeSuccess"), InfoBarSeverity.Success,
                L("action.restartNow"), () => _ = RestartWithConfirmAsync());
        });
        if (changed) await RefreshStatusAsync();
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (SelectedProfile is not { } selected)
        {
            ShowStatus(L("message.profileRequired"), InfoBarSeverity.Warning);
            return;
        }
        var root = _preparedRoot;
        if (root is null || !Directory.Exists(root))
        {
            ShowStatus(L("message.prepareFirst"), InfoBarSeverity.Warning,
                L("guide.action.prepare"), () => Navigate(PrepareNav));
            return;
        }
        if (_status is { HardwarePresent: false })
        {
            ShowStatus(L("guide.noGpu"), InfoBarSeverity.Warning);
            return;
        }
        if (!await ConfirmAsync(L("dialog.installTitle"), L("dialog.installBody", selected.MarketingVersion),
                L("action.install"))) return;

        var workerId = 0;
        await RunBusyAsync(L("busy.validatePrepared"), async ct =>
        {
            var profile = RequireProfile();
            await _packages.ValidatePreparedAsync(profile, root, ct);
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("The current application executable could not be resolved.");
            _log.Warning(L("message.detachedInstallStarting"));
            workerId = _system.StartDetachedInstall(profile, root,
                _settings.BlockWindowsUpdateDrivers, _settings.SuppressAdrenalinUpdates,
                executable, _localization.Language);
            // Stay visible until the worker's own window is up, then hand over to it.
            SetBusyText(L("busy.openingWorker"));
            await SystemOperationsService.WaitForWorkerWindowAsync(workerId, TimeSpan.FromSeconds(6), ct);
        });
        if (workerId != 0) Close();
    }

    private async void RestartButton_Click(object sender, RoutedEventArgs e) => await RestartWithConfirmAsync();

    private async Task RestartWithConfirmAsync()
    {
        if (!await ConfirmAsync(L("dialog.restartTitle"), L("dialog.restartBody"), L("action.restartNow"))) return;
        try
        {
            _system.RestartComputer();
            ShowStatus(L("message.restarting"), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _log.Error(ex.Message);
            ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
    }

    // ---------------------------------------------------------------------- backups

    private void RefreshBackups()
    {
        IReadOnlyList<BackupEntry> entries;
        try
        {
            entries = _system.ListBackups();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning($"The backup list could not be read: {ex.Message}");
            entries = [];
        }

        var selectedPath = (BackupList.SelectedItem as BackupEntry)?.Path;
        foreach (var entry in entries)
        {
            var created = entry.CreatedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) ?? Path.GetFileName(entry.Path);
            var version = string.IsNullOrWhiteSpace(entry.DriverVersion) ? L("backups.unknown") : entry.DriverVersion;
            var date = string.IsNullOrWhiteSpace(entry.DriverDate) ? L("backups.unknown") : entry.DriverDate;
            entry.Title = L("backups.itemTitle", created, version);
            entry.Detail = L("backups.itemDetail", date, entry.Path);
        }
        BackupList.ItemsSource = entries;
        BackupList.SelectedItem = entries.FirstOrDefault(x => x.Path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
        BackupList.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BackupsEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateActionAvailability();
    }

    private void BackupList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActionAvailability();

    private void RefreshBackupsButton_Click(object sender, RoutedEventArgs e) => RefreshBackups();

    private void OpenBackupFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenFolder((BackupList.SelectedItem as BackupEntry)?.Path ?? SystemOperationsService.BackupRoot);

    private async void RestoreBackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (SelectedProfile is not { } profile)
        {
            ShowStatus(L("message.profileRequired"), InfoBarSeverity.Warning);
            return;
        }
        if (BackupList.SelectedItem is not BackupEntry backup)
        {
            ShowStatus(L("message.selectBackup"), InfoBarSeverity.Warning);
            return;
        }
        if (!await ConfirmAsync(L("dialog.restoreTitle"), L("dialog.restoreBody", backup.Title), L("action.restore"))) return;

        // Restoring swaps the display driver exactly like installing does, so it runs in the
        // same detached worker with its own progress window.
        var workerId = 0;
        await RunBusyAsync(L("busy.openingWorker"), async ct =>
        {
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("The current application executable could not be resolved.");
            _log.Warning(L("message.detachedRestoreStarting"));
            workerId = _system.StartDetachedRestore(profile, backup.Path, executable, _localization.Language);
            // A restore reaches the driver removal sooner than an install: wait a little less.
            await SystemOperationsService.WaitForWorkerWindowAsync(workerId, TimeSpan.FromSeconds(4), ct);
        });
        if (workerId != 0) Close();
    }

    // -------------------------------------------------------------------------- log

    private void Log_LineAdded(object? sender, string line)
    {
        // Script output now arrives line by line; batch it so a burst of lines costs one UI update.
        _pendingLogLines.Enqueue(line);
        if (Interlocked.Exchange(ref _logFlushScheduled, 1) == 0)
            DispatcherQueue.TryEnqueue(FlushLog);
    }

    private void FlushLog()
    {
        Interlocked.Exchange(ref _logFlushScheduled, 0);
        if (_shutdown.IsCancellationRequested) return;
        var added = new StringBuilder();
        while (_pendingLogLines.TryDequeue(out var line)) added.Append(line).Append(Environment.NewLine);
        if (added.Length == 0) return;
        var text = LogTextBox.Text + added;
        if (text.Length > 120_000) text = text[^80_000..];

        // Replacing the text moves the view back to the top: put it back where it belongs.
        var keepOffset = _logFollow ? (double?)null : GetLogScrollViewer()?.VerticalOffset;
        _logAdjusting = true;
        LogTextBox.Text = text;
        RestoreLogView(keepOffset);
    }

    private ScrollViewer? GetLogScrollViewer()
    {
        if (_logScrollViewer is not null) return _logScrollViewer;
        var scroll = FindDescendant<ScrollViewer>(LogTextBox);
        if (scroll is null) return null;
        // The view follows the newest line until the user scrolls up to read something, and
        // follows again once they scroll back down to the end.
        scroll.ViewChanged += (_, args) =>
        {
            if (_logAdjusting || args.IsIntermediate) return;
            _logFollow = scroll.VerticalOffset >= scroll.ScrollableHeight - 24;
        };
        return _logScrollViewer = scroll;
    }

    private void ScrollLogToEnd()
    {
        _logFollow = true;
        _logAdjusting = true;
        RestoreLogView(null);
    }

    /// <summary>
    /// A read-only TextBox does not scroll when its selection moves, so the newest lines stayed
    /// below the visible area; the inner ScrollViewer is moved instead, once the text is laid out.
    /// </summary>
    /// <param name="offset">The position to keep, or null to show the newest line.</param>
    private void RestoreLogView(double? offset) =>
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (_shutdown.IsCancellationRequested) return;
                var scroll = GetLogScrollViewer();
                if (scroll is null) return;
                scroll.UpdateLayout();
                scroll.ChangeView(null, offset ?? scroll.ScrollableHeight, null, true);
            }
            finally
            {
                _logAdjusting = false;
            }
        });

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void SetLogPanelExpanded(bool expanded)
    {
        LogTextBox.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ClearLogButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        LogsDescription.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleLogButton.Content = L(expanded ? "action.collapseLog" : "action.expandLog");
        if (expanded) ScrollLogToEnd();
    }

    private async void ToggleLogButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.LogPanelExpanded = !_settings.LogPanelExpanded;
        SetLogPanelExpanded(_settings.LogPanelExpanded);
        await SaveSettingsQuietlyAsync();
    }

    private void ClearLogButton_Click(object sender, RoutedEventArgs e)
    {
        // Only the view: the log file is the record of what was done to the system's drivers.
        LogTextBox.Text = string.Empty;
        ShowStatus(L("message.logCleared"), InfoBarSeverity.Informational);
    }

    private void OpenLogFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenFolder(Path.GetDirectoryName(_log.LogPath) ?? AppContext.BaseDirectory);

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
                ArgumentList = { folder }
            });
        }
        catch (Exception ex)
        {
            _log.Error(ex.Message);
            ShowStatus(DescribeError(ex), InfoBarSeverity.Error);
        }
    }

    // --------------------------------------------------------------------- profiles

    private void ProfilePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The picker already holds the new selection here; only the dependent state is stale.
        if (_syncingProfileSelection || ProfilePicker.SelectedItem is not DriverProfile) return;
        OnSelectedProfileChanged();
    }

    private void SelectProfile(DriverProfile? profile)
    {
        profile = ResolveSelectableProfile(profile);
        if (profile is null) return;
        var changed = !ReferenceEquals(SelectedProfile, profile);
        _syncingProfileSelection = true;
        try
        {
            ProfilePicker.SelectedItem = profile;
        }
        finally
        {
            _syncingProfileSelection = false;
        }
        if (changed || !_initialized) OnSelectedProfileChanged();
    }

    private void SelectInstallProfileForDownloadedPackage(DriverProfile downloadProfile)
    {
        var current = SelectedProfile;
        if (current is not null &&
            current.InstallerFileName.Equals(downloadProfile.InstallerFileName, StringComparison.OrdinalIgnoreCase) &&
            current.InstallerSha256.Equals(downloadProfile.InstallerSha256, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var installProfile = GetUserFacingProfiles()
            .Where(x => x.InstallerFileName.Equals(downloadProfile.InstallerFileName, StringComparison.OrdinalIgnoreCase) &&
                        x.InstallerSha256.Equals(downloadProfile.InstallerSha256, StringComparison.OrdinalIgnoreCase))
            .OrderBy(ProfileSelectionPriority)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        SelectProfile(installProfile ?? ResolveSelectableProfile(downloadProfile));
    }

    private void OnSelectedProfileChanged()
    {
        // Everything below was established for the previous profile.
        _audit = null;
        _auditGpuName = null;
        _preparedRoot = null;
        _status = null;
        _statusError = null;
        _restartPending = false;

        if (SelectedProfile is { } profile)
        {
            if (_settings.PreparedProfileId.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(_settings.PreparedFolder) &&
                File.Exists(Path.Combine(_settings.PreparedFolder, PackageService.ManifestFileName)))
            {
                _preparedRoot = _settings.PreparedFolder;
            }
            OutputPathBox.Text = _preparedRoot ?? DefaultOutputPath(profile);
            AdditionalSourcePanel.Visibility = profile.RequiresAdditionalSource ? Visibility.Visible : Visibility.Collapsed;
            if (profile.RequiresAdditionalSource)
            {
                var source = profile.AdditionalSources[0];
                AdditionalSourceLabel.Text = L("package.additionalSource", source.DisplayName);
                AdditionalSourcePathBox.Text = _settings.AdditionalSourceFolders.TryGetValue(source.Id, out var saved)
                    ? saved
                    : string.Empty;
            }
            else
            {
                AdditionalSourcePathBox.Text = string.Empty;
            }
        }

        UpdateProfileModeUi();
        RenderAuditState();
        RenderPreparedState();
        RenderStatus();
        if (_initialized) _ = RefreshStatusAsync();
    }

    private void UpdateProfileModeUi()
    {
        var profile = SelectedProfile;
        if (profile is null)
        {
            var hint = L("install.mode.selectProfile");
            PackageProfileModeText.Text = hint;
            PrepareProfileModeText.Text = hint;
            InstallProfileModeText.Text = hint;
            SecurityConsentText.Text = string.Empty;
            return;
        }

        var mode = GetProfileMode(profile);
        var text = $"{profile.DisplayName}\n{L("install.modeLabel")}: {mode.Title}\n{mode.Detail}";
        if (profile.InstallationMode.Equals("legacy-binary-patch", StringComparison.OrdinalIgnoreCase))
            text += $"\n\n{L("install.mode.binary.deprecated")}";
        PackageProfileModeText.Text = text;
        PrepareProfileModeText.Text = text;
        InstallProfileModeText.Text = text;
        SecurityConsentText.Text = mode.Consent;
        if (profile.RequiresAdditionalSource)
            AdditionalSourceLabel.Text = L("package.additionalSource", profile.AdditionalSources[0].DisplayName);
    }

    private (string Title, string Detail, string Consent, bool RequiresTestSigning) GetProfileMode(DriverProfile profile) =>
        profile.UsesBinaryPatch
            ? (L("install.mode.binary.title"), L("install.mode.binary.detail"), L("install.mode.binary.consent"), true)
            : (L("install.mode.whql.title"), L("install.mode.whql.detail"), L("install.mode.whql.consent"), false);

    private static int ProfileSelectionPriority(DriverProfile profile) => profile.InstallationMode switch
    {
        "whql-anchor" => 0,
        _ when profile.UsesBinaryPatch => 99,
        _ => 50
    };

    private IReadOnlyDictionary<string, string>? GetSupplementalSourcePaths(DriverProfile profile)
    {
        if (!profile.RequiresAdditionalSource) return null;
        var path = AdditionalSourcePathBox.Text.Trim();
        return profile.AdditionalSources.ToDictionary(
            source => source.Id,
            _ => path,
            StringComparer.OrdinalIgnoreCase);
    }

    private DriverProfile RequireProfile() =>
        SelectedProfile ?? throw new InvalidOperationException(L("message.profileRequired"));

    // ---------------------------------------------------------------------- helpers

    private string? SelectFolder(string currentPath, string description)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = description,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            InitialDirectory = Directory.Exists(currentPath) ? currentPath : string.Empty
        };
        var owner = new WinFormsWindow(WindowNative.GetWindowHandle(this));
        return dialog.ShowDialog(owner) == System.Windows.Forms.DialogResult.OK
            ? dialog.SelectedPath
            : null;
    }

    private string? SelectInstallerFile(string currentPath)
    {
        var initial = File.Exists(currentPath) ? Path.GetDirectoryName(currentPath) ?? string.Empty : currentPath;
        if (!Directory.Exists(initial)) initial = DownloadFolderBox.Text.Trim();
        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Title = L("downloads.chooseInstallerTitle"),
            Filter = L("downloads.installerFilter"),
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = Directory.Exists(initial) ? initial : string.Empty
        };
        var owner = new WinFormsWindow(WindowNative.GetWindowHandle(this));
        return dialog.ShowDialog(owner) == System.Windows.Forms.DialogResult.OK
            ? dialog.FileName
            : null;
    }

    private static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    private sealed class WinFormsWindow(nint handle) : System.Windows.Forms.IWin32Window
    {
        public nint Handle { get; } = handle;
    }
}
