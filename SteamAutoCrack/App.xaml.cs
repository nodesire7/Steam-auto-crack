using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Serilog;

namespace SteamAutoCrack;

/// <summary>
///     Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // The settings window used to crash the whole process when a XAML resource could not be
        // resolved. Log the exception, tell the user and keep the application alive.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.SetObserved();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);

        try
        {
            MessageBox.Show(
                "发生了一个未处理的错误，程序会继续运行。\n详细信息已写入 error.log。\n\n" + e.Exception.Message,
                "SteamAutoCrack", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // ignored
        }

        e.Handled = true;
    }

    private static void LogCrash(Exception? exception)
    {
        if (exception == null) return;

        try
        {
            Log.Error(exception, "Unhandled exception.");
        }
        catch
        {
            // Serilog may not be configured yet.
        }

        try
        {
            File.AppendAllText(Path.Combine(SteamAutoCrack.Core.Config.Config.BaseDirectory, "error.log"),
                $"[ERR] [Crash] {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{exception}{Environment.NewLine}");
        }
        catch
        {
            // ignored
        }
    }
}
