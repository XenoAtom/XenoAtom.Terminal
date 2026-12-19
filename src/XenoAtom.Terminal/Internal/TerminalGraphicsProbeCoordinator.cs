// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Ansi;
using XenoAtom.Ansi.Tokens;

namespace XenoAtom.Terminal.Internal;

internal sealed class TerminalGraphicsProbeCoordinator
{
    private readonly object _sync = new();
    private PixelReports _pixelReports;
    private int _pixelGeometryVersion;
    private TerminalSize? _observedGeometrySize;
    private bool _awaitingResizedGeometry;
    private bool _awaitingLateDa1;
    private bool _inputEnded;
    private long _inputGeneration;
    private IReadOnlyList<int>? _lastDeviceFeatureCodes;

    public AnsiKittyGraphicsReply? LastKittyReply { get; private set; }

    public TerminalPixelMetrics? LastPixelMetrics { get; private set; }
    public int PixelGeometryVersion => Volatile.Read(ref _pixelGeometryVersion);

    public bool AwaitingResizedGeometry
    {
        get
        {
            lock (_sync)
            {
                return _awaitingResizedGeometry;
            }
        }
    }

    public void ObservePixelGeometrySize(TerminalSize size)
    {
        lock (_sync)
        {
            if (_observedGeometrySize == size)
            {
                return;
            }

            var previous = _observedGeometrySize;
            _observedGeometrySize = size;
            if (previous is null)
            {
                return;
            }

            // Some terminal hosts temporarily answer XTWINOPS with the old grid.
            // Expect the resized grid unless prior reports established that the
            // terminal's VT grid differs from the backend's grid.
            if (LastPixelMetrics is not { } pixels ||
                new TerminalSize(pixels.Columns, pixels.Rows) == previous)
            {
                _awaitingResizedGeometry = true;
            }

            // The caller can observe a size change before the input loop publishes
            // its resize event. Count that change only once.
            Interlocked.Increment(ref _pixelGeometryVersion);
            _pixelReports = default;
            LastPixelMetrics = null;
            if (_supportRequest is { RequestsPixels: true } request)
            {
                request.GeometryInvalidated = true;
                request.Result = request.Result with { PixelMetrics = null };
            }
        }
    }

    private SupportRequest? _supportRequest;
    private static int s_nextImageId;

    public long InputGeneration
    {
        get
        {
            lock (_sync)
            {
                return _inputGeneration;
            }
        }
    }

    /// <summary>
    /// Gets whether a probe batch was sent and its DA1 fence has not arrived yet.
    /// </summary>
    public bool IsAwaitingReplies
    {
        get
        {
            lock (_sync)
            {
                return _supportRequest is { FenceReceived: false };
            }
        }
    }

    public bool IsCurrentInput(long generation)
    {
        lock (_sync)
        {
            return !_inputEnded && _inputGeneration == generation;
        }
    }

    public void BeginInput()
    {
        lock (_sync)
        {
            _inputGeneration++;
            _inputEnded = false;
        }
    }

    public void EndInput()
    {
        lock (_sync)
        {
            _inputEnded = true;
            if (_supportRequest is { } request)
            {
                request.InputEnded = true;
                request.Replies.TrySetResult(null);
            }
        }
    }

    public Task? GetConflictingRequest(TerminalProbeKind kind)
    {
        lock (_sync)
        {
            return _supportRequest is { } active && (active.InputEnded || !active.Covers(kind))
                ? active.Released.Task
                : null;
        }
    }

    public ValueTask<TerminalGraphicsProbeResult?> QuerySupportAsync(
        ITerminalGraphicsProbeBackend backend, TimeSpan timeout, CancellationToken cancellationToken,
        TerminalProbeKind kind = TerminalProbeKind.Full, Func<TerminalGraphicsProbeResult, TerminalGraphicsProbeResult>? publish = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        SupportRequest request;
        lock (_sync)
        {
            if (_supportRequest is { } active)
            {
                if (active.InputEnded)
                {
                    return ValueTask.FromResult<TerminalGraphicsProbeResult?>(null);
                }
                if (!active.Covers(kind))
                {
                    throw new InvalidOperationException("An incompatible graphics support query is already active.");
                }

                // Every caller owns only its wait. The batch is bounded by its
                // own deadline and is completed when the input loop stops.
                return WaitForSharedBatchAsync(active.Completion.Task, timeout, cancellationToken);
            }

            if (_inputEnded || _awaitingLateDa1)
            {
                // DA1 is untagged. Do not let a reply to the expired batch fence a new one.
                return ValueTask.FromResult<TerminalGraphicsProbeResult?>(null);
            }

            var imageId = kind == TerminalProbeKind.Full
                ? 0x40000000 | (Interlocked.Add(ref s_nextImageId, 8) & 0x3FFFFFF8)
                : 0;
            request = new SupportRequest(imageId, kind);
            if (request.RequestsPixels)
            {
                _pixelReports = default;
            }
            _supportRequest = request;
        }

        // The synchronous portion sends while the caller owns the output lock.
        // Completion and publication are owned by the batch, not an individual waiter.
        _ = RunBatchAsync(backend, request, timeout, publish);
        return new ValueTask<TerminalGraphicsProbeResult?>(request.Completion.Task.WaitAsync(cancellationToken));
    }

    private static async ValueTask<TerminalGraphicsProbeResult?> WaitForSharedBatchAsync(
        Task<TerminalGraphicsProbeResult?> completion, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await completion.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private async Task RunBatchAsync(ITerminalGraphicsProbeBackend backend, SupportRequest request,
        TimeSpan timeout, Func<TerminalGraphicsProbeResult, TerminalGraphicsProbeResult>? publish)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var deliveryAttempted = false;
        TerminalGraphicsProbeResult? result = null;
        Exception? error = null;
        try
        {
            const string synchronizedOutputQuery = "\x1b[?2026$p";
            const string pixelQuery = "\x1b[14t\x1b[16t\x1b[18t";
            var sequence = request.Kind switch
            {
                TerminalProbeKind.SynchronizedOutput => synchronizedOutputQuery + "\x1b[c",
                TerminalProbeKind.PixelMetrics => pixelQuery + "\x1b[c",
                _ => FormattableString.Invariant($"\x1b_Gi={request.ImageId},s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\") +
                    KittyFeatureQueries.Build(request.ImageId) +
                    $"{synchronizedOutputQuery}{pixelQuery}\x1b[>q\x1b[c",
            };
            lock (_sync)
            {
                if (_inputEnded || request.InputEnded)
                {
                    return;
                }
            }

            var writeResult = backend.WriteGraphicsProbe(sequence);
            deliveryAttempted = writeResult != TerminalProbeWriteResult.NotSent;
            if (writeResult != TerminalProbeWriteResult.Sent)
            {
                return;
            }

            try
            {
                var remaining = timeout == Timeout.InfiniteTimeSpan
                    ? timeout : TimeSpan.FromTicks(Math.Max(0, (timeout - System.Diagnostics.Stopwatch.GetElapsedTime(started)).Ticks));
                result = await request.Replies.Task.WaitAsync(remaining).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                lock (_sync)
                {
                    result = request.Replies.Task.IsCompletedSuccessfully
                        ? request.Replies.Task.Result
                        : KittyFeatureQueries.ApplyLegacyIdentity(request.Result);
                }
            }

            // Publish exactly once, before releasing the batch or notifying any waiter.
            if (result is { } reply)
            {
                lock (_sync)
                {
                    if (request.GeometryInvalidated)
                    {
                        reply = reply with { PixelMetrics = null };
                        result = reply;
                    }
                    else if (reply.PixelMetrics is not null)
                    {
                        _awaitingResizedGeometry = false;
                    }
                }
                result = publish is null ? reply : publish(reply);
            }
        }
        catch (Exception exception)
        {
            error = exception;
        }
        finally
        {
            lock (_sync)
            {
                _awaitingLateDa1 |= deliveryAttempted && !request.FenceReceived;
                _supportRequest = null;
                if (error is null)
                {
                    request.Completion.TrySetResult(result);
                }
                else
                {
                    request.Completion.TrySetException(error);
                    // All waiters may already have canceled; observers still receive the original fault.
                    _ = request.Completion.Task.Exception;
                }
                request.Released.TrySetResult();
            }
        }
    }

    private sealed class SupportRequest(int imageId, TerminalProbeKind kind)
    {
        public int ImageId { get; } = imageId;
        public TerminalProbeKind Kind { get; } = kind;
        public bool RequestsPixels => Kind is TerminalProbeKind.Full or TerminalProbeKind.PixelMetrics;
        public TaskCompletionSource<TerminalGraphicsProbeResult?> Replies { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TerminalGraphicsProbeResult?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Covers(TerminalProbeKind requestedKind) => Kind == TerminalProbeKind.Full || Kind == requestedKind;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool InputEnded { get; set; }
        public bool FenceReceived { get; set; }
        public bool GeometryInvalidated { get; set; }
        public TerminalGraphicsProbeResult Result { get; set; }
    }

    public bool TryConsume(AnsiToken token)
    {
        switch (token)
        {
            case AnsiStringControlToken stringControl when AnsiKittyGraphicsSequences.TryParseReply(stringControl, out var kittyReply):
                lock (_sync)
                {
                    if (_supportRequest is { ImageId: > 0 } request &&
                        !request.FenceReceived && kittyReply.ImageId is { } id &&
                        KittyFeatureQueries.IsProbeReply(kittyReply))
                    {
                        if (id == request.ImageId)
                        {
                            request.Result = request.Result with { KittyReply = kittyReply };
                            return true;
                        }

                        if (id > request.ImageId && id <= request.ImageId + KittyFeatureQueries.Count)
                        {
                            request.Result = KittyFeatureQueries.Apply(request.Result, id - request.ImageId, kittyReply);
                            return true;
                        }
                    }
                }
                LastKittyReply = kittyReply;
                return true;
            case AnsiStringControlToken { Kind: AnsiStringControlKind.Dcs } identity when TryConsumeIdentity(identity.Data):
                return true;
            case CsiToken { Final: 'c', PrivateMarker: '?' } deviceAttributes
                when deviceAttributes.Intermediates.Length == 0 && TryConsumeDeviceAttributes(deviceAttributes):
                return true;
            case CsiToken { Final: 'y', PrivateMarker: '?' } modeReport when TryConsumeSynchronizedOutput(modeReport):
                return true;
            case CsiToken csi when TryConsumePixelMetricReply(csi):
                return true;
            default:
                return false;
        }
    }

    private bool TryConsumeIdentity(string data)
    {
        if (!data.StartsWith(">|", StringComparison.Ordinal) || data.Length is <= 2 or > 258)
        {
            return false;
        }

        foreach (var character in data)
        {
            if (char.IsControl(character))
            {
                return false;
            }
        }

        lock (_sync)
        {
            if (_supportRequest is not { ImageId: > 0 } request || request.FenceReceived)
            {
                return false;
            }

            request.Result = request.Result with { TerminalIdentity = data[2..] };
            return true;
        }
    }

    private bool TryConsumeSynchronizedOutput(CsiToken token)
    {
        if (token.Intermediates != "$" || token.Parameters.Length != 2 || token.Parameters[0] != 2026 ||
            token.Parameters[1] is < 0 or > 4 || !VtInputDecoder.HasReportParameters(token))
        {
            return false;
        }

        lock (_sync)
        {
            if (_supportRequest is not { } request || request.FenceReceived)
            {
                return false;
            }

            if (request.Kind == TerminalProbeKind.PixelMetrics)
            {
                return false;
            }

            // Only the set and reset replies indicate a mode we can toggle.
            request.Result = request.Result with { SynchronizedOutputSupported = token.Parameters[1] is 1 or 2 };
            return true;
        }
    }

    private bool TryConsumeDeviceAttributes(CsiToken token)
    {
        if (!VtInputDecoder.HasReportParameters(token))
        {
            return false;
        }

        lock (_sync)
        {
            if (_awaitingLateDa1)
            {
                _awaitingLateDa1 = false;
                return true;
            }

            if (_supportRequest is not { } request || request.FenceReceived)
            {
                return false;
            }
            request.FenceReceived = true;
            var result = request.Result;
            if (request.Kind != TerminalProbeKind.PixelMetrics)
            {
                result = result with { SynchronizedOutputSupported = result.SynchronizedOutputSupported ?? false };
            }
            if (request.ImageId == 0)
            {
                request.Result = result;
                request.Replies.TrySetResult(result);
                return true;
            }
            var sixel = false;
            var regis = false;
            // A two-field VT100 reply uses an option bit mask, not a VT2xx feature list.
            var vt100Mask = token.Parameters is [1, <= 7];
            for (var index = 1; !vt100Mask && index < token.Parameters.Length; index++)
            {
                sixel |= token.Parameters[index] == 4;
                regis |= token.Parameters[index] == 3;
            }
            request.Result = result with
            {
                DeviceAttributesReceived = true,
                DeviceClass = token.Parameters[0],
                DeviceFeatureCodes = GetDeviceFeatureCodes(token.Parameters.AsSpan(1)),
                SupportsSixel = sixel,
                SupportsRegis = regis,
            };
            // DA1 is the fence for the earlier queries, including unsupported ones that did not reply.
            request.Replies.TrySetResult(KittyFeatureQueries.ApplyLegacyIdentity(request.Result));
            return true;
        }
    }

    private IReadOnlyList<int> GetDeviceFeatureCodes(ReadOnlySpan<int> codes)
    {
        if (_lastDeviceFeatureCodes is { } previous && previous.Count == codes.Length)
        {
            var index = 0;
            while (index < codes.Length && previous[index] == codes[index])
            {
                index++;
            }
            if (index == codes.Length)
            {
                return previous;
            }
        }

        return _lastDeviceFeatureCodes = Array.AsReadOnly(codes.ToArray());
    }

    private bool TryConsumePixelMetricReply(CsiToken token)
    {
        if (token.Final != 't' || token.PrivateMarker is not null || token.Intermediates.Length != 0 ||
            token.Parameters.Length != 3 || token.Parameters[0] is not (4 or 6 or 8) ||
            token.Parameters[1] <= 0 || token.Parameters[2] <= 0 || !VtInputDecoder.HasReportParameters(token))
        {
            return false;
        }

        lock (_sync)
        {
            // Once input has started, late reports must not change the grid used
            // to validate the next resize or combine with another batch.
            if (_inputGeneration != 0 &&
                _supportRequest is not { RequestsPixels: true, GeometryInvalidated: false, FenceReceived: false })
            {
                return true;
            }
            _pixelReports.Record(token.Parameters[0], token.Parameters[2], token.Parameters[1]);
            if (_pixelReports.GetMetrics() is { } metrics)
            {
                if (_awaitingResizedGeometry &&
                    new TerminalSize(metrics.Columns, metrics.Rows) != _observedGeometrySize)
                {
                    // A final grid report can supersede an earlier inferred grid.
                    LastPixelMetrics = null;
                    if (_supportRequest is { RequestsPixels: true } staleRequest && !staleRequest.FenceReceived)
                    {
                        staleRequest.Result = staleRequest.Result with { PixelMetrics = null };
                    }
                    return true;
                }
                LastPixelMetrics = metrics;
                if (_supportRequest is { RequestsPixels: true } request && !request.FenceReceived)
                {
                    request.Result = request.Result with { PixelMetrics = metrics };
                }
            }
        }
        return true;
    }

    private struct PixelReports
    {
        private int _windowWidth, _windowHeight, _cellWidth, _cellHeight, _columns, _rows;

        internal void Record(int kind, int width, int height)
        {
            switch (kind)
            {
                case 4:
                    (_windowWidth, _windowHeight) = (width, height);
                    break;
                case 6:
                    (_cellWidth, _cellHeight) = (width, height);
                    break;
                case 8:
                    (_columns, _rows) = (width, height);
                    break;
            }
        }

        internal readonly TerminalPixelMetrics? GetMetrics()
        {
            var cellWidth = _cellWidth > 0 ? _cellWidth : _columns > 0 ? _windowWidth / _columns : 0;
            var cellHeight = _cellHeight > 0 ? _cellHeight : _rows > 0 ? _windowHeight / _rows : 0;
            if (cellWidth == 0 || cellHeight == 0)
            {
                return null;
            }

            var columns = _columns > 0 ? _columns : _windowWidth / cellWidth;
            var rows = _rows > 0 ? _rows : _windowHeight / cellHeight;
            var width = _windowWidth > 0 ? _windowWidth : (long)columns * cellWidth;
            var height = _windowHeight > 0 ? _windowHeight : (long)rows * cellHeight;
            return columns <= 0 || rows <= 0 || width > int.MaxValue || height > int.MaxValue
                ? null
                : new TerminalPixelMetrics((int)width, (int)height, cellWidth, cellHeight, columns, rows);
        }
    }
}