using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace LtsParticionadorWin.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        string? screenshotPath = null;
        string? themeArgument = null;
        int width = 820;
        int height = 520;
        int? selectDisk = null;
        int? selectPartition = null;
        bool demo = false;

        var args = e.Args;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--screenshot" when i + 1 < args.Length:
                    screenshotPath = args[++i];
                    break;
                case "--theme" when i + 1 < args.Length:
                    themeArgument = args[++i];
                    break;
                case "--size" when i + 1 < args.Length:
                    var parts = args[++i].ToLowerInvariant().Split('x');
                    if (parts.Length == 2
                        && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
                        && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
                        && w >= 640 && h >= 420)
                    {
                        width = w;
                        height = h;
                    }
                    break;
                case "--select-disk" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int disk))
                        selectDisk = disk;
                    break;
                case "--select-partition" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int part))
                        selectPartition = part;
                    break;
                case "--demo":
                    demo = true;
                    break;
            }
        }

        ThemeManager.Apply(ThemeManager.ResolveInitial(themeArgument));

        // Os dados de demonstração só são usados em conjunto com --screenshot (capturas de divulgação).
        var window = new MainWindow(screenshotPath, width, height, selectDisk, selectPartition, demo && screenshotPath is not null);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            MessageBox.Show(
                "Ocorreu um erro inesperado na interface:\n\n" + e.Exception.Message,
                "Lts Particionador win",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // se nem a mensagem puder ser exibida, encerra normalmente
        }
        e.Handled = true;
    }
}
