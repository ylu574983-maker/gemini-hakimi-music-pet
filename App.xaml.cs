using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using WpfApp = System.Windows.Application;

namespace HakimiPet;

public partial class App : WpfApp
{
    private const string MutexName = @"Global\HakimiMusicEdition_SingleInstance_v1";
    private Mutex? _singleInstanceMutex;

    private static string AppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HakimiMusicEdition");

    public static string CrashLogPath => Path.Combine(AppDataDir, "crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            Directory.CreateDirectory(AppDataDir);
        }
        catch
        {
            // ignore
        }

        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, MutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            createdNew = false;
        }

        if (!createdNew)
        {
            Shutdown();
            return;
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch
        {
            // ignore
        }

        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("DispatcherUnhandledException", e.Exception);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogCrash("DomainUnhandledException", e.ExceptionObject as Exception);
    }

    public static void LogCrash(string tag, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            string text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{tag}] {ex}\n\n";
            File.AppendAllText(CrashLogPath, text);
        }
        catch
        {
            // ignore
        }
    }
}
