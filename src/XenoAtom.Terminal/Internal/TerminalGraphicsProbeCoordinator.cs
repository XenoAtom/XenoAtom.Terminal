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
    private PixelReports _pixelReports;
    private bool _awaitingLateDa1;
    private IReadOnlyList<int>? _lastDeviceFeatureCodes;

    public AnsiKittyGraphicsReply? LastKittyReply { get; private set; }

    public TerminalPixelMetrics? LastPixelMetrics { get; private set; }

    public IReadOnlyList<string> Diagnostics => _diagnostics;

    private SupportRequest? _supportRequest;
    private static int s_nextImageId;

    public async ValueTask<TerminalGraphicsProbeResult?> QuerySupportAsync(
        ITerminalGraphicsProbeBackend backend, TimeSpan timeout, CancellationToken cancellationToken,
        bool synchronizedOutputOnly = false, bool pixelMetricsOnly = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        SupportRequest request;
        Task<TerminalGraphicsProbeResult>? shared = null;
        lock (_sync)
        {
            if (_supportRequest is { } active)
            {
                if (!pixelMetricsOnly || !active.RequestsPixels)
                {
                    throw new InvalidOperationException("A graphics support query is already active.");
                }
                shared = active.Completion.Task;
                request = active;
            }
            else
            {
                var full = !synchronizedOutputOnly && !pixelMetricsOnly;
                if (full && _awaitingLateDa1)
                {
                    // DA1 is untagged. Do not let a reply to the expired batch fence a new one.
                    return null;
                }
                var imageId = full ? 0x40000000 | (Interlocked.Add(ref s_nextImageId, 8) & 0x3FFFFFF8) : 0;
                request = new SupportRequest(imageId, pixelMetricsOnly);
                if (request.RequestsPixels)
                {
                    _pixelReports = default;
                }
                _supportRequest = request;
            }
        }

        if (shared is not null)
        {
            return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var sent = false;
        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            const string synchronizedOutputQuery = "\x1b[?2026$p";
            const string pixelQuery = "\x1b[14t\x1b[16t\x1b[18t";
            var sequence = synchronizedOutputOnly ? synchronizedOutputQuery
                : pixelMetricsOnly ? pixelQuery
                : FormattableString.Invariant($"\x1b_Gi={request.ImageId},s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\") +
                  KittyFeatureQueries.Build(request.ImageId) +
                  $"{synchronizedOutputQuery}{pixelQuery}\x1b[>q\x1b[c";
            sent = backend.TryWriteGraphicsProbe(sequence);
            if (!sent)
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
                _awaitingLateDa1 |= sent && request.ImageId > 0 && !request.Result.DeviceAttributesReceived;
                request.Completion.TrySetResult(request.Result);
                _supportRequest = null;
            }
        }
    }

    private sealed class SupportRequest(int imageId, bool pixelMetricsOnly)
    {
        public int ImageId { get; } = imageId;
        public bool PixelMetricsOnly { get; } = pixelMetricsOnly;
        public bool RequestsPixels => ImageId > 0 || PixelMetricsOnly;
        public TaskCompletionSource<TerminalGraphicsProbeResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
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

            if (request.PixelMetricsOnly)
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
            if (_awaitingLateDa1)
            {
                _awaitingLateDa1 = false;
                return true;
            }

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
                DeviceFeatureCodes = GetDeviceFeatureCodes(token.Parameters.AsSpan(1)),
                SupportsSixel = sixel,
                SupportsRegis = regis,
            };
            // DA1 is the fence for the earlier queries, including unsupported ones that did not reply.
            request.Completion.TrySetResult(KittyFeatureQueries.ApplyLegacyIdentity(request.Result));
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
            token.Parameters.Length < 3 || token.Parameters[0] is not (4 or 6 or 8) ||
            token.Parameters[1] <= 0 || token.Parameters[2] <= 0)
        {
            return false;
        }

        lock (_sync)
        {
            _pixelReports.Record(token.Parameters[0], token.Parameters[2], token.Parameters[1]);
            if (_pixelReports.GetMetrics() is { } metrics)
            {
                LastPixelMetrics = metrics;
                if (_supportRequest is { RequestsPixels: true } request && !request.Result.DeviceAttributesReceived)
                {
                    request.Result = request.Result with { PixelMetrics = metrics };
                    if (request.PixelMetricsOnly && _pixelReports.HasAllReports)
                    {
                        request.Completion.TrySetResult(request.Result);
                    }
                }
            }
        }
        return true;
    }

    private struct PixelReports
    {
        private int _windowWidth, _windowHeight, _cellWidth, _cellHeight, _columns, _rows;

        internal readonly bool HasAllReports => _windowWidth > 0 && _cellWidth > 0 && _columns > 0;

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