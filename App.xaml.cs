using System.Threading;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using LingoDock.Interop;

namespace LingoDock;

public sealed record StartupOptions(
    bool DisableAutoHide,
    string? InitialSearch,
    bool StartHidden);

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += App_DispatcherUnhandledException;

        _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\LingoDock.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            NativeMethods.PostMessage(
                NativeMethods.HwndBroadcast,
                NativeMethods.ShowWindowMessage,
                IntPtr.Zero,
                IntPtr.Zero);
            Shutdown();
            return;
        }

        try
        {
            var options = ParseOptions(e.Args);
            var window = new MainWindow(options);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            MessageBox.Show(
                "LingoDock 启动失败，错误日志已写入本地。",
                "LingoDock",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception);
        MessageBox.Show(
            "LingoDock 遇到一个界面错误，已记录日志。请重新启动应用。",
            "LingoDock",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private static void WriteCrashLog(Exception exception)
    {
        try
        {
            var directory = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LingoDock");
            System.IO.Directory.CreateDirectory(directory);
            var lineInfo = exception is XamlParseException xamlException
                ? $"XAML line {xamlException.LineNumber}, position {xamlException.LinePosition}\n"
                : string.Empty;
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(directory, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {lineInfo}{exception}\n\n");
        }
        catch
        {
            // Logging must not hide the original failure.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
                // The mutex may not be owned if startup was interrupted.
            }

            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }

    private static StartupOptions ParseOptions(IReadOnlyList<string> args)
    {
        var disableAutoHide = false;
        var startHidden = false;
        string? initialSearch = null;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (argument.Equals("--no-autohide", StringComparison.OrdinalIgnoreCase))
            {
                disableAutoHide = true;
            }
            else if (argument.Equals("--start-hidden", StringComparison.OrdinalIgnoreCase))
            {
                startHidden = true;
            }
            else if (argument.Equals("--search", StringComparison.OrdinalIgnoreCase)
                     && index + 1 < args.Count)
            {
                initialSearch = args[++index];
            }
            else if (argument.StartsWith("--search=", StringComparison.OrdinalIgnoreCase))
            {
                initialSearch = argument["--search=".Length..].Trim('"');
            }
        }

        return new StartupOptions(disableAutoHide, initialSearch, startHidden);
    }
}
