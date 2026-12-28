using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using FTBELauncher.Models;
using FTBELauncher.Services;
using Microsoft.Win32;

namespace FTBELauncher;

public partial class MainWindow : Window
{
    private const string DiscordUrl = "https://discord.gg/TsxjC6DnC7";

    private readonly ConfigService _configService = new();
    private readonly CommunityService _community = new();
    private readonly RemoteCommunityService _remoteCommunity = new();
    private readonly DispatcherTimer _communityTimer;
    private readonly DispatcherTimer _remoteTimer;
    private List<NewsItem> _allNews;
    private readonly DispatcherTimer _toastTimer;
    private string? _selectedChatLogin;
    private bool _communicatorRefreshing;
    private List<CommunicatorUserVm> _communicatorAllUsers = new();
    private bool _remoteSyncBusy;
    private string _remoteLastError = "";
    private readonly DispatcherTimer _presenceTimer;
    private int _lastUnreadTotal;
    private bool _notifyBaselineReady;
    private static bool _notifySoundExtracted;
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFileName = 0x00020000;

    private LauncherConfig _config;
    private Action? _modalPrimaryCallback;
    private Action? _modalTertiaryCallback;
    private LauncherUpdateManifest? _availableLauncherUpdate;
    private GameUpdateManifest? _availableGameUpdate;
    private string _activeNewsFilter = "ВСЕ";
    private NewsSource _newsSource = NewsSource.Demo;
    private bool _isDemoNews;
    private bool _isBusy;
    private bool _isInstalling;
    private bool _isClosed;
    private bool _newsRefreshing;
    private DateTime _lastNewsRefreshUtc = DateTime.MinValue;
    private DevSession? _devSession;

    public MainWindow()
    {
        InitializeComponent();

        _config = _configService.Load();
        var newsSnapshot = NewsService.LoadInitialNews();
        _allNews = newsSnapshot.Items.ToList();
        _newsSource = newsSnapshot.Source;
        _isDemoNews = newsSnapshot.IsDemo;
        NewsItemsControl.ItemsSource = _allNews;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3200) };
        _toastTimer.Tick += ToastTimer_Tick;

        _communityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _communityTimer.Tick += CommunityTimer_Tick;
        _communityTimer.Start();

        _remoteTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _remoteTimer.Tick += RemoteTimer_Tick;
        _remoteTimer.Start();

        _presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _presenceTimer.Tick += PresenceTimer_Tick;
        _presenceTimer.Start();

        Loaded += MainWindow_Loaded;
        Activated += MainWindow_Activated;
        Closed += MainWindow_Closed;
        PreviewKeyDown += MainWindow_PreviewKeyDown;

        var workArea = SystemParameters.WorkArea;
        if (Width > workArea.Width - 40)
        {
            Width = Math.Max(MinWidth, workArea.Width - 40);
        }

        if (Height > workArea.Height - 40)
        {
            Height = Math.Max(MinHeight, workArea.Height - 40);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WindowProc);
        }
    }

    private const int WmGetMinMaxInfo = 0x0024;

    private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        var monitor = MonitorFromWindow(hwnd, 2);
        if (monitor == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var info = new NativeMonitorInfo { cbSize = Marshal.SizeOf<NativeMonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return IntPtr.Zero;
        }

        var work = info.rcWork;
        var screen = info.rcMonitor;
        var minMax = Marshal.PtrToStructure<NativeMinMaxInfo>(lParam);

        minMax.ptMaxPosition.X = work.Left - screen.Left;
        minMax.ptMaxPosition.Y = work.Top - screen.Top;
        minMax.ptMaxSize.X = work.Right - work.Left;
        minMax.ptMaxSize.Y = work.Bottom - work.Top;

        Marshal.StructureToPtr(minMax, lParam, false);
        handled = true;

        return IntPtr.Zero;
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        if (NewsPage.Visibility != Visibility.Visible)
        {
            return;
        }

        if ((DateTime.UtcNow - _lastNewsRefreshUtc).TotalSeconds < 8)
        {
            return;
        }

        _ = RefreshNewsAsync(silent: true);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Legacy default-password accounts are handled on login, where the
        // plaintext candidate is available without storing it in the source.

        // Apply the last verified signed roles before restoring the session,
        // so the restored role always matches the owner's latest assignment.
        RoleSigningService.ApplyToAccounts(RoleSigningService.LoadCache());
        _community.SyncLocalAccounts();

        var restoredSession = DevAuthService.TryRestoreSession();
        if (restoredSession is not null)
        {
            _devSession = restoredSession;
            LoginHost.Visibility = Visibility.Collapsed;
            _community.SyncLocalAccounts();
            _community.SetOnline(restoredSession.Login, true);
            _notifyBaselineReady = false;
            UpdateAccountUi();
            UpdateCommunicatorBadge();
            _ = SyncRemoteAsync(silent: true);
            ShowToast($"С возвращением, {restoredSession.Login}");
        }
        else
        {
            ShowLogin();
        }

        ApplyConfigToUi();
        RefreshGameState();
        ApplyNewsSourceState();
        SetPage("game", animate: false);
        SetBusy(false);

        _ = RefreshNewsAsync(silent: true);

        if (_config.CheckUpdatesOnStart)
        {
            _ = CheckUpdatesAsync(manual: false);
        }

        if (!string.IsNullOrWhiteSpace(_config.GamePath) &&
            Directory.Exists(_config.GamePath) &&
            string.IsNullOrWhiteSpace(_config.GameExe))
        {
            _ = DetectExeAsync(showErrors: false);
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _toastTimer.Stop();
        _communityTimer.Stop();
        _presenceTimer.Stop();

        if (_devSession is not null)
        {
            _community.SetOnline(_devSession.Login, false);
        }
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (PasswordChangeHost.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                ClosePasswordChange();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                PasswordChangeSave_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            return;
        }

        if (LoginHost.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Enter)
            {
                if (RegisterFormPanel.Visibility == Visibility.Visible)
                {
                    Register_Click(this, new RoutedEventArgs());
                }
                else
                {
                    Login_Click(this, new RoutedEventArgs());
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Escape && ModalHost.Visibility == Visibility.Visible)
        {
            CloseModal();
            e.Handled = true;
        }
    }

    // =================================================================
    // Окно и навигация
    // =================================================================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || IsInteractiveSource(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // DragMove может не сработать, если кнопка мыши уже отпущена.
        }
    }

    private static bool IsInteractiveSource(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase or TextBoxBase or ScrollBar or Thumb)
            {
                return true;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return false;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            MaxButton.Content = "\uE923";
            MaxButton.ToolTip = "Восстановить";
        }
        else
        {
            MaxButton.Content = "\uE922";
            MaxButton.ToolTip = "Развернуть";
        }
    }

    private void SetPage(string page, bool animate = true)
    {
        GamePage.Visibility = page == "game" ? Visibility.Visible : Visibility.Collapsed;
        NewsPage.Visibility = page == "news" ? Visibility.Visible : Visibility.Collapsed;
        SupportPage.Visibility = page == "support" ? Visibility.Visible : Visibility.Collapsed;
        CommunicatorPage.Visibility = page == "communicator" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        NewsNavButton.Tag = page == "news" ? "active" : null;
        SupportNavButton.Tag = page == "support" ? "active" : null;
        CommunityNavButton.Tag = page == "communicator" ? "active" : null;
        SettingsNavButton.Tag = page == "settings" ? "active" : null;
        GameNavButton.Tag = page == "settings" ? null : "active";

        FrameworkElement target = page switch
        {
            "news" => NewsPage,
            "support" => SupportPage,
            "communicator" => CommunicatorPage,
            "settings" => SettingsPage,
            _ => GamePage
        };

        if (page == "news")
        {
            _ = RefreshNewsAsync(silent: true);
        }

        if (page == "communicator")
        {
            RefreshCommunicator(force: true);
        }

        if (animate)
        {
            AnimatePage(target);
        }
    }

    private static void AnimatePage(FrameworkElement page)
    {
        page.Opacity = 0;

        if (page.RenderTransform is not TranslateTransform transform || transform.IsFrozen)
        {
            transform = new TranslateTransform();
            page.RenderTransform = transform;
        }

        transform.Y = 10;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        page.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        transform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private void GameNav_Click(object sender, RoutedEventArgs e) => SetPage("game");

    private void NewsNav_Click(object sender, RoutedEventArgs e) => SetPage("news");

    private void SupportNav_Click(object sender, RoutedEventArgs e) => SetPage("support");

    private void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        SetPage("settings");
        ApplyConfigToUi();
        RefreshGameState();
    }

    // =================================================================
    // Конфиг и состояние игры
    // =================================================================

    private void ApplyConfigToUi()
    {
        GamePathBox.Text = _config.GamePath;
        GameExeText.Text = string.IsNullOrWhiteSpace(_config.GameExe) ? "не выбран" : _config.GameExe;
        GameExeText.ToolTip = string.IsNullOrWhiteSpace(_config.GameExe) ? null : _config.GameExe;
        CloseOnLaunchToggle.IsChecked = _config.CloseOnLaunch;
        CheckUpdatesOnStartToggle.IsChecked = _config.CheckUpdatesOnStart;
        ManifestUrlBox.Text = string.IsNullOrWhiteSpace(_config.ManifestUrl)
            ? AppInfo.LauncherManifestUrl
            : _config.ManifestUrl;

        UpdateChannelText.Text = "GITHUB · STABLE";
        UpdateChannelText.Foreground = GetBrush("Lime");

        UpdateStateText.Text = "Канал QGLauncherProject на GitHub. Нажмите «Проверить обновления».";

        LastCheckText.Text = FormatCheckDate(_config.LastUpdateCheck);
        BottomVersionText.Text = $"v{AppInfo.VersionText}";
        SidebarVersionText.Text = $"ЛАУНЧЕР v{AppInfo.VersionText} · GITHUB";
        TopBuildText.Text = "СБОРКА: GITHUB";
        StatusLauncherVersionText.Text = AppInfo.VersionText;
        SettingsVersionText.Text = $"{AppInfo.VersionText} · github";
    }

    private void RefreshGameState()
    {
        var folder = _config.GamePath?.Trim() ?? "";
        var exe = _config.GameExe?.Trim() ?? "";
        var folderExists = !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder);
        var exeExists = !string.IsNullOrWhiteSpace(exe) && File.Exists(exe);

        if (!exeExists && !string.IsNullOrWhiteSpace(exe))
        {
            exe = "";
            _config.GameExe = "";
        }

        if (exeExists && !folderExists && !string.IsNullOrWhiteSpace(exe))
        {
            folder = Path.GetDirectoryName(exe) ?? "";
            _config.GamePath = folder;
            folderExists = Directory.Exists(folder);
        }

        GameExeText.Text = exeExists ? Path.GetFileName(exe) : "не выбран";
        GameExeText.ToolTip = exeExists ? exe : null;
        OpenFolderButton.IsEnabled = folderExists;
        CheckFilesButton.IsEnabled = folderExists && !_isBusy;

        if (exeExists)
        {
            var version = "";

            try
            {
                version = FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "";
            }
            catch
            {
                // Версия — необязательная информация.
            }

            StatusGameBuild.Text = !string.IsNullOrWhiteSpace(_config.InstalledGameVersion)
                ? $"v{_config.InstalledGameVersion}"
                : string.IsNullOrWhiteSpace(version) ? "НЕ ОПРЕДЕЛЕНА" : version;
            StatusGameBuild.Foreground = GetBrush("Text");
            SetPlayState(
                GetBrush("Lime"),
                "ГОТОВО К ЗАПУСКУ",
                Path.GetFileName(exe),
                "ИГРАТЬ",
                "\uE768");
            PlayButton.ToolTip = exe;
        }
        else if (folderExists)
        {
            StatusGameBuild.Text = "НЕ УСТАНОВЛЕНА";
            StatusGameBuild.Foreground = GetBrush("Muted");
            SetPlayState(
                GetBrush("Amber"),
                "ИСПОЛНЯЕМЫЙ ФАЙЛ НЕ НАЙДЕН",
                "Укажите .exe игры в настройках",
                "УКАЗАТЬ EXE",
                "\uE8B7");
            PlayButton.ToolTip = null;
        }
        else
        {
            StatusGameBuild.Text = "НЕ УСТАНОВЛЕНА";
            StatusGameBuild.Foreground = GetBrush("Muted");
            SetPlayState(
                GetBrush("Amber"),
                "ИГРА НЕ НАЙДЕНА",
                "Укажите папку с игрой в настройках",
                "УКАЗАТЬ ПАПКУ",
                "\uE8B7");
            PlayButton.ToolTip = null;
        }

        switch (_config.FilesState)
        {
            case "ok" when exeExists:
                StatusFiles.Text = "В ПОРЯДКЕ";
                StatusFiles.Foreground = GetBrush("Lime");
                break;
            case "missing":
                StatusFiles.Text = "EXE НЕ НАЙДЕН";
                StatusFiles.Foreground = GetBrush("Amber");
                break;
            default:
                StatusFiles.Text = "НЕ ПРОВЕРЕНО";
                StatusFiles.Foreground = GetBrush("Dim");
                break;
        }

        PlayButton.IsEnabled = !_isBusy;
    }

    private void SetPlayState(Brush color, string title, string sub, string buttonText, string glyph)
    {
        PlayStateDot.Fill = color;
        PlayStateDot.Effect = new DropShadowEffect
        {
            Color = (color as SolidColorBrush)?.Color ?? Colors.Transparent,
            BlurRadius = 12,
            ShadowDepth = 0,
            Opacity = 0.85
        };
        PlayStateTitle.Text = title;
        PlayStateTitle.Foreground = color;
        PlayStateSub.Text = sub;
        PlayStateSub.ToolTip = sub;
        PlayButtonText.Text = buttonText;
        PlayGlyph.Text = glyph;
    }

    private Brush GetBrush(string key) => (Brush)FindResource(key);

    private static string FormatCheckDate(DateTime? value)
        => value.HasValue
            ? $"ПОСЛЕДНЯЯ ПРОВЕРКА: {value.Value:dd.MM.yyyy · HH:mm}"
            : "ПРОВЕРОК ЕЩЁ НЕ БЫЛО";

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        CheckUpdatesButton.IsEnabled = !busy;
        SidebarRefreshButton.IsEnabled = !busy;
        CheckFilesButton.IsEnabled = !busy && Directory.Exists(_config.GamePath);
        PlayButton.IsEnabled = !busy;
        InstallLauncherUpdateButton.IsEnabled = !busy && _availableLauncherUpdate is not null;
        InstallGameUpdateButton.IsEnabled = !busy && _availableGameUpdate is not null;
    }

    // =================================================================
    // Запуск игры и файлы
    // =================================================================

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        var folderExists = !string.IsNullOrWhiteSpace(_config.GamePath) && Directory.Exists(_config.GamePath);
        var exeExists = !string.IsNullOrWhiteSpace(_config.GameExe) && File.Exists(_config.GameExe);

        if (exeExists)
        {
            LaunchGame();
            return;
        }

        if (folderExists)
        {
            ShowModal(
                "ЗАПУСК",
                "Исполняемый файл не найден",
                "Лаунчер не нашёл .exe игры в выбранной папке. Укажите файл вручную или нажмите «Найти» в настройках.",
                "ОТКРЫТЬ НАСТРОЙКИ",
                "ОТМЕНА",
                () => SetPage("settings"));
            return;
        }

        ShowModal(
            "ЗАПУСК",
            "Игра не найдена",
            "Укажите папку с установленной игрой в настройках. Если билда ещё нет — это нормально: лаунчер работает в демо-режиме и запомнит путь, когда игра появится.",
            "ОТКРЫТЬ НАСТРОЙКИ",
            "ОТМЕНА",
            () => SetPage("settings"));
    }

    private async void LaunchGame()
    {
        if (_devSession is null)
        {
            ShowLogin();
            return;
        }

        SetBusy(true);
        LaunchPreviewOverlay.Visibility = Visibility.Visible;
        PlayStateTitle.Text = "ЗАПУСК...";
        PlayStateTitle.Foreground = GetBrush("Lime");
        PlayStateSub.Text = Path.GetFileName(_config.GameExe);

        await Task.Delay(350);

        var devToken = DevAuthService.IsDeveloperRole(_devSession.Role) ? _devSession.Token : null;
        var (success, error) = GameService.Launch(_config, devToken);
        if (!success)
        {
            LaunchPreviewOverlay.Visibility = Visibility.Collapsed;
            SetBusy(false);
            RefreshGameState();
            ShowModal("ОШИБКА ЗАПУСКА", "Не удалось запустить игру", error, "ПОНЯТНО", null);
            return;
        }

        ShowToast("Игра запущена");

        if (_config.CloseOnLaunch)
        {
            await Task.Delay(2200);
            Close();
            return;
        }

        await Task.Delay(1800);
        LaunchPreviewOverlay.Visibility = Visibility.Collapsed;
        SetBusy(false);
        RefreshGameState();
    }

    // =================================================================
    // Аккаунт (локальный, без сети)
    // =================================================================

    private void ShowLogin()
    {
        LoginHost.Visibility = Visibility.Visible;
        LoginFormPanel.Visibility = Visibility.Visible;
        RegisterFormPanel.Visibility = Visibility.Collapsed;
        LoginErrorText.Text = "";
        RegisterErrorText.Text = "";
        PasswordField.Password = "";
        RegisterPasswordField.Password = "";
        RegisterRepeatField.Password = "";
        AccountButton.Visibility = Visibility.Collapsed;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            LoginField.Focus();
            Keyboard.Focus(LoginField);
        }), DispatcherPriority.Input);
    }

    private void ShowLogin_Click(object sender, RoutedEventArgs e)
    {
        LoginFormPanel.Visibility = Visibility.Visible;
        RegisterFormPanel.Visibility = Visibility.Collapsed;
        LoginErrorText.Text = "";
        RegisterErrorText.Text = "";
        LoginField.Focus();
    }

    private void ShowRegister_Click(object sender, RoutedEventArgs e)
    {
        LoginFormPanel.Visibility = Visibility.Collapsed;
        RegisterFormPanel.Visibility = Visibility.Visible;
        LoginErrorText.Text = "";
        RegisterErrorText.Text = "";
        RegisterLoginField.Focus();
    }

    private void Login_Click(object sender, RoutedEventArgs e)
    {
        var login = LoginField.Text.Trim();
        var password = PasswordField.Password;

        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
        {
            LoginErrorText.Text = "ВВЕДИТЕ НИКНЕЙМ И ПАРОЛЬ.";
            return;
        }

        var session = DevAuthService.Login(login, password);
        if (session is null)
        {
            LoginErrorText.Text = "НЕВЕРНЫЙ НИКНЕЙМ ИЛИ ПАРОЛЬ.";
            PasswordField.Password = "";
            PasswordField.Focus();
            return;
        }

        _devSession = session;
        LoginField.Text = "";
        PasswordField.Password = "";
        LoginErrorText.Text = "";

        if (RememberCheckBox.IsChecked == true)
        {
            DevAuthService.RememberSession(session.Login);
        }
        else
        {
            DevAuthService.ForgetSession();
        }

        _community.SyncLocalAccounts();
        _community.SetOnline(session.Login, true);
        _notifyBaselineReady = false;

        LoginHost.Visibility = Visibility.Collapsed;
        UpdateAccountUi();
        RefreshCommunicatorIfVisible();
        UpdateCommunicatorBadge();
        _ = SyncRemoteAsync(silent: true);
        ShowToast($"Вход выполнен: {session.Login}");
    }

    private async void Register_Click(object sender, RoutedEventArgs e)
    {
        if (!RegisterButton.IsEnabled)
        {
            return;
        }

        var login = RegisterLoginField.Text.Trim();
        var password = RegisterPasswordField.Password;
        var repeat = RegisterRepeatField.Password;

        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
        {
            RegisterErrorText.Text = "ВВЕДИТЕ НИКНЕЙМ И ПАРОЛЬ.";
            return;
        }

        if (!password.Equals(repeat, StringComparison.Ordinal))
        {
            RegisterErrorText.Text = "ПАРОЛИ НЕ СОВПАДАЮТ.";
            return;
        }

        RegisterButton.IsEnabled = false;
        RegisterErrorText.Text = "ПРОВЕРКА НИКА...";

        try
        {
            if (await IsNicknameTakenAsync(login))
            {
                RegisterErrorText.Text = "ЭТОТ НИК УЖЕ ЗАНЯТ В СООБЩЕСТВЕ.";
                return;
            }

            var (success, error) = DevAuthService.Register(login, password);
            if (!success)
            {
                RegisterErrorText.Text = error.ToUpperInvariant();
                return;
            }

            RegisterLoginField.Text = "";
            RegisterPasswordField.Password = "";
            RegisterRepeatField.Password = "";
            LoginFormPanel.Visibility = Visibility.Visible;
            RegisterFormPanel.Visibility = Visibility.Collapsed;
            LoginField.Text = login;
            PasswordField.Password = "";
            PasswordField.Focus();
            _community.SyncLocalAccounts();
            ShowToast("Аккаунт создан. Войдите с новым паролем.");
        }
        finally
        {
            RegisterButton.IsEnabled = true;
        }
    }

    private async Task<bool> IsNicknameTakenAsync(string login)
    {
        _community.Reload();
        if (_community.GetUsers("").Any(user =>
                user.Login.Equals(login, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!_remoteCommunity.IsConfigured || _remoteSyncBusy)
        {
            return false;
        }

        var pull = await _remoteCommunity.PullAsync();
        if (!pull.Success || pull.Repository is null)
        {
            // Best effort: without a connection the local cache is the only
            // source. The account identity keys still prevent role theft.
            return false;
        }

        return pull.Repository.Users?.Any(user =>
            user.Login.Equals(login, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private void Account_Click(object sender, RoutedEventArgs e)
    {
        if (_devSession is null)
        {
            ShowLogin();
            return;
        }

        var session = _devSession;
        var roleText = DevAuthService.IsDeveloperRole(session.Role) ? "РАЗРАБОТЧИК" : "ИГРОК";

        ShowModal(
            "АККАУНТ",
            session.Login,
            $"Роль: {roleText}\nСессия действует до {session.ExpiresUtc.ToLocalTime():dd.MM.yyyy HH:mm}.\nПароль хранится только на этом компьютере и никуда не передаётся.",
            "ВЫЙТИ",
            "ЗАКРЫТЬ",
            Logout,
            tertiaryText: "СМЕНИТЬ ПАРОЛЬ",
            onTertiary: OpenPasswordChange);
    }

    private void Logout()
    {
        if (_devSession is not null)
        {
            _community.SetOnline(_devSession.Login, false);
        }

        DevAuthService.ForgetSession();
        _devSession = null;
        _notifyBaselineReady = false;
        _lastUnreadTotal = 0;
        _selectedChatLogin = null;
        ChatMessagesControl.ItemsSource = null;
        UpdateAccountUi();
        ShowLogin();
        ShowToast("Выход из аккаунта", success: false);
    }

    private void OpenPasswordChange()
    {
        if (_devSession is null)
        {
            ShowLogin();
            return;
        }

        PasswordChangeError.Text = "";
        PasswordChangeError.Visibility = Visibility.Collapsed;
        CurrentPasswordBox.Password = "";
        NewPasswordBox.Password = "";
        RepeatNewPasswordBox.Password = "";
        PasswordChangeHost.Visibility = Visibility.Visible;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            CurrentPasswordBox.Focus();
            Keyboard.Focus(CurrentPasswordBox);
        }), DispatcherPriority.Input);
    }

    private void ClosePasswordChange()
    {
        PasswordChangeHost.Visibility = Visibility.Collapsed;
        CurrentPasswordBox.Password = "";
        NewPasswordBox.Password = "";
        RepeatNewPasswordBox.Password = "";
        PasswordChangeError.Text = "";
        PasswordChangeError.Visibility = Visibility.Collapsed;
    }

    private void PasswordChangeCancel_Click(object sender, RoutedEventArgs e) => ClosePasswordChange();

    private void PasswordChangeSave_Click(object sender, RoutedEventArgs e)
    {
        if (_devSession is null)
        {
            ClosePasswordChange();
            ShowLogin();
            return;
        }

        var current = CurrentPasswordBox.Password;
        var next = NewPasswordBox.Password;
        var repeat = RepeatNewPasswordBox.Password;

        if (string.IsNullOrEmpty(current))
        {
            ShowPasswordChangeError("ВВЕДИТЕ ТЕКУЩИЙ ПАРОЛЬ.");
            return;
        }

        if (next.Length < 6)
        {
            ShowPasswordChangeError("НОВЫЙ ПАРОЛЬ: МИНИМУМ 6 СИМВОЛОВ.");
            return;
        }

        if (!next.Equals(repeat, StringComparison.Ordinal))
        {
            ShowPasswordChangeError("ПАРОЛИ НЕ СОВПАДАЮТ.");
            return;
        }

        var (success, error) = DevAuthService.ChangePassword(_devSession.Login, current, next);
        if (!success)
        {
            ShowPasswordChangeError(error.ToUpperInvariant());
            return;
        }

        ClosePasswordChange();
        ShowToast("Пароль изменён. Автовход отключён.");
    }

    private void ShowPasswordChangeError(string message)
    {
        PasswordChangeError.Text = message;
        PasswordChangeError.Visibility = Visibility.Visible;
        NewPasswordBox.Focus();
    }

    private void UpdateAccountUi()
    {
        if (_devSession is null)
        {
            AccountButton.Visibility = Visibility.Collapsed;
            return;
        }

        var isDeveloper = DevAuthService.IsDeveloperRole(_devSession.Role);
        AccountNameText.Text = _devSession.Login.ToUpperInvariant();
        AccountRoleText.Text = isDeveloper ? "DEV" : "PLAYER";
        AccountRoleText.Foreground = GetBrush(isDeveloper ? "Lime" : "Muted");
        AccountButton.Visibility = Visibility.Visible;
    }

    // =================================================================
    // Коммуникатор
    // =================================================================

    private void CommunicatorNav_Click(object sender, RoutedEventArgs e)
    {
        SetPage("communicator");
        _ = SyncRemoteAsync(silent: true);
    }

    private void CommunityTimer_Tick(object? sender, EventArgs e)
    {
        if (_devSession is null)
        {
            return;
        }

        _community.Reload();
        UpdateCommunicatorBadge();
        TrackIncomingMessages();

        if (CommunicatorPage.Visibility == Visibility.Visible)
        {
            RefreshCommunicator();
        }
    }

    private void RemoteTimer_Tick(object? sender, EventArgs e)
    {
        if (_devSession is not null && _remoteCommunity.IsConfigured)
        {
            _ = SyncRemoteAsync(silent: true);
        }
    }

    private async Task SyncRemoteAsync(bool silent)
    {
        if (_devSession is null || !_remoteCommunity.IsConfigured || _remoteSyncBusy)
        {
            if (!silent)
            {
                ShowToast("Связь с GitHub не настроена", success: false);
            }
            return;
        }

        _remoteSyncBusy = true;
        try
        {
            var pull = await _remoteCommunity.PullAsync();
            if (!pull.Success)
            {
                ReportRemoteError(pull.Message, silent);
                return;
            }

            if (pull.Repository is not null)
            {
                _community.MergeFrom(pull.Repository);
                TrackIncomingMessages();
            }

            var rolesPull = await _remoteCommunity.PullRolesAsync();
            await SyncRolesAsync(rolesPull, silent);

            _community.SyncLocalAccounts();
            _community.SetOnline(_devSession.Login, true);

            var snapshot = _community.Snapshot();
            CommunityService.TrimForRemote(snapshot);

            var push = await _remoteCommunity.PushAsync(snapshot);
            if (!push.Success)
            {
                ReportRemoteError(push.Message, silent);
                return;
            }

            _remoteLastError = "";
            if (!silent)
            {
                ShowToast("Связь обновлена");
            }

            UpdateCommunicatorBadge();
            if (CommunicatorPage.Visibility == Visibility.Visible)
            {
                RefreshCommunicator();
            }
        }
        finally
        {
            _remoteSyncBusy = false;
        }
    }

    private async Task SyncRolesAsync(RemoteRolesResult pull, bool silent)
    {
        SignedRolesFile? incoming = null;
        var forceOwnerPublish = false;

        if (!pull.Success)
        {
            ReportRemoteError(pull.Message, silent);
        }
        else if (!pull.Missing && pull.Roles is not null)
        {
            if (!RoleSigningService.Verify(pull.Roles))
            {
                forceOwnerPublish = true;
                ReportRemoteError("Файл ролей: подпись неверна. Роли не применены.", silent);
            }
            else
            {
                var cached = RoleSigningService.LoadCache();
                if (cached is null || pull.Roles.Version > cached.Version)
                {
                    incoming = pull.Roles;
                }
            }
        }

        if (incoming is not null)
        {
            RoleSigningService.SaveCache(incoming);
            ApplyRolesToLocalState(incoming);
        }
        else
        {
            var cached = RoleSigningService.LoadCache();
            if (cached is not null)
            {
                ApplyRolesToLocalState(cached);
            }
        }

        if (RoleSigningService.IsOwner(_devSession))
        {
            await PublishOwnerRolesAsync(pull.Missing, forceOwnerPublish, silent);
        }
    }

    private async Task PublishOwnerRolesAsync(bool remoteMissing, bool force, bool silent)
    {
        if (_devSession is null || !RoleSigningService.IsOwner(_devSession))
        {
            return;
        }

        var file = RoleSigningService.LoadCache();
        var changed = false;

        if (file is null)
        {
            file = RoleSigningService.CreateOwnerBootstrap(_devSession.AccountId);
            changed = true;
        }

        if (!file.Roles.ContainsKey(_devSession.AccountId))
        {
            file.Roles[_devSession.AccountId] = "owner";
            changed = true;
        }

        if (remoteMissing || force)
        {
            changed = true;
        }

        if (!changed && !string.IsNullOrWhiteSpace(file.Signature))
        {
            return;
        }

        file.Version = Math.Max(file.Version + 1, 1);
        file.UpdatedAt = DateTime.UtcNow.ToString("O");

        if (!RoleSigningService.TrySign(file, _devSession.Login, out var error))
        {
            ReportRemoteError(error, silent);
            return;
        }

        var push = await _remoteCommunity.PushRolesAsync(file);
        if (!push.Success)
        {
            ReportRemoteError(push.Message, silent);
            return;
        }

        RoleSigningService.SaveCache(file);
        ApplyRolesToLocalState(file);
    }

    private void ApplyRolesToLocalState(SignedRolesFile file)
    {
        var changed = RoleSigningService.ApplyToAccounts(file);

        _community.ApplyRoleAssignments(file.Roles);
        _community.SyncLocalAccounts();

        if (changed)
        {
            RefreshSessionAfterRoleChange();
        }
    }

    private void RefreshSessionAfterRoleChange()
    {
        if (_devSession is null)
        {
            return;
        }

        var account = DevAuthService.FindAccount(_devSession.Login);
        if (account is null)
        {
            return;
        }

        if (account.Role.Equals(_devSession.Role, StringComparison.OrdinalIgnoreCase) &&
            account.AccountId.Equals(_devSession.AccountId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _devSession = DevAuthService.CreateSession(account);
        UpdateAccountUi();
        UpdateRoleButtons();
        ShowToast($"Роль обновлена: {RoleLabel(account.Role)}");
    }

    private void ReportRemoteError(string message, bool silent)
    {
        if (string.IsNullOrEmpty(message) || message == _remoteLastError)
        {
            if (!silent)
            {
                ShowToast(message, success: false);
            }
            return;
        }

        _remoteLastError = message;
        ShowToast(message, success: false);
    }

    private void RefreshCommunicatorIfVisible()
    {
        if (CommunicatorPage.Visibility == Visibility.Visible)
        {
            RefreshCommunicator();
        }
    }

    private void RefreshCommunicator(bool force = false)
    {
        if (_devSession is null)
        {
            return;
        }

        _community.Reload();
        _community.SyncLocalAccounts();

        var users = _community.GetUsers(_devSession.Login);
        var selected = _selectedChatLogin;
        _communicatorAllUsers = users.Select(user => new CommunicatorUserVm
        {
            Login = user.Login,
            AccountId = user.AccountId,
            DisplayName = user.Login.ToUpperInvariant(),
            Meta = $"{RoleLabel(user.Role)}  ·  {(user.Online ? "В СЕТИ" : "НЕ В СЕТИ")}",
            Online = user.Online,
            Unread = FormatUnread(_community.GetUnreadCount(_devSession.Login, user.Login))
        }).ToList();

        if (selected is null ||
            !_communicatorAllUsers.Any(item => item.Login.Equals(selected, StringComparison.OrdinalIgnoreCase)))
        {
            selected = _communicatorAllUsers.FirstOrDefault()?.Login;
        }

        _selectedChatLogin = selected;
        ApplyCommunicatorFilter();

        if (selected is not null)
        {
            _community.MarkConversationRead(_devSession.Login, selected);
        }

        UpdateChatHeader();
        RefreshChatMessages();
        UpdateRoleButtons();
        UpdateCommunicatorBadge();
        TrackIncomingMessages();
    }

    private void ApplyCommunicatorFilter()
    {
        var query = CommunicatorSearchBox.Text.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? _communicatorAllUsers
            : _communicatorAllUsers.Where(user =>
                user.Login.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                user.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        _communicatorRefreshing = true;
        CommunicatorUsersList.ItemsSource = filtered;
        CommunicatorUsersCount.Text = filtered.Count.ToString("00");
        CommunicatorUsersList.SelectedItem = _selectedChatLogin is null
            ? null
            : filtered.FirstOrDefault(user =>
                user.Login.Equals(_selectedChatLogin, StringComparison.OrdinalIgnoreCase));
        _communicatorRefreshing = false;
    }

    private void CommunicatorSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        CommunicatorSearchHint.Visibility = string.IsNullOrEmpty(CommunicatorSearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (CommunicatorPage.Visibility == Visibility.Visible)
        {
            ApplyCommunicatorFilter();
        }
    }

    private void UpdateCommunicatorBadge()
    {
        if (_devSession is null)
        {
            CommunicatorUnreadBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var unread = _community.GetTotalUnread(_devSession.Login);
        CommunicatorUnreadBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        CommunicatorUnreadText.Text = unread > 99 ? "99+" : unread.ToString();
    }

    private void PresenceTimer_Tick(object? sender, EventArgs e)
    {
        if (_devSession is null)
        {
            return;
        }

        _community.SetOnline(_devSession.Login, true);
    }

    /// <summary>
    /// Tracks unread incoming messages and plays the notification ringtone
    /// when a new one arrives while the launcher is minimized or covered
    /// by other applications.
    /// </summary>
    private void TrackIncomingMessages()
    {
        if (_devSession is null)
        {
            _notifyBaselineReady = false;
            _lastUnreadTotal = 0;
            return;
        }

        var unread = _community.GetTotalUnread(_devSession.Login);
        if (!_notifyBaselineReady)
        {
            _lastUnreadTotal = unread;
            _notifyBaselineReady = true;
            return;
        }

        if (unread > _lastUnreadTotal && IsLauncherHiddenOrCovered())
        {
            PlayNotifySound();
        }

        _lastUnreadTotal = unread;
    }

    private bool IsLauncherHiddenOrCovered()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            return true;
        }

        if (GetForegroundWindow() == hwnd)
        {
            return false;
        }

        if (!GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        // The launcher counts as visible while at least one sampled point of
        // its rectangle belongs to this window; otherwise other apps cover it.
        for (var iy = 1; iy <= 3; iy++)
        {
            for (var ix = 1; ix <= 3; ix++)
            {
                var point = new NativePoint
                {
                    X = rect.Left + (rect.Right - rect.Left) * ix / 4,
                    Y = rect.Top + (rect.Bottom - rect.Top) * iy / 4
                };
                var hit = WindowFromPoint(point);
                if (hit != IntPtr.Zero && GetAncestor(hit, 2) == hwnd)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void PlayNotifySound()
    {
        try
        {
            var path = EnsureNotifySoundFile();
            if (!string.IsNullOrEmpty(path))
            {
                PlaySound(path, IntPtr.Zero, SndFileName | SndAsync | SndNoDefault);
            }
        }
        catch
        {
            // A missing sound must never break message delivery.
        }
    }

    private static string EnsureNotifySoundFile()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FTBLauncher");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "notify-ringtone.wav");
        if (_notifySoundExtracted && File.Exists(path))
        {
            return path;
        }

        var resource = Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/Sounds/notify-ringtone.wav", UriKind.Absolute));
        if (resource is null)
        {
            return "";
        }

        using (var stream = resource.Stream)
        using (var file = File.Create(path))
        {
            stream.CopyTo(file);
        }

        _notifySoundExtracted = true;
        return path;
    }

    private void CommunicatorUsersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_communicatorRefreshing ||
            CommunicatorUsersList.SelectedItem is not CommunicatorUserVm user)
        {
            return;
        }

        if (string.Equals(_selectedChatLogin, user.Login, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedChatLogin = user.Login;
        if (_devSession is not null)
        {
            _community.MarkConversationRead(_devSession.Login, user.Login);
        }

        UpdateChatHeader();
        RefreshChatMessages();
        UpdateRoleButtons();
    }

    private void UpdateChatHeader()
    {
        if (_devSession is null || string.IsNullOrWhiteSpace(_selectedChatLogin))
        {
            ChatUserName.Text = "—";
            ChatUserMeta.Text = "ВЫБЕРИТЕ УЧАСТНИКА";
            ChatEmptyState.Visibility = Visibility.Visible;
            ChatInputBox.IsEnabled = false;
            ChatSendButton.IsEnabled = false;
            return;
        }

        var user = _community.GetUser(_selectedChatLogin);
        ChatUserName.Text = _selectedChatLogin.ToUpperInvariant();
        ChatUserMeta.Text = user is null
            ? ""
            : $"{RoleLabel(user.Role)}  ·  {(user.Online ? "В СЕТИ" : "НЕ В СЕТИ")}";
        ChatEmptyState.Visibility = Visibility.Collapsed;
        ChatInputBox.IsEnabled = true;
        ChatSendButton.IsEnabled = true;
    }

    private void RefreshChatMessages()
    {
        if (_devSession is null || string.IsNullOrWhiteSpace(_selectedChatLogin))
        {
            ChatMessagesControl.ItemsSource = null;
            return;
        }

        _community.MarkConversationRead(_devSession.Login, _selectedChatLogin);
        var messages = _community.GetConversation(_devSession.Login, _selectedChatLogin);
        ChatMessagesControl.ItemsSource = messages.Select(message => new ChatMessageVm
        {
            Text = message.Text,
            IsMine = message.From.Equals(_devSession.Login, StringComparison.OrdinalIgnoreCase),
            Meta = BuildMessageMeta(message)
        }).ToList();

        Dispatcher.BeginInvoke(new Action(() => ChatScroll.ScrollToEnd()), DispatcherPriority.Background);
    }

    private string BuildMessageMeta(CommunityMessage message)
    {
        var time = DateTime.TryParse(
            message.SentUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToLocalTime().ToString("HH:mm")
            : "";
        var sender = message.From.Equals(_devSession?.Login, StringComparison.OrdinalIgnoreCase)
            ? "ВЫ"
            : message.From.ToUpperInvariant();
        return $"{sender}  //  {time}";
    }

    private void UpdateRoleButtons()
    {
        var canEdit = RoleSigningService.IsOwner(_devSession) &&
                      !string.IsNullOrWhiteSpace(_selectedChatLogin) &&
                      !_selectedChatLogin.Equals(_devSession!.Login, StringComparison.OrdinalIgnoreCase);

        RoleEditorPanel.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
        if (!canEdit)
        {
            return;
        }

        var user = _community.GetUser(_selectedChatLogin!);
        var role = DevAuthService.NormalizeRole(user?.Role ?? "player");
        RolePlayerButton.Tag = role == "player" ? "active" : null;
        RoleDevButton.Tag = role == "dev" ? "active" : null;
        RoleOwnerButton.Tag = role == "owner" ? "active" : null;

        var hasIdentity = !string.IsNullOrWhiteSpace(user?.AccountId);
        RoleEditorPanel.IsEnabled = hasIdentity;
        RoleEditorPanel.ToolTip = hasIdentity
            ? null
            : "Игрок ещё не обновил лаунчер до версии с ключами аккаунта.";
    }

    private async void SetRole_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            _devSession is null ||
            string.IsNullOrWhiteSpace(_selectedChatLogin))
        {
            return;
        }

        if (!RoleSigningService.IsOwner(_devSession))
        {
            ShowToast("Менять роли может только владелец.", success: false);
            return;
        }

        var target = _community.GetUser(_selectedChatLogin);
        if (target is null || string.IsNullOrWhiteSpace(target.AccountId))
        {
            ShowToast("Игрок ещё не обновил лаунчер до версии с ключами аккаунта.", success: false);
            return;
        }

        if (target.AccountId.Equals(OwnerIdentityDefaults.AccountId, StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("Роль владельца изменить нельзя.", success: false);
            return;
        }

        var role = DevAuthService.NormalizeRole(button.CommandParameter as string ?? "");
        if (role.Length == 0)
        {
            return;
        }

        var file = RoleSigningService.LoadCache();
        if (file is null)
        {
            ShowToast("Файл ролей ещё не создан. Дождитесь синхронизации.", success: false);
            await SyncRemoteAsync(silent: true);
            return;
        }

        file.Roles[target.AccountId] = role;
        file.Version = Math.Max(file.Version + 1, 1);
        file.UpdatedAt = DateTime.UtcNow.ToString("O");

        if (!RoleSigningService.TrySign(file, _devSession.Login, out var error))
        {
            ShowToast(error, success: false);
            return;
        }

        var push = await _remoteCommunity.PushRolesAsync(file);
        if (!push.Success)
        {
            ShowToast(push.Message, success: false);
            return;
        }

        RoleSigningService.SaveCache(file);
        ApplyRolesToLocalState(file);
        RefreshCommunicator(force: true);
        ShowToast($"Роль {_selectedChatLogin.ToUpperInvariant()}: {RoleLabel(role)}");
    }

    private void ChatSend_Click(object sender, RoutedEventArgs e) => SendChatMessage();

    private void ChatInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SendChatMessage();
        }
    }

    private void SendChatMessage()
    {
        if (_devSession is null || string.IsNullOrWhiteSpace(_selectedChatLogin))
        {
            return;
        }

        var text = ChatInputBox.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (_community.SendMessage(_devSession.Login, _selectedChatLogin, text))
        {
            ChatInputBox.Text = "";
            RefreshCommunicator();
            _ = SyncRemoteAsync(silent: true);
        }
        else
        {
            ShowToast("Сообщение не отправлено", success: false);
        }
    }

    private static string RoleLabel(string role) => DevAuthService.NormalizeRole(role) switch
    {
        "owner" => "OWNER",
        "dev" => "DEV",
        _ => "ИГРОК"
    };

    private static string FormatUnread(int count)
        => count <= 0 ? "" : count > 99 ? "99+" : count.ToString();

    private async void CheckFiles_Click(object sender, RoutedEventArgs e) => await CheckFilesAsync();

    private async Task CheckFilesAsync()
    {
        if (_isBusy)
        {
            return;
        }

        var folder = _config.GamePath?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            ShowModal(
                "ПРОВЕРКА ФАЙЛОВ",
                "Папка игры не указана",
                "Сначала выберите папку с игрой в настройках — тогда лаунчер сможет проверить файлы и найти .exe.",
                "ОТКРЫТЬ НАСТРОЙКИ",
                "ОТМЕНА",
                () => SetPage("settings"));
            return;
        }

        SetBusy(true);
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Value = 8;

        try
        {
            var scan = await Task.Run(() => GameService.Scan(folder));
            if (_isClosed)
            {
                return;
            }

            UpdateProgress.Value = 100;

            if (!string.IsNullOrWhiteSpace(scan.Executable))
            {
                _config.GameExe = scan.Executable;
            }
            else if (string.IsNullOrWhiteSpace(_config.GameExe) || !File.Exists(_config.GameExe))
            {
                _config.GameExe = "";
            }

            _config.LastFileCheck = DateTime.Now;
            _config.FilesState = string.IsNullOrWhiteSpace(scan.Executable) ? "missing" : "ok";
            _configService.Save(_config);

            RefreshGameState();
            StatusFiles.ToolTip =
                $"{scan.FileCount} файлов · {GameService.FormatBytes(scan.TotalBytes)} · " +
                $"{DateTime.Now:dd.MM.yyyy HH:mm}";

            var message = $"Файлов: {scan.FileCount} · {GameService.FormatBytes(scan.TotalBytes)}";
            if (string.IsNullOrWhiteSpace(scan.Executable))
            {
                ShowToast(message + " · EXE не найден", false);
            }
            else
            {
                ShowToast(message + " · .exe найден");
            }
        }
        catch (Exception ex)
        {
            ShowToast("Ошибка проверки файлов: " + ex.Message, false);
        }
        finally
        {
            SetBusy(false);
            await Task.Delay(600);

            if (!_isClosed)
            {
                UpdateProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    // =================================================================
    // Настройки и выбор файлов
    // =================================================================

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Папка с игрой From the Bunker",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(_config.GamePath) && Directory.Exists(_config.GamePath))
        {
            dialog.InitialDirectory = _config.GamePath;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _config.GamePath = dialog.FolderName;
        _config.GameExe = "";
        _config.FilesState = "not_checked";
        GamePathBox.Text = _config.GamePath;

        try
        {
            var exe = await Task.Run(() => GameService.FindExecutable(_config.GamePath));
            if (_isClosed)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(exe))
            {
                _config.GameExe = exe;
            }

            _configService.Save(_config);
            RefreshGameState();
            ShowToast(string.IsNullOrWhiteSpace(exe)
                ? "Папка выбрана. .exe не найден — укажите вручную."
                : $"Найдено: {Path.GetFileName(exe)}", !string.IsNullOrWhiteSpace(exe));
        }
        catch (Exception ex)
        {
            ShowToast("Не удалось прочитать папку: " + ex.Message, false);
        }
    }

    private void BrowseExe_Click(object sender, RoutedEventArgs e) => BrowseExeDialog();

    private void BrowseExeDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Исполняемый файл игры",
            Filter = "Исполняемый файл (*.exe)|*.exe|Все файлы (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(_config.GamePath) && Directory.Exists(_config.GamePath))
        {
            dialog.InitialDirectory = _config.GamePath;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _config.GameExe = dialog.FileName;
        _config.GamePath = Path.GetDirectoryName(dialog.FileName) ?? _config.GamePath;
        _config.FilesState = "not_checked";
        GamePathBox.Text = _config.GamePath;

        _configService.Save(_config);
        RefreshGameState();
        ShowToast($"Выбран файл: {Path.GetFileName(_config.GameExe)}");
    }

    private async void DetectExe_Click(object sender, RoutedEventArgs e)
    {
        var typedPath = GamePathBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(typedPath))
        {
            _config.GamePath = typedPath;
        }

        await DetectExeAsync(showErrors: true);
    }

    private async Task DetectExeAsync(bool showErrors)
    {
        var folder = _config.GamePath?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            if (showErrors)
            {
                ShowToast("Сначала укажите папку игры", false);
            }

            return;
        }

        var exe = await Task.Run(() => GameService.FindExecutable(folder));
        if (_isClosed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(exe))
        {
            if (showErrors)
            {
                ShowModal(
                    "ПОИСК ИГРЫ",
                    "Исполняемый файл не найден",
                    "В выбранной папке нет подходящего .exe. Укажите файл вручную — например, из папки Binaries\\Win64.",
                    "ВЫБРАТЬ EXE",
                    "ЗАКРЫТЬ",
                    BrowseExeDialog);
            }

            return;
        }

        _config.GameExe = exe;
        _config.FilesState = "not_checked";
        _configService.Save(_config);
        RefreshGameState();

        if (showErrors)
        {
            ShowToast($"Найдено: {Path.GetFileName(exe)}");
        }
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsStatusText.Text = "СОХРАНЕНИЕ...";
        SettingsStatusText.Foreground = GetBrush("Muted");

        var oldPath = _config.GamePath;
        _config.GamePath = GamePathBox.Text.Trim();
        _config.CloseOnLaunch = CloseOnLaunchToggle.IsChecked == true;
        _config.CheckUpdatesOnStart = CheckUpdatesOnStartToggle.IsChecked == true;
        _config.UpdateChannel = "stable";
        _config.ManifestUrl = ManifestUrlBox.Text.Trim();

        if (!string.IsNullOrWhiteSpace(_config.ManifestUrl) &&
            (!Uri.TryCreate(_config.ManifestUrl, UriKind.Absolute, out var manifestUri) ||
             (manifestUri.Scheme != Uri.UriSchemeHttp && manifestUri.Scheme != Uri.UriSchemeHttps)))
        {
            SettingsStatusText.Text = "НЕКОРРЕКТНЫЙ URL МАНИФЕСТА";
            SettingsStatusText.Foreground = GetBrush("Amber");
            ShowToast("URL манифеста должен начинаться с http:// или https://", false);
            return;
        }

        if (string.Equals(_config.ManifestUrl, AppInfo.LauncherManifestUrl, StringComparison.OrdinalIgnoreCase))
        {
            _config.ManifestUrl = "";
        }

        var pathInvalid = false;

        if (string.IsNullOrWhiteSpace(_config.GamePath))
        {
            _config.GameExe = "";
            _config.FilesState = "not_checked";
        }
        else if (!Directory.Exists(_config.GamePath))
        {
            pathInvalid = true;
            _config.GameExe = "";
            _config.FilesState = "not_checked";
        }
        else
        {
            if (!string.Equals(oldPath, _config.GamePath, StringComparison.OrdinalIgnoreCase))
            {
                _config.GameExe = "";
                _config.FilesState = "not_checked";
            }

            if (!string.IsNullOrWhiteSpace(_config.GameExe) && File.Exists(_config.GameExe))
            {
                // Уже выбранный .exe остаётся, если он внутри папки.
                if (!_config.GameExe.StartsWith(_config.GamePath, StringComparison.OrdinalIgnoreCase))
                {
                    _config.GameExe = "";
                }
            }

            if (string.IsNullOrWhiteSpace(_config.GameExe))
            {
                var exe = await Task.Run(() => GameService.FindExecutable(_config.GamePath));
                if (_isClosed)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(exe))
                {
                    _config.GameExe = exe;
                }
            }
        }

        var saved = _configService.Save(_config);
        if (!saved)
        {
            SettingsStatusText.Text = "ОШИБКА СОХРАНЕНИЯ";
            SettingsStatusText.Foreground = GetBrush("Amber");
            ShowToast("Не удалось сохранить настройки", false);
            return;
        }

        ApplyConfigToUi();
        RefreshGameState();

        if (pathInvalid)
        {
            SettingsStatusText.Text = "ПУТЬ СОХРАНЁН, НО ПАПКА НЕ НАЙДЕНА";
            SettingsStatusText.Foreground = GetBrush("Amber");
            ShowToast("Папка игры не найдена — проверьте путь", false);
        }
        else
        {
            SettingsStatusText.Text = $"СОХРАНЕНО · {DateTime.Now:HH:mm}";
            SettingsStatusText.Foreground = GetBrush("Lime");
            ShowToast("Настройки сохранены");
        }
    }

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowModal(
            "СБРОС",
            "Вернуть настройки по умолчанию?",
            "Путь к игре и параметры обновлений будут сброшены. Конфиг будет перезаписан.",
            "СБРОСИТЬ",
            "ОТМЕНА",
            () =>
            {
                _config = new LauncherConfig();
                _configService.Save(_config);
                ApplyConfigToUi();
                RefreshGameState();
                SettingsStatusText.Text = "НАСТРОЙКИ СБРОШЕНЫ";
                SettingsStatusText.Foreground = GetBrush("Lime");
                ShowToast("Настройки сброшены");
            });
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_config.GamePath) || !Directory.Exists(_config.GamePath))
        {
            ShowToast("Папка игры ещё не выбрана", false);
            return;
        }

        OpenPath(_config.GamePath);
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_configService.ConfigDirectory);
            OpenPath(_configService.ConfigDirectory);
        }
        catch (Exception ex)
        {
            ShowToast("Не удалось открыть папку: " + ex.Message, false);
        }
    }

    private static void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Проводник может быть недоступен — не критично.
        }
    }

    // =================================================================
    // Обновления (GitHub Releases)
    // =================================================================

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(manual: true);

    private async void SidebarRefresh_Click(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(manual: true);

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (_isBusy)
        {
            return;
        }

        SetBusy(true);
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Value = 0;
        UpdateStateText.Text = "Проверка связи с GitHub...";
        LauncherUpdateNotesText.Visibility = Visibility.Collapsed;
        InstallLauncherUpdateButton.Visibility = Visibility.Collapsed;
        GameUpdatePanel.Visibility = Visibility.Collapsed;
        _availableLauncherUpdate = null;
        _availableGameUpdate = null;

        try
        {
            await AdvanceProgressAsync(20, 220);
            if (_isClosed) return;

            var launcherManifest = await UpdateService.GetLauncherManifestAsync(_config.ManifestUrl);
            await AdvanceProgressAsync(55, 220);
            if (_isClosed) return;

            if (UpdateService.IsNewer(launcherManifest.Version, AppInfo.VersionText))
            {
                _availableLauncherUpdate = launcherManifest;
                UpdateStateText.Text =
                    $"Доступно обновление лаунчера: v{launcherManifest.Version}. У вас v{AppInfo.VersionText}.";
                LauncherUpdateNotesText.Text = BuildUpdateNotes(launcherManifest.Notes, launcherManifest.Size);
                LauncherUpdateNotesText.Visibility = Visibility.Visible;
                InstallLauncherUpdateButton.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStateText.Text = $"Лаунчер обновлён: v{AppInfo.VersionText}. Новых версий нет.";
            }

            await AdvanceProgressAsync(80, 160);
            if (_isClosed) return;

            var gameManifest = await UpdateService.GetGameManifestAsync();
            var gameAvailable = !string.IsNullOrWhiteSpace(gameManifest.Version) &&
                                UpdateService.IsNewer(gameManifest.Version, GetInstalledGameVersion());

            if (gameAvailable)
            {
                _availableGameUpdate = gameManifest;
                GameUpdateVersionText.Text = $"v{gameManifest.Version}";
                GameUpdateNotesText.Text = BuildUpdateNotes(gameManifest.Notes, gameManifest.Size);

                if (string.IsNullOrWhiteSpace(_config.GamePath) || !Directory.Exists(_config.GamePath))
                {
                    GameUpdateNotesText.Text += "\nУкажите папку игры в настройках, чтобы установить сборку.";
                    InstallGameUpdateButton.IsEnabled = false;
                }

                GameUpdatePanel.Visibility = Visibility.Visible;
            }

            await AdvanceProgressAsync(100, 200);

            _config.LastUpdateCheck = DateTime.Now;
            _configService.Save(_config);

            if (!_isClosed)
            {
                LastCheckText.Text = FormatCheckDate(_config.LastUpdateCheck);
            }

            if (manual)
            {
                ShowToast(gameAvailable || _availableLauncherUpdate is not null
                    ? "Найдены обновления"
                    : "Обновлений нет");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                UpdateStateText.Text = "Не удалось проверить обновления: " + ex.Message;
                ShowToast("Ошибка проверки обновлений", false);
            }
        }
        finally
        {
            SetBusy(false);

            if (_availableLauncherUpdate is not null)
            {
                InstallLauncherUpdateButton.IsEnabled = true;
            }

            if (_availableGameUpdate is not null &&
                !string.IsNullOrWhiteSpace(_config.GamePath) &&
                Directory.Exists(_config.GamePath))
            {
                InstallGameUpdateButton.IsEnabled = true;
            }

            await Task.Delay(650);

            if (!_isClosed)
            {
                UpdateProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private string GetInstalledGameVersion()
        => string.IsNullOrWhiteSpace(_config.InstalledGameVersion) ? "0.0.0" : _config.InstalledGameVersion.Trim();

    private static string BuildUpdateNotes(string? notes, long size)
    {
        var text = notes?.Trim() ?? "";
        if (size > 0)
        {
            var sizeText = $"Размер: {UpdateService.FormatBytes(size)}";
            text = string.IsNullOrWhiteSpace(text) ? sizeText : $"{text}\n{sizeText}";
        }

        return string.IsNullOrWhiteSpace(text) ? "Нажмите, чтобы скачать и установить." : text;
    }

    private void InstallLauncherUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _availableLauncherUpdate is null)
        {
            return;
        }

        var update = _availableLauncherUpdate;
        ShowModal(
            "Обновление лаунчера",
            $"Установить v{update.Version}?",
            "Лаунчер скачает новую версию, проверит SHA-256 и заменит себя. " +
            "После установки он запустится снова. Настройки и новости не пострадают.",
            "УСТАНОВИТЬ",
            "ПОЗЖЕ",
            () => _ = InstallLauncherCoreAsync(update));
    }

    private async Task InstallLauncherCoreAsync(LauncherUpdateManifest update)
    {
        if (_isInstalling)
        {
            return;
        }

        _isInstalling = true;
        SetBusy(true);
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Value = 0;
        UpdateStateText.Text = "Скачивание обновления лаунчера...";

        try
        {
            var path = await UpdateService.DownloadLauncherAsync(
                update,
                new Progress<double>(value =>
                {
                    if (!_isClosed)
                    {
                        UpdateProgress.Value = Math.Clamp(value * 100, 0, 100);
                    }
                }));

            if (_isClosed)
            {
                return;
            }

            UpdateStateText.Text = "Проверка завершена. Запуск установки...";
            UpdateService.ApplyLauncherUpdate(path);
            ShowToast("Лаунчер закроется для установки обновления");
            await Task.Delay(1200);

            if (!_isClosed)
            {
                Close();
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                UpdateStateText.Text = "Не удалось установить обновление: " + ex.Message;
                ShowToast("Ошибка установки лаунчера", false);
            }
        }
        finally
        {
            _isInstalling = false;
            if (!_isClosed)
            {
                SetBusy(false);
                UpdateProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void InstallGameUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _availableGameUpdate is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_config.GamePath) || !Directory.Exists(_config.GamePath))
        {
            ShowToast("Сначала укажите папку игры в настройках", false);
            SetPage("settings");
            return;
        }

        if (UpdateService.IsGameRunning(_config.GameExe))
        {
            ShowModal(
                "Обновление игры",
                "Игра запущена",
                "Закройте игру и повторите установку — файлы сборки заняты процессом.",
                "ПОНЯТНО",
                null);
            return;
        }

        var update = _availableGameUpdate;
        ShowModal(
            "Обновление игры",
            $"Установить сборку v{update.Version}?",
            "Архив будет скачан, проверен по SHA-256 и распакован поверх папки игры. " +
            "Сохранения и лишние файлы не удаляются.",
            "УСТАНОВИТЬ",
            "ПОЗЖЕ",
            () => _ = InstallGameCoreAsync(update));
    }

    private async Task InstallGameCoreAsync(GameUpdateManifest update)
    {
        if (_isInstalling)
        {
            return;
        }

        _isInstalling = true;
        SetBusy(true);
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Value = 0;

        try
        {
            await UpdateService.InstallGameAsync(
                update,
                _config.GamePath,
                new Progress<double>(value =>
                {
                    if (!_isClosed)
                    {
                        UpdateProgress.Value = Math.Clamp(value * 100, 0, 100);
                    }
                }),
                new Progress<string>(status =>
                {
                    if (!_isClosed)
                    {
                        UpdateStateText.Text = status;
                    }
                }));

            _config.InstalledGameVersion = update.Version;
            _config.FilesState = "not_checked";
            _configService.Save(_config);

            _availableGameUpdate = null;
            GameUpdatePanel.Visibility = Visibility.Collapsed;
            RefreshGameState();
            ShowToast($"Игра обновлена до v{update.Version}");
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                UpdateStateText.Text = "Не удалось обновить игру: " + ex.Message;
                ShowToast("Ошибка обновления игры", false);
            }
        }
        finally
        {
            _isInstalling = false;
            if (!_isClosed)
            {
                SetBusy(false);
                UpdateProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task AdvanceProgressAsync(double target, int durationMs)
    {
        var start = UpdateProgress.Value;
        var steps = Math.Max(6, durationMs / 60);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (var step = 1; step <= steps; step++)
        {
            if (_isClosed)
            {
                return;
            }

            var linear = (double)step / steps;
            var eased = ease.Ease(linear);
            UpdateProgress.Value = start + (target - start) * eased;
            await Task.Delay(Math.Max(1, durationMs / steps));
        }
    }

    // =================================================================
    // Новости
    // =================================================================

    private void NewsFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        _activeNewsFilter = button.Content?.ToString() ?? "ВСЕ";

        foreach (var filterButton in new[]
                 {
                     FilterAllButton, FilterLauncherButton, FilterDiaryButton,
                     FilterPatchButton, FilterEventButton
                 })
        {
            filterButton.Tag = ReferenceEquals(filterButton, button) ? "active" : null;
        }

        ApplyNewsFilter();
    }

    private async void RefreshNews_Click(object sender, RoutedEventArgs e)
        => await RefreshNewsAsync(silent: false);

    private async Task RefreshNewsAsync(bool silent)
    {
        if (_newsRefreshing)
        {
            return;
        }

        _newsRefreshing = true;
        _lastNewsRefreshUtc = DateTime.UtcNow;

        try
        {
            var snapshot = await NewsService.LoadNewsAsync();
            if (_isClosed)
            {
                return;
            }

            _allNews = snapshot.Items.ToList();
            _newsSource = snapshot.Source;
            _isDemoNews = snapshot.IsDemo;

            ApplyNewsSourceState();
            ApplyNewsFilter();

            if (!silent)
            {
                ShowToast(snapshot.Source switch
                {
                    NewsSource.GitHub => $"Лента обновлена с GitHub · {snapshot.Items.Count} {NewsWord(snapshot.Items.Count)}",
                    NewsSource.Local => $"Лента обновлена из QG Newsroom · {snapshot.Items.Count} {NewsWord(snapshot.Items.Count)}",
                    NewsSource.Cache => "GitHub недоступен · показан кэш",
                    _ => "Демо-лента перезагружена"
                }, snapshot.Source != NewsSource.Cache);
            }
        }
        catch (Exception ex)
        {
            if (!silent && !_isClosed)
            {
                ShowToast("Не удалось обновить ленту: " + ex.Message, false);
            }
        }
        finally
        {
            _newsRefreshing = false;
        }
    }

    private static string NewsWord(int count)
    {
        var mod100 = count % 100;
        var mod10 = count % 10;

        if (mod100 is >= 11 and <= 14)
        {
            return "новостей";
        }

        return mod10 switch
        {
            1 => "новость",
            >= 2 and <= 4 => "новости",
            _ => "новостей"
        };
    }

    private void ApplyNewsFilter()
    {
        NewsItemsControl.ItemsSource = _activeNewsFilter == "ВСЕ"
            ? _allNews
            : _allNews.Where(item => item.Tag == _activeNewsFilter).ToList();
    }

    private void ApplyNewsSourceState()
    {
        switch (_newsSource)
        {
            case NewsSource.GitHub:
                NewsFeedBadgeDot.Fill = GetBrush("Lime");
                NewsFeedBadgeText.Foreground = GetBrush("Lime");
                NewsFeedBadgeText.Text = "GITHUB · ОФИЦИАЛЬНАЯ ЛЕНТА QG NEWSROOM";
                NewsDescriptionText.Text =
                    "Официальная лента проекта. Материалы публикуются командой QUARGAME через QG Newsroom и появляются здесь без пересборки лаунчера.";
                break;

            case NewsSource.Local:
                NewsFeedBadgeDot.Fill = GetBrush("Lime");
                NewsFeedBadgeText.Foreground = GetBrush("Lime");
                NewsFeedBadgeText.Text = "ЛОКАЛЬНЫЙ КАНАЛ QG NEWSROOM";
                NewsDescriptionText.Text =
                    "Лента загружена с этого компьютера — её сформировал QG Newsroom. После публикации на GitHub новости появятся у всех игроков.";
                break;

            case NewsSource.Cache:
                NewsFeedBadgeDot.Fill = GetBrush("Amber");
                NewsFeedBadgeText.Foreground = GetBrush("Amber");
                NewsFeedBadgeText.Text = "ОФЛАЙН-КЭШ · GITHUB НЕДОСТУПЕН";
                NewsDescriptionText.Text =
                    "Показана последняя сохранённая лента. Проверьте подключение к интернету или откройте экран новостей позже.";
                break;

            default:
                NewsFeedBadgeDot.Fill = GetBrush("Amber");
                NewsFeedBadgeText.Foreground = GetBrush("Amber");
                NewsFeedBadgeText.Text = "ДЕМО-КОНТЕНТ · ЗАГЛУШКИ ДЛЯ ПРОВЕРКИ ЛЕНТЫ";
                NewsDescriptionText.Text =
                    "Дневники разработки, обновления и всё, что происходит на поверхности. Пока это демонстрационная лента: настоящие новости приходят из QG Newsroom.";
                break;
        }
    }

    private void NewsCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: NewsItem item })
        {
            ShowNewsModal(item);
        }
    }

    private void NewsPreview_Click(object sender, MouseButtonEventArgs e) => SetPage("news");

    // =================================================================
    // Ссылки
    // =================================================================

    private void Discord_Click(object sender, RoutedEventArgs e) => OpenUrl(DiscordUrl);

    private void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
        {
            OpenUrl(url);
        }
    }

    private void Language_Click(object sender, RoutedEventArgs e)
        => ShowToast("Интерфейс: русский. Другие языки появятся позже.");

    private void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ShowToast("Некорректная ссылка", false);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast("Не удалось открыть ссылку: " + ex.Message, false);
        }
    }

    // =================================================================
    // Модальные окна и тосты
    // =================================================================

    private void ShowModal(
        string kicker,
        string title,
        string body,
        string primaryText,
        string? secondaryText,
        Action? onPrimary = null,
        ImageSource? image = null,
        string imageCaption = "",
        string? tertiaryText = null,
        Action? onTertiary = null)
    {
        _modalPrimaryCallback = onPrimary;
        _modalTertiaryCallback = onTertiary;

        ModalKicker.Text = kicker.ToUpperInvariant();
        ModalTitle.Text = title;
        ApplyModalTitleFont("Oswald", 27);

        ModalBodyBefore.Text = body;
        ModalBodyBefore.Visibility = Visibility.Visible;
        ApplyModalBodyFont(ModalBodyBefore, "Inter", 13.8);
        ModalBodyBefore.LineHeight = 22;

        ModalBodyAfter.Text = "";
        ModalBodyAfter.Visibility = Visibility.Collapsed;
        ApplyModalBodyFont(ModalBodyAfter, "Inter", 13.8);

        ModalPrimaryButton.Content = primaryText;
        ModalSecondaryButton.Content = secondaryText ?? "ОТМЕНА";
        ModalSecondaryButton.Visibility = string.IsNullOrWhiteSpace(secondaryText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        ModalTertiaryButton.Content = tertiaryText ?? "";
        ModalTertiaryButton.Visibility = string.IsNullOrWhiteSpace(tertiaryText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (image is null)
        {
            ModalImageHost.Visibility = Visibility.Collapsed;
            ModalImage.Source = null;
        }
        else
        {
            ModalImageHost.Visibility = Visibility.Visible;
            ModalImage.Source = image;
            ModalImageCaption.Text = imageCaption;
            ModalImageCaption.Visibility = string.IsNullOrWhiteSpace(imageCaption)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        ModalHost.Visibility = Visibility.Visible;
        ModalPrimaryButton.Focus();
    }

    private void ShowNewsModal(NewsItem item)
    {
        _modalPrimaryCallback = () => OpenUrl(DiscordUrl);

        ModalKicker.Text = $"НОВОСТЬ · {item.Tag}".ToUpperInvariant();
        ModalTitle.Text = item.Title;
        ApplyModalTitleFont(item.TitleFontFamily, item.TitleFontSize);

        var before = string.IsNullOrWhiteSpace(item.TextBeforeImage)
            ? item.Body
            : item.TextBeforeImage;

        ModalBodyBefore.Text = before;
        ModalBodyBefore.Visibility = string.IsNullOrWhiteSpace(before)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ApplyModalBodyFont(ModalBodyBefore, item.FontFamily, item.BodyFontSize);

        ModalBodyAfter.Text = item.TextAfterImage;
        ModalBodyAfter.Visibility = string.IsNullOrWhiteSpace(item.TextAfterImage)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ApplyModalBodyFont(ModalBodyAfter, item.FontFamily, item.BodyFontSize);

        ModalPrimaryButton.Content = "ОТКРЫТЬ DISCORD";
        ModalSecondaryButton.Content = "ЗАКРЫТЬ";
        ModalSecondaryButton.Visibility = Visibility.Visible;

        if (item.Image is null)
        {
            ModalImageHost.Visibility = Visibility.Collapsed;
            ModalImage.Source = null;
        }
        else
        {
            ModalImageHost.Visibility = Visibility.Visible;
            ModalImage.Source = item.Image;
            ModalImageCaption.Text = item.ImageCaption;
            ModalImageCaption.Visibility = string.IsNullOrWhiteSpace(item.ImageCaption)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        ModalHost.Visibility = Visibility.Visible;
        ModalPrimaryButton.Focus();
    }

    private void ApplyModalTitleFont(string fontFamily, double fontSize)
    {
        ModalTitle.FontFamily = ResolveFontFamily(fontFamily);
        ModalTitle.FontSize = Math.Clamp(fontSize, 14, 64);
    }

    private static void ApplyModalBodyFont(TextBlock block, string fontFamily, double fontSize)
    {
        block.FontFamily = ResolveFontFamily(fontFamily);
        block.FontSize = Math.Clamp(fontSize, 9, 40);
        block.LineHeight = Math.Ceiling(block.FontSize * 1.62);
        block.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
    }

    private static FontFamily ResolveFontFamily(string fontFamily)
    {
        var resourceKey = fontFamily switch
        {
            "Oswald" => "DisplayFont",
            "JetBrains Mono" => "MonoFont",
            _ => "BodyFont"
        };

        return Application.Current?.TryFindResource(resourceKey) as FontFamily
               ?? new FontFamily("Segoe UI");
    }

    private void CloseModal_Click(object sender, RoutedEventArgs e) => CloseModal();

    private void ModalPrimary_Click(object sender, RoutedEventArgs e)
    {
        var callback = _modalPrimaryCallback;
        CloseModal();
        callback?.Invoke();
    }

    private void ModalTertiary_Click(object sender, RoutedEventArgs e)
    {
        var callback = _modalTertiaryCallback;
        CloseModal();
        callback?.Invoke();
    }

    private void CloseModal()
    {
        ModalHost.Visibility = Visibility.Collapsed;
        _modalPrimaryCallback = null;
        _modalTertiaryCallback = null;
    }

    private void ShowToast(string text, bool success = true)
    {
        ToastText.Text = text;
        ToastHost.BorderBrush = GetBrush(success ? "Lime" : "Amber");
        ToastHost.Visibility = Visibility.Visible;
        ToastHost.Opacity = 0;

        ToastHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));

        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ToastTimer_Tick(object? sender, EventArgs e)
    {
        _toastTimer.Stop();

        var animation = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220));
        animation.Completed += (_, _) => ToastHost.Visibility = Visibility.Collapsed;
        ToastHost.BeginAnimation(OpacityProperty, animation);
    }

    // =================================================================
    // Win32: разворот в рабочую область монитора, а не под панель задач
    // =================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMinMaxInfo
    {
        public NativePoint ptReserved;
        public NativePoint ptMaxSize;
        public NativePoint ptMaxPosition;
        public NativePoint ptMinTrackSize;
        public NativePoint ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref NativeMonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW")]
    private static extern bool PlaySound(string pszSound, IntPtr hmod, uint fdwSound);
}
