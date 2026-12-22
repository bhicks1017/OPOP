using System.Windows;
using System;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OPOP.Server
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

            base.OnStartup(e);

            try
            {
                // Log startup diagnostics
                LogDiagnostics();

                var wnd = new MainWindow();
                wnd.Show();
            }
            catch (Exception ex)
            {
                LogException("Startup", ex);
                MessageBox.Show($"Fatal startup error:\n{ex.GetType().Name}: {ex.Message}\n\nCheck opop-startup.log in temp folder.", "OPOP Server - Startup Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                throw;
            }
        }

        private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogException("UnhandledException", ex);
            }
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            LogException("DispatcherUnhandledException", e.Exception);
            e.Handled = false;
        }

        private void TaskScheduler_UnobservedTaskException(object? sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            LogException("UnobservedTaskException", e.Exception);
            e.SetObserved();
        }

        private static void LogDiagnostics()
        {
            try
            {
                var logPath = Path.Combine(Path.GetTempPath(), "opop-startup.log");
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"=== OPOP Server Startup - {DateTime.UtcNow:O} ===");
                sb.AppendLine($"OS: {Environment.OSVersion}");
                sb.AppendLine($"Process: {Process.GetCurrentProcess().ProcessName} (PID: {Process.GetCurrentProcess().Id})");
                sb.AppendLine($"App Directory: {AppContext.BaseDirectory}");
                sb.AppendLine($"Temp Directory: {Path.GetTempPath()}");
                sb.AppendLine($".NET Runtime: {RuntimeInformation.FrameworkDescription}");
                sb.AppendLine($"Processor Count: {Environment.ProcessorCount}");
                sb.AppendLine($"Available Memory: {GC.GetTotalMemory(false) / 1024 / 1024} MB");
                sb.AppendLine();

                File.AppendAllText(logPath, sb.ToString());
            }
            catch { }
        }

        private static void LogException(string context, Exception ex)
        {
            try
            {
                var logPath = Path.Combine(Path.GetTempPath(), "opop-startup.log");
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[{DateTime.UtcNow:O}] {context} Exception:");
                sb.AppendLine($"Type: {ex.GetType().FullName}");
                sb.AppendLine($"Message: {ex.Message}");
                sb.AppendLine($"Stack:\n{ex.StackTrace}");
                if (ex.InnerException != null)
                {
                    sb.AppendLine($"Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
                }
                sb.AppendLine();

                File.AppendAllText(logPath, sb.ToString());
                Debug.WriteLine(sb.ToString());
            }
            catch { }
        }
    }
}
