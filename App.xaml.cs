using System;
using System.IO;
using Microsoft.UI.Xaml;

namespace AuraPlayer;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "aura_player.log"),
                    $"[UNHANDLED] {e.Message} :: {e.Exception}{Environment.NewLine}");
            }
            catch { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string? initialMedia = null;
        var cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Length > 1 && !string.IsNullOrWhiteSpace(cmdArgs[1]))
        {
            initialMedia = cmdArgs[1];
        }

        try
        {
            _window = new MainWindow(initialMedia);
            _window.Activate();
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "aura_player.log"),
                    $"[LAUNCH_ERROR] {ex}{Environment.NewLine}");
            }
            catch { }
            throw;
        }
    }
}
