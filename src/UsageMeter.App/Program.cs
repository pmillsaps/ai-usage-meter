using Velopack;

namespace UsageMeter.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // The installer starts the app with its own arguments for install, update and uninstall steps, handled (and ended)
        // here. Status line runs skip this: they must be quick and never set off an update.
        if (!args.Contains(App.StatusLineArgument))
            VelopackApp.Build()
                .OnBeforeUninstallFastCallback(_ => Autostart.Enabled = false)
                .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
