// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Terminal.Internal;

namespace XenoAtom.Terminal;

/// <summary>
/// Provides access to terminal graphics capabilities and probe helpers for a terminal instance.
/// </summary>
public sealed class TerminalGraphicsService
{
    private const string PixelMetricsProbeSequence = "\x1b[14t\x1b[16t\x1b[18t";

    private readonly TerminalInstance _terminal;

    internal TerminalGraphicsService(TerminalInstance terminal)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        _terminal = terminal;
    }

    /// <summary>
    /// Gets the current graphics capabilities, including confirmed probe results.
    /// </summary>
    public TerminalGraphicsCapabilities Capabilities => _terminal.Capabilities.Graphics;

    /// <summary>
    /// Refreshes graphics capabilities.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The current graphics capabilities.</returns>
    /// <remarks>
    /// Uses the running VT decoder when available. Confirmed protocols are merged into the current capabilities.
    /// Missing replies leave the existing capabilities intact.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A query is already in progress on this backend.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async ValueTask<TerminalGraphicsCapabilities> RefreshCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        await QuerySupportAsync(cancellationToken).ConfigureAwait(false);
        return Capabilities;
    }

    /// <summary>
    /// Probes primary device attributes, Kitty graphics, and synchronized output through the running VT input decoder.
    /// </summary>
    /// <remarks>
    /// A timeout returns any replies received. Positive replies update the current graphics capabilities.
    /// Unrelated input remains in the normal event stream.
    /// When no VT input decoder is active, returns <see langword="null"/> without sending a query.
    /// On Windows, <see cref="TerminalWindowsVtInputDecoderMode.Enabled"/> opts in to VT input.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A query is already in progress on this backend.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the query.</exception>
    public async ValueTask<TerminalGraphicsProbeResult?> QuerySupportAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capabilities = _terminal.Capabilities;
        if (_terminal.Options.Graphics.DisableProbing || !capabilities.AnsiEnabled ||
            capabilities.IsOutputRedirected || capabilities.IsInputRedirected || !_terminal.IsInputRunning ||
            _terminal.Backend is not ITerminalGraphicsProbeBackend { SupportsVtGraphicsReplies: true } backend)
        {
            return null;
        }

        ValueTask<TerminalGraphicsProbeResult?> pending = default;
        _terminal.WriteAtomic((TextWriter _) =>
            pending = backend.GraphicsProbeCoordinator.QuerySupportAsync(backend, _terminal.Options.Graphics.ProbeTimeout, cancellationToken));
        var result = await pending.ConfigureAwait(false);
        if (result is { } reply)
        {
            _terminal.UpdateGraphicsCapabilities(reply);
        }
        return result;
    }

    /// <summary>
    /// Queries synchronized output through the running VT decoder without probing image protocols.
    /// </summary>
    /// <returns>Whether mode 2026 can be toggled, or null when no valid reply is received.</returns>
    /// <remarks>This explicit mode query is independent of the image-probing policy.</remarks>
    /// <exception cref="InvalidOperationException">A query is already in progress on this backend.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the query.</exception>
    public async ValueTask<bool?> QuerySynchronizedOutputAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capabilities = _terminal.Capabilities;
        if (!capabilities.AnsiEnabled || !capabilities.SupportsPrivateModes ||
            capabilities.IsOutputRedirected || capabilities.IsInputRedirected || !_terminal.IsInputRunning ||
            _terminal.Backend is not ITerminalGraphicsProbeBackend { SupportsVtGraphicsReplies: true } backend)
        {
            return null;
        }

        var result = await backend.GraphicsProbeCoordinator.QuerySupportAsync(
            backend, _terminal.Options.Graphics.ProbeTimeout, cancellationToken, synchronizedOutputOnly: true).ConfigureAwait(false);
        if (result is { SynchronizedOutputSupported: not null } reply)
        {
            _terminal.UpdateGraphicsCapabilities(reply);
        }
        return result?.SynchronizedOutputSupported;
    }

    /// <summary>
    /// Queries terminal pixel metrics when they are known or when an interactive VT probe can collect them.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The known or probed pixel metrics, or <see langword="null"/> when unavailable.</returns>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async ValueTask<TerminalPixelMetrics?> QueryPixelMetricsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Capabilities.PixelMetrics is { } metrics)
        {
            return metrics;
        }

        var terminalCapabilities = _terminal.Capabilities;
        if (_terminal.Options.Graphics.DisableProbing
            || !terminalCapabilities.AnsiEnabled
            || terminalCapabilities.IsOutputRedirected
            || terminalCapabilities.IsInputRedirected
            || _terminal.Backend is not ITerminalGraphicsProbeBackend probeBackend)
        {
            return null;
        }

        if (!_terminal.Backend.IsInputRunning)
        {
            if (!_terminal.Options.ImplicitStartInput)
            {
                return null;
            }

            _terminal.StartInput();
        }

        var timeout = _terminal.Options.Graphics.ProbeTimeout;
        var pendingMetrics = probeBackend.GraphicsProbeCoordinator.WaitForPixelMetricsAsync(timeout, cancellationToken);
        if (!probeBackend.TryWriteGraphicsProbe(PixelMetricsProbeSequence))
        {
            return null;
        }

        return await pendingMetrics.ConfigureAwait(false);
    }
}