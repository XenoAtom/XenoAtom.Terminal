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
    /// Missing replies on timeout leave existing capabilities intact. DA1 without a mode 2026 reply confirms that synchronized output is unavailable.
    /// Compatible concurrent probes share a batch. Cancellation stops only the caller's wait.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async ValueTask<TerminalGraphicsCapabilities> RefreshCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        await QuerySupportAsync(cancellationToken).ConfigureAwait(false);
        return Capabilities;
    }

    /// <summary>Probes graphics and synchronized output using the running VT input decoder.</summary>
    /// <returns>The collected replies, or null when no batch is started or input stops.</returns>
    public ValueTask<TerminalGraphicsProbeResult?> QuerySupportAsync() => QuerySupportAsync(CancellationToken.None);

    /// <summary>
    /// Probes primary device attributes, Kitty graphics, and synchronized output through the running VT input decoder.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the caller's wait.</param>
    /// <returns>The collected replies, which may be empty or partial on timeout, or null when no batch is started or input stops.</returns>
    /// <remarks>
    /// A timeout returns any replies received. Positive replies update the current graphics capabilities.
    /// Unrelated input remains in the normal event stream.
    /// When no VT input decoder is active, returns <see langword="null"/> without sending a query.
    /// On Windows, <see cref="TerminalWindowsVtInputDecoderMode.Enabled"/> opts in to VT input.
    /// Compatible concurrent probes share a batch. Cancellation stops only the caller's wait.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The caller canceled the query.</exception>
    public async ValueTask<TerminalGraphicsProbeResult?> QuerySupportAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capabilities = _terminal.Capabilities;
        if (TerminalGraphicsDetector.IsProbingDisabled(_terminal.Options.Graphics) || !capabilities.AnsiEnabled ||
            capabilities.IsOutputRedirected || capabilities.IsInputRedirected || !_terminal.IsInputRunning ||
            _terminal.Backend is not ITerminalGraphicsProbeBackend { SupportsVtGraphicsReplies: true } backend)
        {
            return null;
        }

        return await _terminal.SendGraphicsProbeAsync(backend, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queries synchronized output without probing image protocols.</summary>
    /// <returns>Whether mode 2026 can be toggled, or null if unknown.</returns>
    public ValueTask<bool?> QuerySynchronizedOutputAsync() => QuerySynchronizedOutputAsync(CancellationToken.None);

    /// <summary>
    /// Queries synchronized output through the running VT decoder without probing image protocols.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the caller's wait.</param>
    /// <returns>Whether mode 2026 can be toggled, or null when the decoder or probe is unavailable or no mode support could be determined.</returns>
    /// <remarks>This explicit mode query is independent of the image-probing policy. Compatible concurrent probes share a batch. Cancellation stops only the caller's wait.</remarks>
    /// <exception cref="OperationCanceledException">The caller canceled the query.</exception>
    public async ValueTask<bool?> QuerySynchronizedOutputAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capabilities = _terminal.Capabilities;
        if (TerminalGraphicsDetector.IsProbingDisabledByEnvironment() || !capabilities.AnsiEnabled || !capabilities.SupportsPrivateModes ||
            capabilities.IsOutputRedirected || capabilities.IsInputRedirected || !_terminal.IsInputRunning ||
            _terminal.Backend is not ITerminalGraphicsProbeBackend { SupportsVtGraphicsReplies: true } backend)
        {
            return null;
        }

        var result = await _terminal.SendGraphicsProbeAsync(backend, cancellationToken, TerminalProbeKind.SynchronizedOutput).ConfigureAwait(false);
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
        if (_terminal.GetGraphicsCapabilitiesForPixelQuery().PixelMetrics is { } metrics)
        {
            return metrics;
        }

        var terminalCapabilities = _terminal.Capabilities;
        if (TerminalGraphicsDetector.IsProbingDisabled(_terminal.Options.Graphics)
            || !terminalCapabilities.AnsiEnabled
            || terminalCapabilities.IsOutputRedirected
            || terminalCapabilities.IsInputRedirected
            || _terminal.Backend is not ITerminalGraphicsProbeBackend { SupportsVtGraphicsReplies: true } probeBackend)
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

        var result = await _terminal.SendGraphicsProbeAsync(probeBackend, cancellationToken, TerminalProbeKind.PixelMetrics).ConfigureAwait(false);
        return result?.PixelMetrics;
    }
}