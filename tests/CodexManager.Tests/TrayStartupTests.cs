using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;

namespace CodexManager.Tests;

public class TrayStartupTests
{
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupHidesOnlyOnceAndExplicitActivationKeepsWindowVisible(bool activateBeforeStartup)
    {
        var directory = Path.Combine(Path.GetTempPath(), "tray-startup-" + Guid.NewGuid().ToString("N"));
        using var store = new Store(directory);
        // If a regression starts the host, confine that attempt to loopback.
        store.Setting("remoteListenAddress", "127.0.0.1");
        store.Setting("remotePort", "0");
        var view = new MainView(store, [], []);
        var window = new Window { Content = view };
        // Invoke the same startup path with a simulated --startup launch,
        // independently of whether the headless platform offers a system tray.
        var start = typeof(MainView).GetMethod("StartDesktop", BindingFlags.Instance | BindingFlags.NonPublic)!;
        window.Show();
        try
        {
            var startup = (Task)start.Invoke(view, [window, true])!;
            Assert.True(window.IsVisible); // Startup must not hide inside the native Show call.
            if (activateBeforeStartup) view.ShowFromTray();
            await startup;
            Assert.Null(typeof(MainView).GetField("remoteServer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view));
            Assert.Equal(activateBeforeStartup, window.IsVisible);
            window.Show();
            for (var i = 0; i < 3; i++)
            {
                window.Hide();
                window.Show();
                await (Task)start.Invoke(view, [window, true])!;
                Assert.True(window.IsVisible);
            }
        }
        finally { window.Close(); view.DisposeMobile(); }
    }
}
