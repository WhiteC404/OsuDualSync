using System.IO;
using System.Windows;

namespace OsuDualSync.Gui;

public partial class App : Application
{
    public static string ResolveConfigPath(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return Path.Combine(AppContext.BaseDirectory, "config.json");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string configPath = ResolveConfigPath(e.Args);
        string? launchTarget = null;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i].Equals("--launch", StringComparison.OrdinalIgnoreCase))
            {
                launchTarget = e.Args[i + 1].Trim().ToLowerInvariant();
                break;
            }
        }

        if (launchTarget is "stable" or "lazer")
        {
            var splash = new QuickLaunchWindow(configPath, launchTarget);
            MainWindow = splash;
            splash.Show();
        }
        else
        {
            var main = new MainWindow(configPath);
            MainWindow = main;
            main.Show();
        }
    }
}
