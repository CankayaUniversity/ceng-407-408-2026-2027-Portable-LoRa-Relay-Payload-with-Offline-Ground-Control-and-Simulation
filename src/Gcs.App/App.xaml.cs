using System.Globalization;
using System.Windows;

namespace Gcs.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Numbers in the window and the logs always use a dot decimal separator.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        base.OnStartup(e);
    }
}
