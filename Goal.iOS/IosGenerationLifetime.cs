using Foundation;
using Goal.Core;
using UIKit;

namespace Goal.iOS;

/// <summary>
/// iOS generation runs only while the app is active. The shared coordinator persists its
/// checkpoint, cancels an interrupted attempt, and resumes when the app is visible again.
/// No background execution mode, silent audio, or indefinite background task is requested.
/// </summary>
public sealed class IosGenerationLifetime : IGenerationLifetime, IDisposable
{
    private readonly object _gate = new();
    private readonly List<NSObject> _observers = [];
    private Action<GenerationStopReason>? _requestStop;
    private bool _visible;
    private bool _running;
    private bool _disposed;

    public IosGenerationLifetime()
    {
        _visible = UIApplication.SharedApplication.ApplicationState == UIApplicationState.Active;
        var notifications = NSNotificationCenter.DefaultCenter;
        _observers.Add(notifications.AddObserver(UIApplication.DidBecomeActiveNotification, _ => SetVisible(true)));
        _observers.Add(notifications.AddObserver(UIApplication.WillResignActiveNotification, _ => SetVisible(false)));
        _observers.Add(notifications.AddObserver(UIApplication.DidEnterBackgroundNotification, _ => SetVisible(false)));
        // Avalonia 12 uses UIKit scenes. Observe both scene and application notifications.
        _observers.Add(notifications.AddObserver(UIScene.DidActivateNotification, _ => SetVisible(true)));
        _observers.Add(notifications.AddObserver(UIScene.WillDeactivateNotification, _ => SetVisible(false)));
        _observers.Add(notifications.AddObserver(UIScene.DidEnterBackgroundNotification, _ => SetVisible(false)));
    }

    public bool IsAppVisible { get { lock (_gate) return _visible && !_disposed; } }
    public event EventHandler? VisibilityChanged;

    public Task StartAsync(Action<GenerationStopReason> requestStop)
    {
        ArgumentNullException.ThrowIfNull(requestStop);
        return OnMainThreadAsync(() =>
        {
            bool visible;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _requestStop = requestStop;
                _running = true;
                visible = _visible;
            }
            UIApplication.SharedApplication.IdleTimerDisabled = visible;
            if (!visible) requestStop(GenerationStopReason.Interrupted);
        });
    }

    public Task StopAsync() => OnMainThreadAsync(() =>
    {
        lock (_gate)
        {
            _requestStop = null;
            _running = false;
        }
        UIApplication.SharedApplication.IdleTimerDisabled = false;
    });

    private void SetVisible(bool visible)
    {
        Action<GenerationStopReason>? interrupted = null;
        lock (_gate)
        {
            if (_disposed || _visible == visible) return;
            _visible = visible;
            if (!visible && _running) interrupted = _requestStop;
        }
        if (!visible) UIApplication.SharedApplication.IdleTimerDisabled = false;
        VisibilityChanged?.Invoke(this, EventArgs.Empty);
        interrupted?.Invoke(GenerationStopReason.Interrupted);
    }

    private static Task OnMainThreadAsync(Action action)
    {
        if (NSThread.IsMain)
        {
            action();
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try { action(); completion.TrySetResult(); }
            catch (Exception exception) { completion.TrySetException(exception); }
        });
        return completion.Task;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _requestStop = null;
            _running = false;
            _visible = false;
        }
        foreach (var observer in _observers)
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(observer);
            observer.Dispose();
        }
        _observers.Clear();
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() => UIApplication.SharedApplication.IdleTimerDisabled = false);
    }
}
