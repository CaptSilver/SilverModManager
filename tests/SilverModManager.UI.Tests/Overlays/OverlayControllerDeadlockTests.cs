using System.Collections.Concurrent;
using FluentAssertions;
using SilverModManager.App.UI.Overlays;

namespace SilverModManager.UI.Tests.Overlays;

/// <summary>
/// Off-UI callers (CLI API-key and secret prompts) enqueue overlays while the UI thread can enqueue or remove
/// overlays of its own; <see cref="OverlayController"/> must never hold its lock across UI dispatch.
/// </summary>
public class OverlayControllerDeadlockTests
{
    [Fact]
    public async Task EnqueueFromWorkerWhileUiThreadCallsEnqueue_DoesNotDeadlock()
    {
        using var uiQueue = new BlockingCollection<Action>();
        var workerEnteredDispatch = new ManualResetEventSlim(false);
        var dispatchTimedOut = false;
        var uiThreadId = -1;

        void BlockingUiDispatch(Action action)
        {
            if (Environment.CurrentManagedThreadId == uiThreadId)
            {
                action();
                return;
            }

            using var completed = new ManualResetEventSlim(false);
            uiQueue.Add(() =>
            {
                action();
                completed.Set();
            });
            workerEnteredDispatch.Set();

            // A real Dispatcher.UIThread.Invoke blocks forever here on deadlock; bound it so RED fails fast.
            if (!completed.Wait(TimeSpan.FromSeconds(2)))
                dispatchTimedOut = true;
        }

        var controller = new OverlayController(BlockingUiDispatch);
        var workerOverlay = new TestOverlayViewModel();
        var uiOverlay = new TestOverlayViewModel();
        var notifications = 0;
        controller.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(OverlayController.CurrentOverlay))
                Interlocked.Increment(ref notifications);
        };

        var uiTask = Task.Factory.StartNew(() =>
        {
            uiThreadId = Environment.CurrentManagedThreadId;
            workerEnteredDispatch.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("worker should reach UI dispatch");

            // While the worker is waiting on the UI thread, the UI thread calls Enqueue of its own.
            controller.Enqueue(uiOverlay);

            // Now pump queued UI callbacks so the worker's dispatch can finish.
            while (uiQueue.TryTake(out var callback))
                callback();
        }, TaskCreationOptions.LongRunning);

        var workerTask = Task.Run(() => controller.Enqueue(workerOverlay));

        await Task.WhenAll(workerTask, uiTask).WaitAsync(TimeSpan.FromSeconds(5));

        dispatchTimedOut.Should().BeFalse("holding the lock across UI dispatch deadlocks against a UI-thread Enqueue");
        controller.CurrentOverlay.Should().BeSameAs(workerOverlay);
        notifications.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task RemoveFromWorkerWhileUiThreadCallsEnqueue_DoesNotDeadlock()
    {
        using var uiQueue = new BlockingCollection<Action>();
        var workerEnteredDispatch = new ManualResetEventSlim(false);
        var dispatchTimedOut = false;
        var uiThreadId = -1;
        var interceptDispatch = false;

        void BlockingUiDispatch(Action action)
        {
            if (!interceptDispatch || Environment.CurrentManagedThreadId == uiThreadId)
            {
                action();
                return;
            }

            using var completed = new ManualResetEventSlim(false);
            uiQueue.Add(() =>
            {
                action();
                completed.Set();
            });
            workerEnteredDispatch.Set();

            if (!completed.Wait(TimeSpan.FromSeconds(2)))
                dispatchTimedOut = true;
        }

        var controller = new OverlayController(BlockingUiDispatch);
        var initialOverlay = new TestOverlayViewModel();
        var uiOverlay = new TestOverlayViewModel();
        controller.Enqueue(initialOverlay);
        interceptDispatch = true;

        var uiTask = Task.Factory.StartNew(() =>
        {
            uiThreadId = Environment.CurrentManagedThreadId;
            workerEnteredDispatch.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("worker should reach UI dispatch");

            controller.Enqueue(uiOverlay);

            while (uiQueue.TryTake(out var callback))
                callback();
        }, TaskCreationOptions.LongRunning);

        var workerTask = Task.Run(() => controller.Remove(initialOverlay));

        await Task.WhenAll(workerTask, uiTask).WaitAsync(TimeSpan.FromSeconds(5));

        dispatchTimedOut.Should().BeFalse("holding the lock across UI dispatch in Remove deadlocks against a UI-thread Enqueue");
        controller.CurrentOverlay.Should().BeSameAs(uiOverlay);
    }

    private sealed class TestOverlayViewModel : AOverlayViewModel<IOverlayViewModel>;
}
