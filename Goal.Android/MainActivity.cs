using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace Goal.Android;

[Activity(
    Label = "Goal",
    Theme = "@style/MyTheme.NoActionBar",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private const int NotificationPermissionRequest = 7304;
    private static readonly object VisibilityGate = new();
    private static WeakReference<MainActivity>? _visibleActivity;
    private TaskCompletionSource<bool>? _notificationPermission;

    internal static event EventHandler? VisibilityChanged;

    internal static MainActivity? VisibleActivity
    {
        get
        {
            lock (VisibilityGate)
                return _visibleActivity is not null && _visibleActivity.TryGetTarget(out var activity) ? activity : null;
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        lock (VisibilityGate)
            _visibleActivity = new WeakReference<MainActivity>(this);
        VisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPause()
    {
        MarkHidden();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        MarkHidden();
        _notificationPermission?.TrySetResult(false);
        _notificationPermission = null;
        base.OnDestroy();
    }

    private void MarkHidden()
    {
        var changed = false;
        lock (VisibilityGate)
        {
            if (_visibleActivity is not null && _visibleActivity.TryGetTarget(out var activity) && ReferenceEquals(activity, this))
            {
                _visibleActivity = null;
                changed = true;
            }
        }
        if (changed)
            VisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    internal Task<bool> RequestGenerationNotificationsAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return Task.FromResult(true);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                completion.TrySetResult(true);
                return;
            }
            if (IsFinishing || IsDestroyed)
            {
                completion.TrySetResult(false);
                return;
            }
            if (CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) == Permission.Granted)
            {
                completion.TrySetResult(true);
                return;
            }
            if (_notificationPermission is not null)
            {
                completion.TrySetResult(false);
                return;
            }

            _notificationPermission = completion;
            try
            {
                RequestPermissions([global::Android.Manifest.Permission.PostNotifications], NotificationPermissionRequest);
            }
            catch (Java.Lang.Exception)
            {
                _notificationPermission = null;
                completion.TrySetResult(false);
            }
        });
        return completion.Task;
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != NotificationPermissionRequest)
            return;

        var completion = _notificationPermission;
        _notificationPermission = null;
        completion?.TrySetResult(grantResults.Length > 0 && grantResults[0] == Permission.Granted);
    }
}
