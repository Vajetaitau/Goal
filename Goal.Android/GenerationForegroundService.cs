using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Goal.Core;

namespace Goal.Android;

[Service(
    Name = "com.vajetaitau.goal.GenerationForegroundService",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class GenerationForegroundService : Service
{
    internal const string ChannelId = "goal_quiz_generation";
    internal const string RunIdExtra = "goal_generation_run";
    private const int NotificationId = 7305;
    private string? _runId;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var runId = intent?.GetStringExtra(RunIdExtra);
        var lifetime = AndroidGenerationLifetime.Current;
        if (runId is null || lifetime?.IsCurrentRun(runId) != true)
        {
            // Never recreate work after a process kill, reboot, or stale notification.
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        _runId = runId;
        try
        {
            EnsureNotificationChannel(this);
            using var notification = BuildNotification(runId);
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            else
                StartForeground(NotificationId, notification);
            lifetime.ServiceStarted(runId);
        }
        catch (Java.Lang.Exception)
        {
            lifetime.ServiceFailed(runId);
            StopImmediately();
        }
        return StartCommandResult.NotSticky;
    }

    [SupportedOSPlatform("android35.0")]
    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        // Android gives only a few seconds to stop when the dataSync budget expires.
        StopImmediately();
        AndroidGenerationLifetime.Current?.RequestStop(_runId, GenerationStopReason.PlatformLimit);
    }

    public override void OnDestroy()
    {
        StopForeground(StopForegroundFlags.Remove);
        AndroidGenerationLifetime.Current?.ServiceDestroyed(_runId);
        base.OnDestroy();
    }

    private void StopImmediately()
    {
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    internal static void EnsureNotificationChannel(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return;
        using var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
        using var channel = new NotificationChannel(ChannelId, "Quiz generation", NotificationImportance.Low)
        {
            Description = "Shows when Goal is generating questions and lets you stop the job."
        };
        manager?.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(string runId)
    {
        using var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        using var openPendingIntent = PendingIntent.GetActivity(this, 0, openIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        using var stopIntent = new Intent(this, typeof(GenerationStopReceiver));
        stopIntent.PutExtra(RunIdExtra, runId);
        using var stopPendingIntent = PendingIntent.GetBroadcast(this, 1, stopIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        using var stopIcon = Icon.CreateWithResource(this, global::Android.Resource.Drawable.IcMediaPause);
        using var stopAction = new Notification.Action.Builder(stopIcon, "Stop", stopPendingIntent).Build();

        using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        builder.SetSmallIcon(Resource.Drawable.ic_stat_goal)
            .SetContentTitle("Generating quiz questions")
            .SetContentText("Play saved questions while Goal generates more. Tap to return.")
            .SetContentIntent(openPendingIntent)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(false)
            .SetCategory(Notification.CategoryProgress)
            .SetVisibility(NotificationVisibility.Private)
            .SetProgress(0, 0, true)
            .AddAction(stopAction);
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            builder.SetPriority((int)NotificationPriority.Low);
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            builder.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate);
        return builder.Build();
    }
}

[BroadcastReceiver(Name = "com.vajetaitau.goal.GenerationStopReceiver", Exported = false)]
public sealed class GenerationStopReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        var runId = intent?.GetStringExtra(GenerationForegroundService.RunIdExtra);
        var lifetime = AndroidGenerationLifetime.Current;
        if (context is null || lifetime?.IsCurrentRun(runId) != true)
            return;

        lifetime.RequestStop(runId, GenerationStopReason.UserRequested);
        using var service = new Intent(context, typeof(GenerationForegroundService));
        context.StopService(service);
    }
}
