using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Media;

namespace CodexManager;

public partial class MainView
{
    private MobileSharePicker? mobileSharePicker;
    private TaskCompletionSource? mobileShareCompletion;

    public Task ShowMobileShare(MobileShare? share, string? error = null)
    {
        if (closing || !remoteOnly || mobileSharePicker is not null || (share is null && error is null)) return Task.CompletedTask;
        var completion = mobileShareCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var picker = new MobileSharePicker(error, ShareRequest, (host, id) =>
        {
            if (share is null) return;
            store.Setting(RemoteCollapsedKey(host), "0");
            OpenRemoteHost(host);
            remoteView?.SetConnectionCollapsed(false);
            if (remoteView is null || !remoteView.StageMobileShare(id, share)) throw new IOException("The selected chat is no longer available.");
            DismissMobileShare();
        }, ShowConnectionSettings, () => DismissMobileShare());
        picker.Background = Brushes.Black;
        picker.Bind(BackgroundProperty, this.GetResourceObservable("AppBackground"));
        picker.ZIndex = 90;
        mobileSharePicker = picker;
        Grid.SetColumnSpan(picker, 3); Grid.SetRowSpan(picker, 3);
        RootPanes.Children.Add(picker);
        CollapseSidebar();
        RefreshMobileShareHosts();
        return completion.Task;
    }

    private void RefreshMobileShareHosts() => mobileSharePicker?.SetHosts(RemoteSettings.Hosts(store), store.Setting(LastRemoteHostKey));

    public bool DismissMobileShare()
    {
        if (mobileSharePicker is not { } picker) return false;
        mobileSharePicker = null;
        picker.Dispose(); RootPanes.Children.Remove(picker);
        mobileShareCompletion?.TrySetResult(); mobileShareCompletion = null;
        return true;
    }

    private static async Task<JsonNode?> ShareRequest(RemoteHost host, JsonObject request, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var connection = new RemoteConnection(host);
        try
        {
            await connection.Connect(timeout.Token);
            return await connection.Request(request, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new IOException("The computer did not respond."); }
    }
}
