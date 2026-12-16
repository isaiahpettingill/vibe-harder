using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia;
using Avalonia.Android;

namespace CodexManager.Android;

[Activity(Label = "Vibe Harder", MainLauncher = true, Exported = true, Theme = "@style/VibeHarderTheme",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize, LaunchMode = LaunchMode.SingleTop)]
[IntentFilter([global::Android.Content.Intent.ActionSend, global::Android.Content.Intent.ActionSendMultiple],
    Categories = [global::Android.Content.Intent.CategoryDefault], DataMimeType = "*/*")]
public sealed partial class MainActivity : AvaloniaMainActivity, global::Android.Views.ViewTreeObserver.IOnGlobalLayoutListener
{
    private bool resumePending;
    private BiometricAppLock? appLock;
    private AndroidSpeech? speech;
    private AndroidTerminalKeyboard? terminalKeyboard;
    private AndroidPermissionNotifications? notifications;
    private AndroidUnifiedPush? push;
    private TaskCompletionSource<bool>? pushPermission;
    private global::Android.Content.Intent? pendingPush;
    private const int PushPermissionRequest = 9304;
    private global::Android.Net.ConnectivityManager? connectivity;
    private NetworkObserver? networkObserver;
    private sealed class NetworkObserver(MainActivity owner) : global::Android.Net.ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(global::Android.Net.Network network) => owner.RunOnUiThread(() =>
        {
            owner.resumePending = true;
            if (owner.HasWindowFocus) owner.ResumeConnection();
        });
    }
    private void ResumeConnection()
    {
        if (!resumePending || appLock?.Locked == true || Content is not MainView view) return;
        resumePending = false; view.ResumeRemotePresentation();
    }
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        terminalKeyboard = new AndroidTerminalKeyboard(this);
        MobileTerminalKeyboard.Current = terminalKeyboard;
        notifications = new AndroidPermissionNotifications(this);
        PermissionNotifications.Mobile = notifications.Show;
        PermissionNotifications.MobileDismiss = notifications.Dismiss;
        push = AndroidUnifiedPush.For(this);
        push.Activity = this;
        push.RequestPermission = () =>
        {
            pushPermission = new(TaskCreationOptions.RunContinuationsAsynchronously);
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], PushPermissionRequest);
            return pushPermission.Task;
        };
        MobilePush.Current = push;
        // Re-register on every start so the computers always hold the current endpoints.
        push.Refresh();
        if (!QueueShare(Intent)) pendingPush = Intent;
        appLock = new BiometricAppLock(this);
        SpeechInput.Current = speech = new AndroidSpeech(this);
        MobileAppSecurity.Current = appLock;
        Window?.DecorView.ViewTreeObserver?.AddOnGlobalLayoutListener(this);
        connectivity = GetSystemService(ConnectivityService) as global::Android.Net.ConnectivityManager;
        networkObserver = new NetworkObserver(this);
        connectivity?.RegisterDefaultNetworkCallback(networkObserver);
    }
    public void OnGlobalLayout() => UpdateInsets();
    private void UpdateInsets()
    {
        if (Content is not MainView view || Window?.DecorView is not { } decor) return;
        if (HasWindowFocus) ResumeConnection();
        var insets = global::AndroidX.Core.View.ViewCompat.GetRootWindowInsets(decor);
        var content = decor.FindViewById<global::Android.Views.View>(global::Android.Resource.Id.Content);
        if (insets is null || content is null || content.Height == 0) return;
        var density = Resources?.DisplayMetrics?.Density ?? 1;
        var bars = insets.GetInsets(global::AndroidX.Core.View.WindowInsetsCompat.Type.SystemBars() | global::AndroidX.Core.View.WindowInsetsCompat.Type.DisplayCutout());
        if (bars is null) return;
        var keyboardVisible = insets.IsVisible(global::AndroidX.Core.View.WindowInsetsCompat.Type.Ime());
        using var visible = new global::Android.Graphics.Rect();
        decor.GetWindowVisibleDisplayFrame(visible);
        var location = new int[2]; content.GetLocationOnScreen(location);
        // Android may already resize the content above the IME. Reserve only
        // the portion still covering our viewport, never a cached IME height.
        var occlusion = keyboardVisible ? Math.Max(0, location[1] + content.Height - visible.Bottom) / density : 0;
        view.UpdateNativeMobileInsets(new Thickness(bars.Left / density, bars.Top / density, bars.Right / density, keyboardVisible ? 0 : bars.Bottom / density), occlusion);
    }
    internal void OnAppUnlocked() { resumePending = true; UpdateInsets(); ResumeConnection(); if (!IsShare(Intent)) notifications?.Activate(Intent); OpenPushedChat(); DeliverShare(); }
    // A tapped push notification names its computer and chat; open them once the app is unlocked.
    private void OpenPushedChat()
    {
        if (appLock?.Locked == true || pendingPush?.GetStringExtra("pushHost") is not { } host || Content is not MainView view) return;
        var chat = pendingPush.GetStringExtra("pushChat");
        pendingPush.RemoveExtra("pushHost"); pendingPush = null;
        view.OpenPushedChat(host, chat);
    }
    protected override void OnNewIntent(global::Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent); Intent = intent;
        if (QueueShare(intent)) { DeliverShare(); return; }
        if (appLock?.Locked != true) notifications?.Activate(intent);
        pendingPush = intent; OpenPushedChat();
    }
    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == AndroidPermissionNotifications.PermissionRequest) notifications?.PermissionResult();
        if (requestCode == PushPermissionRequest) pushPermission?.TrySetResult(grantResults.Length > 0 && grantResults[0] == Permission.Granted);
    }
    protected override void OnPause() { appLock?.Pause(); (Content as MainView)?.SuspendRemotePresentation(); base.OnPause(); }
    protected override void OnStop() { appLock?.Stop(); base.OnStop(); }
    protected override void OnResume() { base.OnResume(); resumePending = true; appLock?.Resume(); UpdateInsets(); ResumeConnection(); OpenPushedChat(); DeliverShare(); }
    protected override void OnActivityResult(int requestCode, Result resultCode, global::Android.Content.Intent? data)
    {
        if (requestCode == BiometricAppLock.CredentialRequest) appLock?.CredentialResult(resultCode);
        else if (requestCode == AndroidSpeech.Request) speech?.Result(resultCode, data);
        else if (requestCode == AndroidUnifiedPush.LinkRequest) push?.LinkResult(resultCode, data);
        else base.OnActivityResult(requestCode, resultCode, data);
    }
    public override void OnBackPressed()
    {
        if (appLock?.Locked == true) MoveTaskToBack(true);
        else if ((Content as MainView)?.DismissMobileShare() != true) base.OnBackPressed();
    }
    public override void OnWindowFocusChanged(bool hasFocus) { base.OnWindowFocusChanged(hasFocus); if (hasFocus) { ResumeConnection(); DeliverShare(); } }
    protected override void OnDestroy()
    {
        shareLifetime.Cancel(); pendingShare?.Dispose(); pendingShare = null;
        appLock?.Dispose();
        terminalKeyboard?.Dispose();
        notifications?.Dispose();
        if (push is not null) { push.Activity = null; push.RequestPermission = null; }
        if (networkObserver is not null) connectivity?.UnregisterNetworkCallback(networkObserver);
        networkObserver?.Dispose(); networkObserver = null;
        Window?.DecorView.ViewTreeObserver?.RemoveOnGlobalLayoutListener(this); (Content as MainView)?.DisposeMobile(); base.OnDestroy();
    }
}
