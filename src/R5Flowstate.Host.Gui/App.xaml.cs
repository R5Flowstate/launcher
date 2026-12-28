using System.Windows;
using R5Flowstate.Contracts;
using R5Flowstate.Shell;

namespace R5Flowstate.HostGui;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ThemePalette.Apply(GameBuild.S30);
        base.OnStartup(e);
    }
}
