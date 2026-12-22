using System.Reflection;
using System.Windows;

namespace OPOP.PlaylistEditor
{
    public partial class App : Application
    {
        public App()
        {
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            try
            {
                MainWindow = new MainWindow
                {
                    Title = $"OPOP Playlist Editor {App.GetDisplayVersion()}"
                };
                MainWindow.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to load MainWindow:\n{ex.Message}\n\n{ex.StackTrace}", "Startup Error");
                Shutdown(1);
            }
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            MessageBox.Show($"An error occurred:\n{e.Exception.Message}\n\n{e.Exception.StackTrace}", "Application Error");
            e.Handled = true;
        }

        public static string GetDisplayVersion()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? string.Empty : $"v{version.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";
        }

        private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            MessageBox.Show($"A fatal error occurred:\n{ex?.Message}\n\n{ex?.StackTrace}", "Fatal Error");
        }
    }
}
