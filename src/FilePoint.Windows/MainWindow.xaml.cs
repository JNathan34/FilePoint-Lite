using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DokanNet;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Icon = System.Drawing.Icon;

namespace FilePoint.Windows;

internal partial class MainWindow : Window
{
    private enum SignInMode { Password, Verification, Token }

    private readonly Icon appIcon = new(Path.Combine(AppContext.BaseDirectory, "Assets", "FilePoint.ico"));
    private readonly Forms.NotifyIcon tray;
    private readonly TrayMenu trayMenu;
    private readonly UpdatePreferences updatePreferences = new();
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    private readonly DispatcherTimer mountTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private GitHubUpdate? availableUpdate;
    private Version? notifiedVersion;
    private bool checkingUpdate;
    private bool showingUpdates;
    private MountedDrive? drive;
    private SavedConnection? saved;
    private SignInMode signInMode;
    private bool busy;
    private bool exitRequested;
    private bool checkingSession;
    private Action? notificationAction;
    private DriveConnection? displayedConnection;
    private bool retrySavedConnection;

    internal MainWindow()
    {
        InitializeComponent();
        try { WindowsStartup.MigrateName(); } catch (Exception) { }
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri(Path.Combine(
            AppContext.BaseDirectory, "Assets", "FilePoint.ico")));
        BrandLogo.Source = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri(Path.Combine(
            AppContext.BaseDirectory, "Assets", "FilePoint.png")));
        UiTheme.StyleCaption(this);

        tray = new Forms.NotifyIcon { Icon = appIcon, Text = "FilePoint Lite" };
        trayMenu = new TrayMenu(appIcon, ShowWindow, OpenDrive, ShowRecycleBin, QueueUpdates, () => { exitRequested = true; Close(); },
            () => OpenExternal(WritableFile.RecoveryPath));
        trayMenu.Opening += (_, _) => trayMenu.RefreshState(drive?.Path, busy, availableUpdate?.Version,
            HasRecoveryFiles(), drive?.HasRecycleBin == true, drive?.Connection, retrySavedConnection);
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(() => notificationAction?.Invoke());
        tray.Visible = true;

        Loaded += (_, _) =>
        {
            UsernameBox.Focus();
            StartUpdateChecks();
        };
        updateTimer.Tick += async (_, _) => await CheckForUpdate();
        mountTimer.Tick += async (_, _) => await CheckDriveConnection();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAddressChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                Hide();
        };
        Deactivated += (_, _) => SetPasswordVisibility(false);
        Closing += (_, args) =>
        {
            if (busy)
                args.Cancel = true;
            else if (drive is not null && !exitRequested)
            {
                args.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            updateTimer.Stop();
            mountTimer.Stop();
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAddressChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            PasswordInput.Clear();
            RevealedPassword.Clear();
            TokenInput.Clear();
            try { drive?.Dispose(); }
            finally { tray.Dispose(); trayMenu.Dispose(); appIcon.Dispose(); }
        };
        try { saved = SavedConnection.Load(); }
        catch (Exception) { /* Password sign-in remains available if the saved API token cannot be read. */ }
    }

    internal async Task Start(bool startInTray)
    {
        if (startInTray)
            StartUpdateChecks();
        if (saved is not { } connection)
            return;

        AddressBox.Text = connection.Address;
        UsernameBox.Text = connection.Username ?? "";
        RememberLogin.IsChecked = connection.HasPassword;
        await ReconnectSaved(connection);
    }

    private void StartUpdateChecks()
    {
        if (!updatePreferences.AutomaticChecks || updateTimer.IsEnabled)
            return;
        updateTimer.Start();
        _ = CheckForUpdate();
    }

    private void OpenOptions(object sender, RoutedEventArgs args)
    {
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            VerticalOffset = 4 };
        AddOption(availableUpdate is null ? "Updates…" : $"Update {availableUpdate.Version} available", QueueUpdates);
        if (drive?.HasRecycleBin == true)
            AddOption("Recycle Bin", ShowRecycleBin);
        var startup = new MenuItem
        {
            Header = "Start with Windows",
            Style = (Style)FindResource(typeof(MenuItem)),
            IsCheckable = true
        };
        try { startup.IsChecked = WindowsStartup.IsEnabled; }
        catch (IOException) { startup.IsEnabled = false; }
        startup.Click += (_, _) =>
        {
            try { WindowsStartup.SetEnabled(startup.IsChecked); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                startup.IsChecked = !startup.IsChecked;
                ShowStatus("Windows couldn’t change FilePoint’s startup setting.");
            }
        };
        menu.Items.Add(startup);
        if (drive is null && signInMode == SignInMode.Password)
            AddOption("Sign in with an API token", ShowTokenSignIn);
        if (saved is not null)
            AddOption("Forget saved sign-in", ForgetSavedSignIn);
        MoreButton.ContextMenu = menu;
        menu.IsOpen = true;

        void AddOption(string title, Action action)
        {
            var item = new MenuItem { Header = title, Style = (Style)FindResource(typeof(MenuItem)) };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private void ShowTokenSignIn()
    {
        bool hasToken = saved is { HasPassword: false, Token.Length: > 0 };
        if (hasToken && AddressBox.Text == "https://files.plexpoint.uk")
            AddressBox.Text = saved!.Address;
        RememberToken.IsChecked = hasToken;
        SetSignInMode(SignInMode.Token);
        ShowStatus(hasToken ? "A saved API token can be used for its original server." : null, error: false);
        TokenInput.Focus();
    }

    private void ForgetSavedSignIn()
    {
        try
        {
            SavedConnection.Forget();
            saved = null;
            drive?.ForgetPassword();
            TokenInput.Clear();
            RememberToken.IsChecked = false;
            RememberLogin.IsChecked = false;
            if (signInMode == SignInMode.Verification)
                SetSignInMode(SignInMode.Password);
            ShowStatus("Saved sign-in removed.", error: false);
        }
        catch (IOException) { ShowStatus("Windows couldn’t remove the saved sign-in."); }
        catch (UnauthorizedAccessException) { ShowStatus("Windows couldn’t remove the saved sign-in."); }
    }

    private void SetSignInMode(SignInMode mode)
    {
        SetPasswordVisibility(false);
        signInMode = mode;
        Credentials.Visibility = mode == SignInMode.Verification ? Visibility.Collapsed : Visibility.Visible;
        VerificationFields.Visibility = mode == SignInMode.Verification ? Visibility.Visible : Visibility.Collapsed;
        PasswordFields.Visibility = mode == SignInMode.Password ? Visibility.Visible : Visibility.Collapsed;
        TokenFields.Visibility = mode == SignInMode.Token ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = mode == SignInMode.Password ? Visibility.Collapsed : Visibility.Visible;
        Heading.Text = mode switch
        {
            SignInMode.Verification => "Verify your sign-in",
            SignInMode.Token => "Connect with an API token",
            _ => "Sign in"
        };
        Introduction.Text = mode switch
        {
            SignInMode.Verification => "Enter the code from your authenticator app.",
            SignInMode.Token => "Use a FilePoint API token to connect your account.",
            _ => "Open your FilePoint folders in File Explorer."
        };
        ConnectButton.Content = mode == SignInMode.Verification ? "Verify and connect" : "Connect";
    }

    private void TogglePasswordVisibility(object sender, RoutedEventArgs args) =>
        SetPasswordVisibility(RevealedPassword.Visibility != Visibility.Visible);

    private void SetPasswordVisibility(bool show)
    {
        if (show == (RevealedPassword.Visibility == Visibility.Visible))
            return;

        if (show)
        {
            RevealedPassword.Text = PasswordInput.Password;
            RevealedPassword.CaretIndex = RevealedPassword.Text.Length;
            PasswordInput.Clear();
        }
        else
        {
            PasswordInput.Password = RevealedPassword.Text;
            RevealedPassword.Clear();
        }
        PasswordInput.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        RevealedPassword.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PasswordLabel.Target = show ? RevealedPassword : PasswordInput;
    }

    private void BackToSignIn(object sender, RoutedEventArgs args)
    {
        CodeBox.Clear();
        PasswordInput.Clear();
        TokenInput.Clear();
        SetSignInMode(SignInMode.Password);
        ShowStatus(null);
        UsernameBox.Focus();
    }

    private async void Connect(object sender, RoutedEventArgs args)
    {
        if (busy || drive is not null)
            return;

        retrySavedConnection = false;
        SetPasswordVisibility(false);
        string input = AddressBox.Text.Trim();
        if (input.Length > 0 && !input.Contains("://", StringComparison.Ordinal))
            input = "https://" + input;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var server) || server.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(server.Host) || !string.IsNullOrEmpty(server.UserInfo) || server.AbsolutePath != "/"
            || server.Query.Length != 0 || server.Fragment.Length != 0)
        {
            ShowStatus("Enter an HTTPS server address, such as https://files.plexpoint.uk.");
            AddressBox.Focus();
            return;
        }

        bool apiTokenMode = signInMode == SignInMode.Token;
        string user = UsernameBox.Text.Trim();
        string secret = apiTokenMode ? TokenInput.Password.Trim() : PasswordInput.Password;
        bool usesSavedToken = apiTokenMode && secret.Length == 0 &&
            saved is { HasPassword: false, Token.Length: > 0 } && saved.Address == server.AbsoluteUri;
        if (usesSavedToken)
            secret = saved!.Token!;
        if (signInMode == SignInMode.Verification && secret.Length == 0 &&
            saved is { HasPassword: true } connection && connection.Address == server.AbsoluteUri && connection.Username == user)
            secret = connection.Password!;
        string code = signInMode == SignInMode.Verification ? CodeBox.Text.Trim() : "";
        if (!apiTokenMode && user.Length == 0)
        {
            ShowStatus("Enter your username.");
            UsernameBox.Focus();
            return;
        }
        if (secret.Length == 0)
        {
            ShowStatus(apiTokenMode ? "Enter your FilePoint API token." : "Enter your password.");
            if (apiTokenMode)
                TokenInput.Focus();
            else
                PasswordInput.Focus();
            return;
        }
        if (signInMode == SignInMode.Verification && code.Length == 0)
        {
            ShowStatus("Enter your verification code.");
            CodeBox.Focus();
            return;
        }

        bool remember = (apiTokenMode ? RememberToken.IsChecked : RememberLogin.IsChecked) == true;
        await ConnectToServer(server, apiTokenMode, user, secret, code, remember,
            usesSavedToken, openExplorer: true);
    }

    private async Task ConnectToServer(Uri server, bool apiTokenMode, string user, string secret, string code,
        bool remember, bool usesSavedToken, bool openExplorer, SavedConnection? reconnect = null)
    {
        bool focusCode = false;
        retrySavedConnection = false;
        SetBusy(true);
        ConnectButton.Content = "Connecting…";
        ShowStatus(null);
        try
        {
            drive = await Task.Run(() => MountedDrive.Connect(server, apiTokenMode, user, secret, code,
                ReportUploadFailure, ReportRecycleFailure, reconnect));
            AddressBox.Text = server.AbsoluteUri.TrimEnd('/');
            PasswordInput.Clear();
            TokenInput.Clear();
            CodeBox.Clear();
            drive.ConnectionChanged += OnConnectionChanged;
            ShowConnected(server.Host);
            mountTimer.Start();
            try
            {
                if (reconnect is null && remember && !usesSavedToken)
                {
                    var connection = apiTokenMode ? new SavedConnection(server.AbsoluteUri, secret) :
                        new SavedConnection(server.AbsoluteUri, code.Length > 0 ? drive.SessionToken : null, user, secret);
                    connection.Save();
                    saved = connection;
                    drive.RememberPassword(connection);
                }
                else if (reconnect is null && !remember)
                {
                    SavedConnection.Forget();
                    saved = null;
                }
            }
            catch (Exception) { ShowStatus("Connected. Windows couldn’t update the saved sign-in."); }
            if (openExplorer && drive.Path is { } path)
                OpenExternal(path);
        }
        catch (VerificationRequiredException)
        {
            SetSignInMode(SignInMode.Verification);
            if (reconnect is not null)
                ShowStatus("Enter a new verification code to reconnect.", error: false);
            focusCode = true;
        }
        catch (Exception error)
        {
            bool missingDriver = error is DllNotFoundException or TypeInitializationException;
            retrySavedConnection = reconnect is not null && FilePointApi.IsConnectionFailure(error);
            if (retrySavedConnection)
            {
                mountTimer.Start();
                if (tray.Text != OfflineTitle)
                    NotifyOffline();
            }
            else
                tray.Text = "FilePoint Lite";
            ShowStatus(error switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } when signInMode == SignInMode.Verification =>
                    "FilePoint couldn’t verify that code. Try a new code from your authenticator app.",
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } when reconnect is not null =>
                    "FilePoint couldn’t reuse your saved sign-in. Sign in again to reconnect.",
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } when !apiTokenMode =>
                    "FilePoint didn’t accept that username or password.",
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } when usesSavedToken =>
                    "FilePoint didn’t accept the saved API token. Sign in again to open your drive.",
                _ when retrySavedConnection => OfflineMessage,
                _ when FilePointApi.IsConnectionFailure(error) =>
                    "FilePoint couldn’t reach the server. Check the address and your connection.",
                DllNotFoundException or TypeInitializationException =>
                    "FilePoint needs its Windows driver. Run FilePoint Setup to install it.",
                DokanException => "FilePoint couldn’t open its Explorer drive. Check that a drive letter is available.",
                _ => error.Message
            });
            DriverHelp.Visibility = missingDriver ? Visibility.Visible : Visibility.Collapsed;
            if (signInMode == SignInMode.Verification)
            {
                CodeBox.Clear();
                focusCode = true;
            }
        }
        finally
        {
            SetBusy(false);
            ConnectButton.Content = signInMode == SignInMode.Verification ? "Verify and connect" : "Connect";
            if (focusCode)
                CodeBox.Focus();
        }
    }

    private void ShowConnected(string host)
    {
        AccountName.Text = drive!.Username;
        ServerName.Text = host;
        UpdateConnectionStatus();
        SignInPanel.Visibility = Visibility.Collapsed;
        ConnectedPanel.Visibility = Visibility.Visible;
    }

    private const string OfflineTitle = "FilePoint Lite is offline";
    private const string OfflineMessage = "Can’t reach FilePoint. Check your Wi-Fi or network connection. We’ll retry automatically.";

    private void NotifyOffline()
    {
        tray.Text = OfflineTitle;
        notificationAction = ShowWindow;
        tray.ShowBalloonTip(8000, OfflineTitle, OfflineMessage, Forms.ToolTipIcon.Warning);
    }

    private void OnConnectionChanged() => _ = Dispatcher.InvokeAsync(UpdateConnectionStatus);

    private void UpdateConnectionStatus()
    {
        if (exitRequested || drive is not { } mounted) return;
        var state = mounted.Connection;
        bool changed = displayedConnection != state;
        displayedConnection = state;
        bool connected = state == DriveConnection.Connected;
        ConnectionDot.Fill = connected ? Brushes.MediumSeaGreen : Brushes.Orange;
        BrowseButton.IsEnabled = connected && mounted.Path is not null;
        if (state == DriveConnection.Offline)
        {
            Heading.Text = "Offline";
            Introduction.Text = OfflineMessage + " Recent folders may still be visible. Opening or saving files needs a connection.";
            if (changed) NotifyOffline();
        }
        else if (state == DriveConnection.SignInRequired)
        {
            Heading.Text = "Sign in again";
            Introduction.Text = "Your sign-in has expired. Disconnect, then sign in again to open your drive.";
            tray.Text = "FilePoint Lite · Sign in again";
            if (changed)
            {
                notificationAction = ShowWindow;
                tray.ShowBalloonTip(8000, tray.Text, Introduction.Text, Forms.ToolTipIcon.Warning);
            }
        }
        else
        {
            tray.Text = "FilePoint Lite";
            Heading.Text = "Connected";
            Introduction.Text = "Your FilePoint drive is ready.";
        }
    }

    private Task ReconnectSaved(SavedConnection connection) =>
        Uri.TryCreate(connection.Address, UriKind.Absolute, out var server)
            ? ConnectToServer(server, apiTokenMode: !connection.HasPassword, connection.Username ?? "", "", "",
                remember: true, usesSavedToken: false, openExplorer: false, reconnect: connection)
            : Task.CompletedTask;

    private void OnNetworkAddressChanged(object? sender, EventArgs args) => QueueDriveCheck();

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume)
            QueueDriveCheck();
    }

    private void QueueDriveCheck() => _ = Dispatcher.InvokeAsync(() => CheckDriveConnection(probe: true));

    private async Task CheckDriveConnection(bool probe = false)
    {
        if (busy || checkingSession || exitRequested || showingUpdates)
            return;
        if (drive is not { } mounted)
        {
            if (retrySavedConnection && saved is { } connection)
                await ReconnectSaved(connection);
            else
                mountTimer.Stop();
            return;
        }
        if (mounted.IsRunning)
        {
            if (probe || mounted.Connection == DriveConnection.Offline || mounted.SessionRenewalDue)
            {
                checkingSession = true;
                try { await Task.Run(mounted.CheckConnection); }
                finally { checkingSession = false; }
            }
            return;
        }

        SetBusy(true);
        BrowseButton.IsEnabled = false;
        Introduction.Text = "Reconnecting your FilePoint drive…";
        try
        {
            await Task.Run(mounted.RestoreMount);
            await Task.Run(mounted.CheckConnection);
            ShowConnected(ServerName.Text);
        }
        catch (Exception)
        {
            Introduction.Text = "FilePoint couldn’t reopen the drive. It will try again shortly.";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Disconnect(object sender, RoutedEventArgs args)
    {
        if (busy || drive is not { } mounted)
            return;
        mountTimer.Stop();
        SetBusy(true);
        DisconnectButton.Content = "Disconnecting…";
        ShowStatus(null);
        try
        {
            mounted.ConnectionChanged -= OnConnectionChanged;
            await Task.Run(mounted.Dispose);
        }
        catch (Exception)
        {
            ShowStatus("Windows couldn’t finish disconnecting. Close and reopen FilePoint before reconnecting.");
        }
        finally
        {
            drive = null;
            displayedConnection = null;
            tray.Text = "FilePoint Lite";
            ConnectedPanel.Visibility = Visibility.Collapsed;
            SignInPanel.Visibility = Visibility.Visible;
            DisconnectButton.Content = "Disconnect";
            SetSignInMode(SignInMode.Password);
            SetBusy(false);
            PasswordInput.Focus();
        }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        Credentials.IsEnabled = VerificationFields.IsEnabled = ConnectButton.IsEnabled =
            DisconnectButton.IsEnabled = BackButton.IsEnabled = MoreButton.IsEnabled = !value;
    }

    private void ShowStatus(string? message, bool error = true)
    {
        DriverHelp.Visibility = Visibility.Collapsed;
        StatusText.Text = message ?? "";
        StatusText.Foreground = (Brush)FindResource(error ? "ErrorBrush" : "MutedBrush");
        StatusText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowWindow()
    {
        WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    private void Browse(object sender, RoutedEventArgs args) => OpenDrive();
    private void OpenSetup(object sender, RoutedEventArgs args) => OpenExternal(GitHubUpdates.ReleasesUrl);

    private void OpenDrive()
    {
        if (!busy && drive?.Path is { } path)
            OpenExternal(path);
    }

    private void OpenExternal(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception) { ShowStatus("Windows couldn’t open that location."); }
    }

    private void ShowRecycleBin()
    {
        if (busy || showingUpdates || drive is not { HasRecycleBin: true } connected)
            return;
        if (connected.Path is { } mountPath)
        {
            try { Process.Start(new ProcessStartInfo(System.IO.Path.Combine(mountPath, FilePointDrive.RecycleBinFolder)) { UseShellExecute = true }); }
            catch (Exception) { ShowStatus("Windows couldn’t open the FilePoint Recycle Bin."); }
        }
    }

    private static bool HasRecoveryFiles()
    {
        try { return Directory.EnumerateFiles(WritableFile.RecoveryPath, "*", SearchOption.AllDirectories).Any(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private void ReportUploadFailure(string path) => Dispatcher.BeginInvoke(() =>
    {
        if (exitRequested)
            return;
        notificationAction = () => OpenExternal(WritableFile.RecoveryPath);
        const string message = "FilePoint kept a local copy. Open Unsaved Uploads from the tray menu.";
        ShowStatus($"Couldn’t save {Path.GetFileName(path)} to the server. {message}");
        tray.ShowBalloonTip(8000, "FilePoint save failed", message, Forms.ToolTipIcon.Warning);
    });

    private void ReportRecycleFailure(string name) => Dispatcher.BeginInvoke(() =>
    {
        if (exitRequested)
            return;
        string message = $"FilePoint couldn’t confirm that {name} moved to the Recycle Bin. Refresh Explorer and check FilePoint’s Recycle Bin.";
        ShowStatus(message);
        notificationAction = ShowWindow;
        tray.ShowBalloonTip(8000, "FilePoint delete failed", message, Forms.ToolTipIcon.Warning);
    });

    private async Task CheckForUpdate()
    {
        if (checkingUpdate)
            return;
        checkingUpdate = true;
        try
        {
            using var github = new GitHubUpdates();
            var update = await github.CheckAsync(GitHubUpdates.CurrentVersion, CancellationToken.None);
            if (exitRequested)
                return;
            SetUpdate(update);
            if (tray.Visible && update is not null && update.Version != notifiedVersion)
            {
                notifiedVersion = update.Version;
                notificationAction = QueueUpdates;
                tray.ShowBalloonTip(5000, "FilePoint Lite update", $"Version {update.Version} is available.", Forms.ToolTipIcon.Info);
            }
        }
        catch (Exception)
        {
            // A failed background check must never interrupt FilePoint or its mount.
        }
        finally
        {
            checkingUpdate = false;
        }
    }

    private void SetUpdate(GitHubUpdate? update)
    {
        updatePreferences.Checked();
        availableUpdate = update;
        UpdateNotice.Visibility = update is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateNotice.Content = update is null ? "Updates" : $"FilePoint {update.Version} is available - update and restart";
        MoreButton.ToolTip = update is null ? "Options" : $"Update {update.Version} available";
    }

    private void OpenUpdates(object sender, RoutedEventArgs args) => QueueUpdates();

    private void QueueUpdates()
    {
        // Let the tray or Options menu release its input before entering the WPF modal loop.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ShowUpdates));
    }

    private void ShowUpdates()
    {
        if (exitRequested || busy || showingUpdates)
            return;
        ShowWindow();
        var window = new UpdateWindow(this, availableUpdate, SetUpdate, updatePreferences, enabled =>
        {
            updatePreferences.Configure(enabled);
            if (enabled) StartUpdateChecks();
            else updateTimer.Stop();
        });
        showingUpdates = true;
        try
        {
            if (window.ShowDialog() != true)
                return;
        }
        finally
        {
            showingUpdates = false;
        }

        if (window.InstallerPath is not { } installer)
            return;
        try
        {
            UpdateInstall.Start(installer);
            exitRequested = true;
            Close();
        }
        catch (Exception error)
        {
            MessageBox.Show($"Setup could not start. {error.Message}", "FilePoint Lite update",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
