using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace CodexManager;

public partial class MainView
{
    private Button? updateButton;
    private DesktopRelease? availableUpdate;
    private (Version Version, string Path)? downloadedUpdate;
    private bool updateBusy;
    private bool restartingForUpdate;
    private StackPanel? backendUpdatePanel;
    private LoadingSpinner? backendCheckSpinner;
    private bool backendChecking;

    private void StartUpdateChecks()
    {
        if (remoteOnly || OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser() || updateButton is not null) return;
        var installation = IsDesktopHost ? DesktopUpdater.Installation() : null;
        updateButton = new Button { Name = "DesktopUpdateButton", Content = "Check for updates", FontSize = 11, Padding = new Thickness(8, 0), MinHeight = 20, IsEnabled = installation is not null };
        ToolTip.SetTip(updateButton, installation is null ? "Updates are available in installed release builds." : "Check for a newer release.");
        var checkAgain = new Button { Name = "DesktopUpdateCheckAgain", Content = "Check for updates", FontSize = 11,
            Padding = new Thickness(8, 0), MinHeight = 20, IsVisible = false };
        var updateActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { checkAgain, updateButton } };
        Grid.SetColumn(updateActions, 2);
        ((Grid)StatusBar.Child!).Children.Add(updateActions);
        // Backend updates sit left of the app update and are checked separately, so a slow
        // environment never holds up the app's own update.
        backendCheckSpinner = new LoadingSpinner { IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        backendUpdatePanel = new StackPanel { Name = "BackendUpdates", Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Children = { backendCheckSpinner } };
        Grid.SetColumn(backendUpdatePanel, 1);
        ((Grid)StatusBar.Child!).Children.Add(backendUpdatePanel);
        bool CanDownload() => availableUpdate is { } release && (downloadedUpdate is null || release.Version > downloadedUpdate.Value.Version);
        void RefreshButtons()
        {
            checkAgain.IsVisible = downloadedUpdate is not null;
            checkAgain.Content = "Check for updates";
            updateButton.Content = CanDownload() ? $"Download update {availableUpdate!.Version}"
                : downloadedUpdate is not null ? "Restart to update" : "Check for updates";
            ToolTip.SetTip(updateButton, CanDownload() ? "Download the newer release and restart when you are ready."
                : downloadedUpdate is { } staged ? $"Install {staged.Version}, reopen your chats, and resume active requests." : "Check for a newer release.");
        }
        void SetBusy(bool value)
        {
            updateBusy = value;
            updateButton.IsEnabled = checkAgain.IsEnabled = !value && !closing && installation is not null;
        }
        checkAgain.Click += async (_, _) => await CheckForUpdates(true);
        updateButton.Click += async (_, _) =>
        {
            if (updateBusy || closing) return;
            if (availableUpdate is null && downloadedUpdate is null) { await CheckForUpdates(true); return; }
            var downloading = CanDownload();
            SetBusy(true);
            try
            {
                if (downloading)
                {
                    var release = availableUpdate!;
                    updateButton.Content = "Downloading update…";
                    var path = await DesktopUpdater.Download(release, discoveryLifetime.Token);
                    downloadedUpdate = (release.Version, path);
                    RefreshButtons();
                }
                else if (downloadedUpdate is { } staged)
                {
                    await Task.Run(() => DesktopUpdater.InstallAfterExit(staged.Path));
                    restartingForUpdate = true;
                    RequestExit();
                }
            }
            catch (OperationCanceledException) { if (!closing) updateButton.Content = "Download timed out — retry"; }
            catch (Exception error)
            {
                updateButton.Content = downloading ? "Update download failed — retry" : "Update could not start — retry";
                ToolTip.SetTip(updateButton, error.Message);
            }
            finally { SetBusy(false); }
        };
        if (installation is not null) _ = PollUpdates();

        async Task CheckForUpdates(bool manual)
        {
            if (installation is null || updateBusy || closing) return;
            SetBusy(true);
            if (manual) (checkAgain.IsVisible ? checkAgain : updateButton).Content = "Checking for updates…";
            try
            {
                var release = await DesktopUpdater.Check(installation, discoveryLifetime.Token, downloadedUpdate?.Version);
                if (closing) return;
                availableUpdate = release;
                RefreshButtons();
                if (manual) StatusText.Text = CanDownload() ? $"Update {release!.Version} is available."
                    : downloadedUpdate is { } staged ? $"Update {staged.Version} is ready to install." : "The app is up to date.";
            }
            catch (Exception error)
            {
                if (closing) return;
                RefreshButtons();
                ToolTip.SetTip(checkAgain.IsVisible ? checkAgain : updateButton, "Update check failed: " + error.Message);
                if (manual) StatusText.Text = "Could not check for updates. Click to retry.";
                System.Diagnostics.Trace.WriteLine("Update check: " + error.Message);
            }
            finally { SetBusy(false); }
            if (!closing) _ = CheckBackendUpdates();
        }

        async Task PollUpdates()
        {
            var cancellation = discoveryLifetime.Token;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), cancellation);
                while (!cancellation.IsCancellationRequested)
                {
                    await CheckForUpdates(false);
                    await Task.Delay(TimeSpan.FromHours(4), cancellation);
                }
            }
            catch (OperationCanceledException) { }
        }
    }
    private async Task CheckBackendUpdates()
    {
        if (backendChecking || closing || backendCheckSpinner is null) return;
        backendChecking = true; backendCheckSpinner.IsVisible = true;
        try { await BackendMaintenance.FindUpdates(update => Dispatcher.UIThread.Post(() => ShowBackendUpdate(update)), discoveryLifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { AppDiagnostics.Record("Backend update check", error); }
        finally { backendChecking = false; backendCheckSpinner.IsVisible = false; }
    }
    private void ShowBackendUpdate(BackendUpdates.AvailableUpdate update)
    {
        if (closing || backendUpdatePanel is null) return;
        var name = "BackendUpdate_" + (update.Environment.Distro ?? "local") + "_" + update.Provider;
        var place = update.Environment.Distro ?? (OperatingSystem.IsWindows() ? "Windows" : "this computer");
        var agent = AgentProviders.Get(update.Provider).Name;
        if (backendUpdatePanel.Children.OfType<Button>().FirstOrDefault(b => b.Name == name) is { } existing)
        { if (existing.IsEnabled) ToolTip.SetTip(existing, $"{update.Detail} is available for {agent} on {place}. Click to install it."); return; }
        var label = new TextBlock { Text = "Update " + agent, VerticalAlignment = VerticalAlignment.Center };
        var icon = PlatformIcons.For(update.Environment); icon.Width = icon.Height = 12; icon.Margin = new Thickness(6, 0, 0, 0);
        var button = new Button { Name = name, Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { label, icon } }, FontSize = 11, Padding = new Thickness(8, 0), MinHeight = 20 };
        ToolTip.SetTip(button, $"{update.Detail} is available for {agent} on {place}. Click to install it.");
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false; label.Text = "Updating " + agent + "…";
            string? problem;
            try { problem = await BackendMaintenance.Apply(update, discoveryLifetime.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception error) { problem = error.Message; }
            if (closing) return;
            if (problem is null) { backendUpdatePanel.Children.Remove(button); StatusText.Text = $"{agent} is up to date on {place}."; return; }
            label.Text = "Retry " + agent + " update"; ToolTip.SetTip(button, problem); button.IsEnabled = true;
            StatusText.Text = $"Could not update {agent} on {place}: {problem}";
        };
        backendUpdatePanel.Children.Add(button);
    }
}
