using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.IO;

namespace Planning.Desktop;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ja-JP");
        if (e.Args is ["--verify", var directory])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await UiChecks.Run(Path.GetFullPath(directory)); Shutdown(0); }
            catch (Exception ex)
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "error.log"), ex.ToString());
                Shutdown(1);
            }
            return;
        }

        var window = new Window
        {
            Title = "Replan  |  開発スケジュール管理  •  Redmine 連携",
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Width = Math.Min(1340, SystemParameters.WorkArea.Width),
            Height = Math.Min(900, SystemParameters.WorkArea.Height),
            MinWidth = 960,
            MinHeight = 620,
            Background = Brushes.White,
            Content = new Shell()
        };
        if (SystemParameters.WorkArea.Width < 1200 || SystemParameters.WorkArea.Height < 760)
            window.WindowState = WindowState.Maximized;
        window.Closing += (_, args) => args.Cancel = !((Shell)window.Content).CanDiscard();
        window.Closed += (_, _) => ((Shell)window.Content).CancelSync();
        window.Show();
    }
}
