// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Terminal.Internal;

namespace XenoAtom.Terminal.Tests;

[TestClass]
public sealed class TerminalInputWorkerTests
{
    [TestMethod]
    public async Task FaultedWorkerRemainsObservableAfterCleanup()
    {
        var worker = new TerminalInputWorker();
        var failure = new InvalidOperationException("Input failed.");
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Start(_ => { }, (_, ready) =>
        {
            ready.TrySetResult();
            throw failure;
        }, () => cleaned.TrySetResult());
        await cleaned.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsFalse(worker.IsRunning);
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await worker.StopAsync(CancellationToken.None));
        Assert.AreSame(failure, exception);

        worker.Start(_ => { }, (token, ready) =>
        {
            ready.TrySetResult();
            token.WaitHandle.WaitOne();
        }, () => { });
        await worker.Ready.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(worker.IsRunning);
        await worker.StopAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task CanceledStopDoesNotDiscardCleanupFault()
    {
        var worker = new TerminalInputWorker();
        var failure = new InvalidOperationException("Cleanup failed.");
        using var release = new ManualResetEventSlim();
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Start(_ => { }, (token, ready) =>
        {
            ready.TrySetResult();
            token.WaitHandle.WaitOne();
            Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(3)));
        }, () =>
        {
            cleaned.TrySetResult();
            throw failure;
        });
        await worker.Ready.WaitAsync(TimeSpan.FromSeconds(3));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await worker.StopAsync(canceled.Token);
        }
        finally
        {
            release.Set();
        }
        await cleaned.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await worker.StopAsync(CancellationToken.None));
        Assert.AreSame(failure, exception);
    }

    [TestMethod]
    public async Task StartAfterCanceledStopWaitsForPreviousCleanup()
    {
        var worker = new TerminalInputWorker();
        using var releaseFirst = new ManualResetEventSlim();
        using var firstStopping = new ManualResetEventSlim();
        var cleanupCount = 0;
        worker.Start(_ => { }, (token, ready) =>
        {
            ready.TrySetResult();
            token.WaitHandle.WaitOne();
            firstStopping.Set();
            Assert.IsTrue(releaseFirst.Wait(TimeSpan.FromSeconds(3)));
        }, () => cleanupCount++);
        await worker.Ready.WaitAsync(TimeSpan.FromSeconds(3));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await worker.StopAsync(canceled.Token);
        Assert.IsTrue(firstStopping.Wait(TimeSpan.FromSeconds(3)));
        Assert.IsFalse(worker.IsRunning);

        var restarting = Task.Run(() => worker.Start(running =>
        {
            Assert.IsFalse(running);
            Assert.AreEqual(1, cleanupCount);
        }, (token, ready) =>
        {
            ready.TrySetResult();
            token.WaitHandle.WaitOne();
        }, () => cleanupCount++));
        try
        {
            Assert.AreNotSame(restarting, await Task.WhenAny(restarting, Task.Delay(100)));
        }
        finally
        {
            releaseFirst.Set();
        }
        await restarting.WaitAsync(TimeSpan.FromSeconds(3));
        await worker.Ready.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(worker.IsRunning);
        await worker.StopAsync(CancellationToken.None);
        Assert.AreEqual(2, cleanupCount);
        Assert.IsFalse(worker.IsRunning);
    }
}