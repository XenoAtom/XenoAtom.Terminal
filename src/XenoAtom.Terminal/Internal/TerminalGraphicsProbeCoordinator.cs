// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Ansi;
using XenoAtom.Ansi.Tokens;

namespace XenoAtom.Terminal.Internal;

internal sealed class TerminalGraphicsProbeCoordinator
{
    private readonly object _sync = new();
    private readonly List<string> _diagnostics = new(4);
    private int? _windowPixelWidth;
    private int? _windowPixelHeight;
    private int? _cellPixelWidth;
    private int? _cellPixelHeight;
    private int? _columns;
    private int? _rows;
    private TaskCompletionSource<TerminalPixelMetrics>? _pixelMetricsRequest;

    public AnsiKittyGraphicsReply? LastKittyReply { get; private set; }

    public TerminalPixelMetrics? LastPixelMetrics { get; private set; }

    public IReadOnlyList<string> Diagnostics => _diagnostics;

    private SupportRequest? _supportRequest;
    private static int s_nextImageId;

    public async ValueTask<TerminalGraphicsProbeResult?> QuerySupportAsync(
        ITerminalGraphicsProbeBackend backend, TimeSpan timeout, CancellationToken cancellationToken, bool synchronizedOutputOnly = false)
    {
        var imageId = synchronizedOutputOnly ? 0 : 0x40000000 | (Interlocked.Add(ref s_nextImageId, 8) & 0x3FFFFFF8);
        var request = new SupportRequest(imageId);
        lock (_sync)
        {
            if (_supportRequest is not null)
            {
                throw new InvalidOperationException("A graphics support query is already active.");
            }
            _supportRequest = request;
        }

        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            const string synchronizedOutputQuery = "\x1b[?2026$p";
            var sequence = synchronizedOutputOnly
                ? synchronizedOutputQuery
                : FormattableString.Invariant($"\x1b_Gi={imageId},s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\") +
                  KittyFeatureQueries.Build(imageId) +
                  $"{synchronizedOutputQuery}\x1b[16t\x1b[14t\x1b[18t\x1b[>q\x1b[c";
            if (!backend.TryWriteGraphicsProbe(sequence))
            {
                return null;
            }

            try
            {
                return await request.Completion.Task.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lock (_sync)
                {
                    return KittyFeatureQueries.ApplyLegacyIdentity(request.Result);
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                _supportRequest = null;
            }
        }
    }

    private sealed class SupportRequest(int imageId)
    {
        public int ImageId { get; } = imageId;
        public TaskCompletionSource<TerminalGraphicsProbeResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TerminalGraphicsProbeResult Result { get; set; }
        public PixelReports Pixels { get; } = new();
    }

    public bool TryConsume(AnsiToken token)
    {
        switch (token)
        {
            case AnsiStringControlToken stringControl when AnsiKittyGraphicsSequences.TryParseReply(stringControl, out var kittyReply):
                lock (_sync)
                {
                    if (_supportRequest is { ImageId: > 0 } request &&
                        !request.Result.DeviceAttributesReceived && kittyReply.ImageId is { } id)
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
                _diagnostics.Add($"Consumed Kitty graphics reply: {kittyReply.Status}.");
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

    public async ValueTask<TerminalPixelMetrics?> WaitForPixelMetricsAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        TaskCompletionSource<TerminalPixelMetrics> request;
        lock (_sync)
        {
            if (LastPixelMetrics is { } metrics)
            {
                return metrics;
            }

            _pixelMetricsRequest?.TrySetCanceled(CancellationToken.None);
            request = new TaskCompletionSource<TerminalPixelMetrics>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pixelMetricsRequest = request;
        }

        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(timeout);
        try
        {
            return await request.Task.WaitAsync(timeoutCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pixelMetricsRequest, request))
                {
                    _pixelMetricsRequest = null;
                }
            }

            return null;
        }
    }

    private bool TryConsumeIdentity(string data)
    {
        if (!data.StartsWith(">|", StringComparison.Ordinal) || data.Length is <= 2 or > 258)
        {
            return false;
        }

        lock (_sync)
        {
            if (_supportRequest is not { ImageId: > 0 } request || request.Result.DeviceAttributesReceived)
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
            token.Parameters[1] is < 0 or > 4)
        {
            return false;
        }

        lock (_sync)
        {
            if (_supportRequest is not { } request || request.Result.DeviceAttributesReceived)
            {
                return false;
            }

            // Only the set and reset replies indicate a mode we can toggle.
            request.Result = request.Result with { SynchronizedOutputSupported = token.Parameters[1] is 1 or 2 };
            if (request.ImageId == 0)
            {
                request.Completion.TrySetResult(request.Result);
            }
            return true;
        }
    }

    private bool TryConsumeDeviceAttributes(CsiToken token)
    {
        if (token.Parameters.Length == 0)
        {
            return false;
        }

        lock (_sync)
        {
            if (_supportRequest is not { } request || request.Result.DeviceAttributesReceived)
            {
                return false;
            }
            if (request.ImageId == 0)
            {
                return false;
            }
            var result = request.Result;
            var sixel = false;
            var regis = false;
            for (var index = 1; index < token.Parameters.Length; index++)
            {
                sixel |= token.Parameters[index] == 4;
                regis |= token.Parameters[index] == 3;
            }
            request.Result = result with
            {
                DeviceAttributesReceived = true,
                DeviceClass = token.Parameters[0],
                DeviceFeatureCodes = Array.AsReadOnly(token.Parameters.AsSpan(1).ToArray()),
                SupportsSixel = sixel,
                SupportsRegis = regis,
            };
            // DA1 is the fence for the earlier queries, including unsupported ones that did not reply.
            request.Completion.TrySetResult(KittyFeatureQueries.ApplyLegacyIdentity(request.Result));
            return true;
        }
    }

    private bool TryConsumePixelMetricReply(CsiToken token)
    {
        if (token.Final != 't' || token.PrivateMarker is not null || token.Intermediates.Length != 0 || token.Parameters.Length < 3)
        {
            return false;
        }

        var kind = token.Parameters[0];
        var height = token.Parameters[1];
        var width = token.Parameters[2];
        if (height <= 0 || width <= 0)
        {
            return false;
        }

        switch (kind)
        {
            case 4:
                _windowPixelWidth = width;
                _windowPixelHeight = height;
                _diagnostics.Add($"Consumed window pixel size reply: {width}x{height}.");
                break;
            case 6:
                _cellPixelWidth = width;
                _cellPixelHeight = height;
                _diagnostics.Add($"Consumed cell pixel size reply: {width}x{height}.");
                break;
            case 8:
                _columns = width;
                _rows = height;
                _diagnostics.Add($"Consumed text area size reply: {width}x{height} cells.");
                break;
            default:
                return false;
        }

        lock (_sync)
        {
            if (_supportRequest is { ImageId: > 0 } request && !request.Result.DeviceAttributesReceived)
            {
                request.Pixels.Record(kind, width, height);
                request.Result = request.Result with { PixelMetrics = request.Pixels.GetMetrics() };
            }
        }

        UpdatePixelMetrics();
        return true;
    }

    private sealed class PixelReports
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

        internal TerminalPixelMetrics? GetMetrics()
        {
            if (_cellWidth == 0 || _cellHeight == 0)
            {
                return null;
            }

            var columns = _columns > 0 ? _columns : _windowWidth / _cellWidth;
            var rows = _rows > 0 ? _rows : _windowHeight / _cellHeight;
            var width = _windowWidth > 0 ? _windowWidth : (long)columns * _cellWidth;
            var height = _windowHeight > 0 ? _windowHeight : (long)rows * _cellHeight;
            return width <= 0 || height <= 0 || width > int.MaxValue || height > int.MaxValue
                ? null
                : new TerminalPixelMetrics((int)width, (int)height, _cellWidth, _cellHeight, columns, rows);
        }
    }

    private void UpdatePixelMetrics()
    {
        if (_cellPixelWidth is not { } cellWidth || _cellPixelHeight is not { } cellHeight)
        {
            return;
        }

        var columns = _columns ?? (_windowPixelWidth.HasValue ? _windowPixelWidth.Value / cellWidth : 0);
        var rows = _rows ?? (_windowPixelHeight.HasValue ? _windowPixelHeight.Value / cellHeight : 0);
        var windowPixelWidth = _windowPixelWidth ?? (columns * cellWidth);
        var windowPixelHeight = _windowPixelHeight ?? (rows * cellHeight);
        var metrics = new TerminalPixelMetrics(windowPixelWidth, windowPixelHeight, cellWidth, cellHeight, columns, rows);
        TaskCompletionSource<TerminalPixelMetrics>? request = null;

        lock (_sync)
        {
            LastPixelMetrics = metrics;
            request = _pixelMetricsRequest;
            _pixelMetricsRequest = null;
        }

        request?.TrySetResult(metrics);
    }
}