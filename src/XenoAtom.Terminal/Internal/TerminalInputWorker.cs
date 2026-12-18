// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Terminal.Internal;

internal sealed class TerminalInputWorker
{
    private Task? _task;
    private CancellationTokenSource? _cancellation;
    private Task _ready = Task.CompletedTask;

    public Lock Sync { get; } = new();
    public Task Ready => Volatile.Read(ref _ready);

    public bool IsRunning
    {
        get
        {
            lock (Sync)
            {
                return _task is not null && _cancellation?.IsCancellationRequested == false;
            }
        }
    }

    public void Start(Action<bool> configure, Action<CancellationToken, TaskCompletionSource> inputLoop, Action cleanup)
    {
        while (true)
        {
            Task stopping;
            lock (Sync)
            {
                if (_task is null)
                {
                    configure(false);
                    var cancellation = new CancellationTokenSource();
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _cancellation = cancellation;
                    Volatile.Write(ref _ready, ready.Task);
                    _task = Task.Run(() => Run(inputLoop, cleanup, cancellation, ready));
                    return;
                }

                if (_cancellation?.IsCancellationRequested == false)
                {
                    configure(true);
                    return;
                }

                stopping = _task;
            }

            // A canceled StopAsync wait can return before the worker restores
            // terminal modes. Start must wait for that cleanup before restarting.
            try
            {
                stopping.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (stopping.IsCanceled)
            {
                // A canceled worker has already finished its cleanup.
            }
            finally
            {
                ReleaseCompletedTask(stopping);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken, Action? whenIdle = null)
    {
        Task? task;
        lock (Sync)
        {
            task = _task;
            if (task is null)
            {
                whenIdle?.Invoke();
                return;
            }

            _cancellation?.Cancel();
        }

        var observed = false;
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            observed = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Canceling the wait does not transfer cleanup or fault observation.
        }
        catch (OperationCanceledException) when (task.IsCanceled)
        {
            observed = true;
        }
        catch
        {
            observed = true;
            throw;
        }
        finally
        {
            if (observed)
            {
                ReleaseCompletedTask(task);
            }
        }
    }

    private void ReleaseCompletedTask(Task task)
    {
        lock (Sync)
        {
            if (ReferenceEquals(_task, task) && task.IsCompleted)
            {
                // Keep a completed worker until its outcome has been observed
                // by Start or Stop, including exceptions raised during cleanup.
                _task = null;
            }
        }
    }

    private void Run(Action<CancellationToken, TaskCompletionSource> inputLoop, Action cleanup,
        CancellationTokenSource cancellation, TaskCompletionSource ready)
    {
        try
        {
            inputLoop(cancellation.Token, ready);
        }
        finally
        {
            lock (Sync)
            {
                ready.TrySetCanceled();
                try
                {
                    cleanup();
                }
                finally
                {
                    _cancellation = null;
                    cancellation.Dispose();
                }
            }
        }
    }
}