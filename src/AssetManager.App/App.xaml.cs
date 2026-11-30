using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using AssetManager.App.Services;
using AssetManager.App.ViewModels;
using AssetManager.Core.Backup;
using AssetManager.Core.Database;
using AssetManager.Core.Diagnostics;
using AssetManager.Core.Services;

namespace AssetManager.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private bool _ownsSingleInstance;
    private int _recentErrors;
    private DateTime _recentErrorsSince = DateTime.MinValue;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // The log comes first, so even a failing startup leaves a trace.
        AppLog.Initialize();
        AppLog.Info("---- Asset Manager starting ----");
        AppLog.Info($"Runtime: {RuntimeInformation.FrameworkDescription}; OS: {RuntimeInformation.OSDescription}");

        // Two copies would write to the same library at the same time.
        _singleInstance = new Mutex(true, @"Local\AssetManager.SingleInstance", out _ownsSingleInstance);
        if (!_ownsSingleInstance)
        {
            AppLog.Warn("A second instance was started and closed itself");
            MessageBox.Show("Asset Manager is already running.", "Asset Manager", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error("Fatal unhandled exception", args.ExceptionObject as Exception);

        try
        {
            // Theme first, so the window (and any error dialog) opens in the right colors.
            var settings = AppSettings.Load();
            ApplyPendingRestore(settings); // before anything opens the library

            var theme = new ThemeService(settings);
            theme.Initialize();

            var library = await AssetLibrary.OpenAsync(backupOptions: new BackupOptions
            {
                Folder = settings.BackupFolder,
                AutoBackup = settings.AutoBackup ?? true,
                Keep = settings.KeepBackups ?? 15,
            });
            var viewModel = new MainViewModel(library, theme, settings);

            var window = new MainWindow(viewModel);
            MainWindow = window;
            theme.Attach(window);
            window.Show();

            await viewModel.InitializeAsync();
            AppLog.Info("Startup complete");

            _ = library.Backups.RunDailyIfDueAsync(); // in the background; never throws
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup failed", ex);
            MessageBox.Show(
                $"Asset Manager could not start:\n\n{ex.Message}\n\nDetails are in the log:\n{AppLog.CurrentFile}",
                "Asset Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Finishes a restore that was prepared in the Backups window. The library must not be open yet.</summary>
    private static void ApplyPendingRestore(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.PendingRestore)) return;

        var backup = settings.PendingRestore;
        settings.PendingRestore = null;
        settings.Save(); // cleared first, so a failing restore can't repeat on every start

        try
        {
            AppLog.Info($"Restoring the library from {backup}");
            BackupService.RestoreFile(backup, AssetDatabase.DefaultPath);
            AppLog.Info("Restore finished");
            MessageBox.Show($"Your library was restored from:\n{backup}", "Asset Manager",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppLog.Error("Restore failed", ex);
            MessageBox.Show(
                $"The library could not be restored:\n\n{ex.Message}\n\nYour current library was left as it is.",
                "Asset Manager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Keeps the app alive after an error in one action (and tells you where the details are). If errors
    /// keep coming in a burst, it stops handling them so you don't get an endless row of dialogs.
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Unhandled exception on the UI thread", e.Exception);

        var now = DateTime.UtcNow;
        if (now - _recentErrorsSince > TimeSpan.FromSeconds(10))
        {
            _recentErrorsSince = now;
            _recentErrors = 0;
        }
        if (++_recentErrors > 3)
        {
            AppLog.Error("Too many errors in a row; letting the app close");
            return; // not handled: the app closes
        }

        MessageBox.Show(
            $"Something went wrong:\n\n{e.Exception.Message}\n\nDetails are in the log:\n{AppLog.CurrentFile}\n\n" +
            "The app will carry on. If something looks wrong, restart it.",
            "Asset Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info("Asset Manager closing");
        AppLog.Shutdown();

        if (_ownsSingleInstance) _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
