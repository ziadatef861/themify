using Microsoft.UI.Xaml;
using Themify.App.Services;

namespace Themify.App;

public partial class App : Application
{
    public static MainWindow Window { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log.Error("Unhandled UI exception", e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppServices.Start();   // settings load synchronously; everything else initializes off the UI thread
        Accent.Apply(AppServices.Settings.Current.AccentColor);
        Window = new MainWindow();
        Window.Activate();
        if (Environment.GetCommandLineArgs().Contains("--minimized") && Window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p) p.Minimize();
    }
}
