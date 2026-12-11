using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace PickMoney.App;

public partial class App : Application
{
    /// <summary>
    /// 崩溃日志目录。程序是 WinExe，没有控制台，
    /// 未捕获异常默认会让进程静默退出，表现为"闪崩且没有日志"。
    /// </summary>
    private static string CrashLogDirectory => Path.Combine(AppContext.BaseDirectory, "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // UI 线程未捕获异常：记录后继续运行，避免整个程序被干掉
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 非 UI 线程未捕获异常：只能记录，进程仍会退出
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        // 未观察的 Task 异常：标记为已观察，避免在 GC 时触发进程退出
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog("DispatcherUnhandledException", e.Exception);

        // 标记为已处理，让程序继续运行。异常详情已落盘，可在 logs 目录查看。
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("AppDomain.UnhandledException", e.ExceptionObject as Exception);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    /// <summary>
    /// 把异常写入 logs/crash-*.log。
    /// 这里刻意吞掉所有异常：记录崩溃的过程本身绝不能再抛出。
    /// </summary>
    private static void WriteCrashLog(string source, Exception? exception)
    {
        try
        {
            Directory.CreateDirectory(CrashLogDirectory);

            var builder = new StringBuilder();
            builder.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            builder.AppendLine($"来源：{source}");

            var current = exception;
            var depth = 0;
            while (current is not null && depth < 8)
            {
                builder.AppendLine($"--- 异常 {depth + 1}：{current.GetType().FullName} ---");
                builder.AppendLine(current.Message);
                builder.AppendLine(current.StackTrace);
                current = current.InnerException;
                depth++;
            }

            var path = Path.Combine(CrashLogDirectory, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(path, builder.ToString());
        }
        catch
        {
            // 记录失败时不做任何事，避免二次崩溃
        }
    }
}
