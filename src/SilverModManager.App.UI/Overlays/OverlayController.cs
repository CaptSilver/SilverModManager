using Avalonia.Threading;
using ReactiveUI;

namespace SilverModManager.App.UI.Overlays;

/// <inheritdoc />
public class OverlayController : ReactiveObject, IOverlayController
{
    private readonly object _lockObject = new();
    private readonly Action<Action> _dispatchToUi;
    private readonly Queue<IOverlayViewModel> _queue = new();
    private IOverlayViewModel? _currentOverlay;

    public IOverlayViewModel? CurrentOverlay
    {
        get
        {
            lock (_lockObject) return _currentOverlay;
        }
        set
        {
            lock (_lockObject) _currentOverlay = value;
        }
    }

    public OverlayController() : this(static action =>
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    })
    {
    }

    internal OverlayController(Action<Action> dispatchToUi)
    {
        _dispatchToUi = dispatchToUi;
    }

    public void Enqueue(IOverlayViewModel overlayViewModel)
    {
        bool changed;
        lock (_lockObject)
        {
            overlayViewModel.Controller = this;
            _queue.Enqueue(overlayViewModel);
            changed = ProcessNextLocked();
        }

        if (changed) NotifyCurrentOverlayChanged();
    }

    public async Task<TResult?> EnqueueAndWait<TResult>(IOverlayViewModel<TResult> overlayViewModel)
    {
        Enqueue(overlayViewModel);
        await overlayViewModel.CompletionTask;
        return overlayViewModel.Result;
    }

    private bool ProcessNextLocked()
    {
        if (_currentOverlay != null || _queue.Count == 0)
            return false;

        _currentOverlay = _queue.Dequeue();
        _currentOverlay.Status = Status.Visible;
        return true;
    }

    private void NotifyCurrentOverlayChanged()
    {
        _dispatchToUi(() => this.RaisePropertyChanged(nameof(CurrentOverlay)));
    }

    public void Remove(IOverlayViewModel model)
    {
        var changed = false;
        lock (_lockObject)
        {
            if (_currentOverlay == model)
            {
                var oldOverlay = _currentOverlay;
                oldOverlay.Status = Status.Closed;
                _currentOverlay = null;
                changed = true;
                ProcessNextLocked();
            }
            else
            {
                var items = _queue.ToArray();
                _queue.Clear();
                foreach (var item in items)
                {
                    if (item == model)
                        continue;
                    _queue.Enqueue(item);
                }
            }
        }

        if (changed) NotifyCurrentOverlayChanged();
    }
}
