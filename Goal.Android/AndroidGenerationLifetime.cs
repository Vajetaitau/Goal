using Android.App;
using Android.Content;
using Android.OS;
using Goal.Core;

namespace Goal.Android;

/// <summary>Protects the current process with a visible foreground service while a user-started batch runs.</summary>
public sealed class AndroidGenerationLifetime : IGenerationLifetime
{
    private readonly Context _context;
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly object _stateGate = new();
    private string? _runId;
    private Action<GenerationStopReason>? _requestStop;
    private TaskCompletionSource<bool>? _started;
    private TaskCompletionSource<bool>? _stopped;
    private string? _stoppingRunId;

    internal static AndroidGenerationLifetime? Current { get; private set; }

    public AndroidGenerationLifetime(Context context)
    {
        _context = context.ApplicationContext ?? context;
        Current = this;
    }

    public bool IsAppVisible => MainActivity.VisibleActivity is not null;

    public event EventHandler? VisibilityChanged
    {
        add => MainActivity.VisibilityChanged += value;
        remove => MainActivity.VisibilityChanged -= value;
    }

    public async Task StartAsync(Action<GenerationStopReason> requestStop)
    {
        ArgumentNullException.ThrowIfNull(requestStop);
        await _transitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateGate)
            {
                if (_runId is not null)
                    throw new InvalidOperationException("A generation job is already running.");
            }

            var activity = MainActivity.VisibleActivity;
            if (activity is null)
            {
                requestStop(GenerationStopReason.Interrupted);
                return;
            }
            var notificationsGranted = await activity.RequestGenerationNotificationsAsync().ConfigureAwait(false);
            // Permission dialogs can report their result just before OnResume is delivered.
            if (!await WaitForVisibleActivityAsync().ConfigureAwait(false))
            {
                requestStop(GenerationStopReason.Interrupted);
                return;
            }
            if (!notificationsGranted)
                throw new InvalidOperationException("Allow Goal notifications in Android settings so background generation can show its Stop control.");

            GenerationForegroundService.EnsureNotificationChannel(_context);
            using var manager = _context.GetSystemService(Context.NotificationService) as NotificationManager;
            if (manager is null || !manager.AreNotificationsEnabled())
                throw new InvalidOperationException("Enable Goal notifications in Android settings to continue background generation.");
            if (OperatingSystem.IsAndroidVersionAtLeast(26) &&
                manager.GetNotificationChannel(GenerationForegroundService.ChannelId)?.Importance == NotificationImportance.None)
                throw new InvalidOperationException("Enable the Quiz generation notification channel in Android settings, then try again.");

            if (!IsAppVisible)
            {
                requestStop(GenerationStopReason.Interrupted);
                return;
            }

            var runId = Guid.NewGuid().ToString("N");
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateGate)
            {
                _runId = runId;
                _requestStop = requestStop;
                _started = started;
            }

            using var intent = new Intent(_context, typeof(GenerationForegroundService));
            intent.PutExtra(GenerationForegroundService.RunIdExtra, runId);
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    _context.StartForegroundService(intent);
                else
                    _context.StartService(intent);

                await started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is Java.Lang.Exception or TimeoutException or InvalidOperationException)
            {
                lock (_stateGate)
                {
                    _runId = null;
                    _requestStop = null;
                    _started = null;
                }
                try { _context.StopService(intent); }
                catch (Java.Lang.Exception) { }
                if (!IsAppVisible)
                {
                    requestStop(GenerationStopReason.Interrupted);
                    return;
                }
                throw new InvalidOperationException("Android could not start background generation. Keep Goal open and try again. " +
                                                    "Your saved questions and pending chapters are retained.");
            }
        }
        catch (Java.Lang.Exception)
        {
            throw new InvalidOperationException("Android could not start background generation. Check Goal's notification settings and try again.");
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    private async Task<bool> WaitForVisibleActivityAsync()
    {
        if (IsAppVisible)
            return true;
        var resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnVisibilityChanged(object? sender, EventArgs args)
        {
            if (IsAppVisible)
                resumed.TrySetResult(true);
        }
        VisibilityChanged += OnVisibilityChanged;
        try
        {
            if (IsAppVisible)
                return true;
            return await resumed.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            VisibilityChanged -= OnVisibilityChanged;
        }
    }

    public async Task StopAsync()
    {
        await _transitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            TaskCompletionSource<bool> stopped;
            lock (_stateGate)
            {
                if (_runId is null)
                    return;
                _stoppingRunId = _runId;
                _runId = null;
                _requestStop = null;
                _started = null;
                stopped = _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            using var intent = new Intent(_context, typeof(GenerationForegroundService));
            if (_context.StopService(intent))
            {
                try
                {
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Stop was requested; the OS may delay the destruction callback under load.
                }
            }
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    internal bool IsCurrentRun(string? runId)
    {
        lock (_stateGate)
            return runId is not null && runId == _runId;
    }

    internal void ServiceStarted(string runId)
    {
        lock (_stateGate)
        {
            if (runId == _runId)
                _started?.TrySetResult(true);
        }
    }

    internal void ServiceFailed(string runId)
    {
        lock (_stateGate)
        {
            if (runId == _runId)
                _started?.TrySetException(new InvalidOperationException("Android could not start the generation service."));
        }
    }

    internal void RequestStop(string? runId, GenerationStopReason reason)
    {
        Action<GenerationStopReason>? callback;
        lock (_stateGate)
        {
            if (runId is null || runId != _runId)
                return;
            callback = _requestStop;
            _requestStop = null;
        }
        // A cancellation callback must not crash Android's notification/lifecycle dispatcher.
        try { callback?.Invoke(reason); }
        catch (ObjectDisposedException) { }
    }

    internal void ServiceDestroyed(string? runId)
    {
        lock (_stateGate)
        {
            if (runId == _stoppingRunId)
            {
                _stopped?.TrySetResult(true);
                _stopped = null;
                _stoppingRunId = null;
            }
        }
        RequestStop(runId, GenerationStopReason.Interrupted);
        lock (_stateGate)
        {
            if (runId is not null && runId == _runId)
            {
                _started?.TrySetException(new InvalidOperationException("Android stopped the generation service."));
                _runId = null;
                _started = null;
            }
        }
    }
}
