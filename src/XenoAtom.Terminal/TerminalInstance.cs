// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using XenoAtom.Ansi;
using XenoAtom.Terminal.Backends;
using XenoAtom.Terminal.Internal;

namespace XenoAtom.Terminal;

/// <summary>
/// Stateful, instance-based terminal API. The static <see cref="Terminal"/> facade forwards to the ambient instance of the current thread
/// (see <see cref="Terminal.UseInstance(TerminalInstance)"/>) or, when there is none, to a single global instance.
/// </summary>
public sealed partial class TerminalInstance : IDisposable
{
    [ThreadStatic]
    private static OutputCaptureContext? _outputCapture;

    private readonly Lock _outputLock = new();
    private readonly Lock _defaultInputQueueLock = new();
    private readonly Queue<TerminalEvent> _defaultInputQueue = new();

    private long _lastMouseDownTick = -1;
    private int _lastMouseDownX = -1;
    private int _lastMouseDownY = -1;
    private TerminalMouseButton _lastMouseDownButton = TerminalMouseButton.None;

    private bool _isDisposed;
    private bool _isInitialized;
    private bool _synchronizedOutputActive;

    private ITerminalBackend? _backend;
    private TerminalOptions? _options;

    private TextWriter? _rawOut;
    private TextWriter? _rawError;

    private TextWriter? _out;
    private TextWriter? _error;

    private AnsiCapabilities? _ansiCapabilities;
    private AnsiWriter? _writerUnsafe;
    private AnsiMarkup? _markupUnsafe;
    private int _markupUnsafeCustomStylesRevision = -1;
    private Dictionary<string, AnsiStyle>? _markupUnsafeCustomStyles;
    private int _markupUnsafeCustomStylesCount;

    private Dictionary<string, AnsiStyle>? _customMarkupStyles;
    private int _customMarkupStylesRevision;

    private TerminalInputOptions? _inputOptions;
    private readonly TerminalCursor _cursor;
    private readonly TerminalWindow _window;
    private readonly TerminalClipboard _clipboard;
    private readonly TextReader _in;
    private TerminalGraphicsService? _graphics;
    private readonly Lock _graphicsLock = new();
    private GraphicsSnapshot? _graphicsSnapshot;
    private readonly Lock _discoveryLock = new();
    private CancellationTokenSource? _discoveryCancellation;
    private Task? _discovery;
    private int _inputStops;
    private TaskCompletionSource? _probeWrite;

    private AnsiStyle _style = AnsiStyle.Default;
    private string? _readLineKillBuffer;

    internal TerminalInstance()
    {
        _cursor = new TerminalCursor(this);
        _window = new TerminalWindow(this);
        _clipboard = new TerminalClipboard(this);
        _in = new TerminalTextReader(this);
    }

    /// <summary>
    /// Initializes a new standalone terminal instance over the specified backend, using default <see cref="TerminalOptions"/>.
    /// </summary>
    /// <param name="backend">The backend to use. The instance takes ownership of it and disposes it when the instance is disposed.</param>
    /// <remarks>
    /// <para>
    /// A standalone instance is independent from the process-global instance used by the static <see cref="Terminal"/> facade:
    /// creating it does not initialize, replace or otherwise change the global instance, and disposing it does not affect the global instance.
    /// Several standalone instances can coexist in the same process (for example one per thread or per test).
    /// </para>
    /// <para>
    /// Use <see cref="Terminal.UseInstance(TerminalInstance)"/> to make it the instance targeted by the static <see cref="Terminal"/> facade on the current thread.
    /// </para>
    /// <para>
    /// The caller is responsible for disposing the instance as soon as it is no longer needed: until then the library keeps it alive.
    /// If the process exits first, the instance is disposed then, like the global instance.
    /// If the constructor throws after taking ownership of the backend (for example because the backend fails to initialize), the backend is disposed.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="backend"/> is <see langword="null"/>.</exception>
    public TerminalInstance(ITerminalBackend backend) : this(backend, new TerminalOptions())
    {
    }

    /// <summary>
    /// Initializes a new standalone terminal instance over the specified backend, using the specified options.
    /// </summary>
    /// <param name="backend">The backend to use. The instance takes ownership of it and disposes it when the instance is disposed.</param>
    /// <param name="options">The options to use.</param>
    /// <remarks>
    /// <para>
    /// A standalone instance is independent from the process-global instance used by the static <see cref="Terminal"/> facade:
    /// creating it does not initialize, replace or otherwise change the global instance, and disposing it does not affect the global instance.
    /// Several standalone instances can coexist in the same process (for example one per thread or per test).
    /// </para>
    /// <para>
    /// Use <see cref="Terminal.UseInstance(TerminalInstance)"/> to make it the instance targeted by the static <see cref="Terminal"/> facade on the current thread.
    /// </para>
    /// <para>
    /// The caller is responsible for disposing the instance as soon as it is no longer needed: until then the library keeps it alive.
    /// If the process exits first, the instance is disposed then, like the global instance.
    /// If the constructor throws after taking ownership of the backend (for example because the backend fails to initialize), the backend is disposed.
    /// Arguments are validated before ownership is taken, so an <see cref="ArgumentNullException"/> leaves the backend to the caller.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="backend"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public TerminalInstance(ITerminalBackend backend, TerminalOptions options) : this()
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(options);

        try
        {
            Initialize(backend, options);
        }
        catch
        {
            // No caller can dispose the backend once the constructor throws: release it here, keep the original exception.
            Dispose();
            throw;
        }

        Terminal.TrackStandaloneInstance(this);
    }

    /// <summary>
    /// Gets a value indicating whether this instance has been disposed.
    /// </summary>
    internal bool IsDisposed => _isDisposed;

    /// <summary>
    /// Gets a value indicating whether this instance has been initialized with a backend.
    /// </summary>
    public bool IsInitialized => _isInitialized;

    /// <summary>
    /// Gets the backend used by this terminal instance.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if the instance is not initialized.</exception>
    public ITerminalBackend Backend => _backend ?? throw new InvalidOperationException("Terminal is not initialized.");

    /// <summary>
    /// Gets the options used by this terminal instance.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if the instance is not initialized.</exception>
    public TerminalOptions Options => _options ?? throw new InvalidOperationException("Terminal is not initialized.");

    /// <summary>
    /// Gets the detected terminal capabilities as reported by the backend.
    /// </summary>
    public TerminalCapabilities Capabilities
    {
        get
        {
            var backend = Backend.Capabilities;
            var snapshot = Volatile.Read(ref _graphicsSnapshot);
            return snapshot is null ? backend :
                ReferenceEquals(snapshot.Backend, backend) && !HasStaleGeometry(snapshot) ? snapshot.Capabilities :
                GetUpdatedCapabilities();
        }
    }

    private sealed record GraphicsSnapshot(TerminalCapabilities Backend, TerminalCapabilities Capabilities,
        int GeometryVersion);

    private int PixelGeometryVersion =>
        (Backend as ITerminalGraphicsProbeBackend)?.GraphicsProbeCoordinator.PixelGeometryVersion ?? 0;

    private bool HasStaleGeometry(GraphicsSnapshot snapshot) =>
        snapshot.Capabilities.VtProbe?.PixelMetrics is not null && snapshot.GeometryVersion != PixelGeometryVersion;

    internal TerminalGraphicsCapabilities GetGraphicsCapabilitiesForPixelQuery()
    {
        // A terminal can resize while its input loop is stopped. Check the
        // actual grid here as well as handling resize events on the input thread.
        var snapshot = Volatile.Read(ref _graphicsSnapshot);
        if (snapshot?.Capabilities.VtProbe?.PixelMetrics is not null &&
            Backend is ITerminalGraphicsProbeBackend probeBackend)
        {
            probeBackend.GraphicsProbeCoordinator.ObservePixelGeometrySize(Backend.GetSize());
        }
        return Capabilities.Graphics;
    }

    private TerminalCapabilities GetUpdatedCapabilities()
    {
        lock (_graphicsLock)
        {
            var backend = Backend.Capabilities;
            if (_graphicsSnapshot is not { } snapshot)
            {
                return backend;
            }

            var staleGeometry = HasStaleGeometry(snapshot);
            if (ReferenceEquals(snapshot.Backend, backend) && !staleGeometry)
            {
                return snapshot.Capabilities;
            }

            var graphics = snapshot.Capabilities.Graphics;
            var observations = snapshot.Capabilities.VtProbe;
            if (staleGeometry && observations is { } probe)
            {
                graphics = graphics.WithPixelMetrics(backend.Graphics.PixelMetrics);
                observations = probe with { PixelMetrics = null };
                if (observations == default(TerminalGraphicsProbeResult))
                {
                    observations = null;
                }
            }
            return StoreProbedCapabilities(backend, graphics, snapshot.Capabilities.SynchronizedOutputSupported,
                observations, staleGeometry ? PixelGeometryVersion : snapshot.GeometryVersion);
        }
    }

    internal TerminalGraphicsProbeResult UpdateGraphicsCapabilities(TerminalGraphicsProbeResult result,
        int? geometryVersion = null, TerminalSize? geometrySize = null)
    {
        lock (_graphicsLock)
        {
            var backend = Backend.Capabilities;
            if (result.PixelMetrics is not null && geometrySize is { } expectedSize &&
                Backend is ITerminalGraphicsProbeBackend probeBackend)
            {
                var actualSize = Backend.GetSize();
                if (actualSize != expectedSize)
                {
                    probeBackend.GraphicsProbeCoordinator.ObservePixelGeometrySize(actualSize);
                    result = result with { PixelMetrics = null };
                }
            }

            var version = PixelGeometryVersion;
            var current = GetUpdatedCapabilities();
            if (geometryVersion is { } expectedVersion && expectedVersion != version)
            {
                result = result with { PixelMetrics = null };
            }
            var updated = TerminalGraphicsDetector.ApplyProbeResult(current.Graphics, Options.Graphics, result);
            var synchronizedOutput = result.SynchronizedOutputSupported ?? current.SynchronizedOutputSupported;
            if (Options.Graphics.ForcedPixelMetrics is null && backend.Graphics.PixelMetrics is null &&
                result.PixelMetrics is { } pixels && updated.PixelMetrics != pixels)
            {
                updated = updated.WithPixelMetrics(pixels);
            }

            var previous = current.VtProbe.GetValueOrDefault();
            var observations = result with
            {
                DeviceAttributesReceived = result.DeviceAttributesReceived || previous.DeviceAttributesReceived,
                DeviceClass = result.DeviceClass ?? previous.DeviceClass,
                DeviceFeatureCodes = result.DeviceFeatureCodes ?? previous.DeviceFeatureCodes,
                SupportsSixel = result.DeviceAttributesReceived ? result.SupportsSixel : previous.SupportsSixel,
                SupportsRegis = result.DeviceAttributesReceived ? result.SupportsRegis : previous.SupportsRegis,
                KittyReply = result.KittyReply is { } kitty && kitty.Status != previous.KittyReply?.Status
                    ? kitty
                    : previous.KittyReply,
                SynchronizedOutputSupported = result.SynchronizedOutputSupported ?? previous.SynchronizedOutputSupported,
                PixelMetrics = result.PixelMetrics ?? previous.PixelMetrics,
                TerminalIdentity = result.TerminalIdentity ?? previous.TerminalIdentity,
                KnownKittyFeatures = result.KnownKittyFeatures | previous.KnownKittyFeatures,
                SupportedKittyFeatures = result.SupportedKittyFeatures | (previous.SupportedKittyFeatures & ~result.KnownKittyFeatures),
            };
            var snapshot = observations == default ? (TerminalGraphicsProbeResult?)null : observations;
            if (!ReferenceEquals(current.Graphics, updated) || synchronizedOutput != current.SynchronizedOutputSupported ||
                snapshot != current.VtProbe)
            {
                StoreProbedCapabilities(backend, updated, synchronizedOutput, snapshot, version);
            }
            return result;
        }
    }

    private TerminalCapabilities StoreProbedCapabilities(
        TerminalCapabilities backend, TerminalGraphicsCapabilities graphics, bool? synchronizedOutputSupported,
        TerminalGraphicsProbeResult? observations, int geometryVersion)
    {
        var capabilities = backend.WithProbedCapabilities(graphics, synchronizedOutputSupported, observations);
        Volatile.Write(ref _graphicsSnapshot, new GraphicsSnapshot(backend, capabilities, geometryVersion));
        return capabilities;
    }

    /// <summary>
    /// Gets a value indicating whether the terminal appears interactive (not redirected).
    /// </summary>
    public bool IsInteractive
    {
        get
        {
            var caps = Capabilities;
            return !caps.IsOutputRedirected && !caps.IsInputRedirected;
        }
    }

    /// <summary>
    /// Gets the current terminal size.
    /// </summary>
    public TerminalSize Size
    {
        get
        {
            var backend = Backend;
            var size = backend.GetSize();
            if (backend is ITerminalGraphicsProbeBackend probeBackend)
            {
                probeBackend.GraphicsProbeCoordinator.ObservePixelGeometrySize(size);
            }
            return size;
        }
    }

    /// <summary>
    /// Gets a <see cref="TextReader"/> that reads from terminal input.
    /// </summary>
    public TextReader In => _in;

    /// <summary>
    /// Gets cursor-related operations.
    /// </summary>
    public TerminalCursor Cursor => _cursor;

    /// <summary>
    /// Gets window and buffer size operations.
    /// </summary>
    public TerminalWindow Window => _window;

    /// <summary>
    /// Gets clipboard operations (best effort).
    /// </summary>
    public TerminalClipboard Clipboard => _clipboard;

    /// <summary>
    /// Gets terminal graphics capability and probing helpers.
    /// </summary>
    public TerminalGraphicsService Graphics => _graphics ??= new TerminalGraphicsService(this);

    /// <summary>
    /// Gets or sets the current text style (best effort).
    /// </summary>
    /// <remarks>
    /// Terminal state is not reliably queryable. This property reflects style changes performed via Terminal APIs.
    /// If raw ANSI is written to the output outside of Terminal APIs, this state may become inaccurate.
    /// </remarks>
    public AnsiStyle Style
    {
        get => GetActiveCapture()?.Style ?? _style;
        set => SetStyleCore(value);
    }

    /// <summary>
    /// Gets or sets a dictionary mapping custom markup style tokens (e.g. <c>primary</c>, <c>success</c>) to styles.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This dictionary is used by <see cref="WriteMarkup(string)"/> and related methods to resolve custom markup tokens.
    /// </para>
    /// <para>
    /// If you mutate the dictionary in-place, call <see cref="NotifyMarkupStylesChanged"/> so cached markup renderers can be rebuilt.
    /// Alternatively, update styles via <see cref="SetMarkupStyle(string,AnsiStyle)"/> which invalidates automatically.
    /// </para>
    /// </remarks>
    public Dictionary<string, AnsiStyle>? MarkupStyles
    {
        get => _customMarkupStyles;
        set
        {
            ThrowIfDisposed();
            _customMarkupStyles = value;
            Interlocked.Increment(ref _customMarkupStylesRevision);
        }
    }

    /// <summary>
    /// Gets or sets the current foreground color (best effort).
    /// </summary>
    public AnsiColor ForegroundColor
    {
        get => (Style.Foreground ?? AnsiColor.Default);
        set => SetStyleCore(Style.WithForeground(value));
    }

    /// <summary>
    /// Gets or sets the current background color (best effort).
    /// </summary>
    public AnsiColor BackgroundColor
    {
        get => (Style.Background ?? AnsiColor.Default);
        set => SetStyleCore(Style.WithBackground(value));
    }

    /// <summary>
    /// Gets or sets the current decoration flags (best effort).
    /// </summary>
    public AnsiDecorations Decorations
    {
        get => Style.Decorations;
        set => SetStyleCore(Style.WithDecorations(value));
    }

    /// <summary>
    /// Gets or sets the terminal title (best effort).
    /// </summary>
    public string Title
    {
        get
        {
            if (Backend.TryGetTitle(out var title))
            {
                return title;
            }

            if (Options.StrictMode)
            {
                throw new NotSupportedException("Terminal title is not supported by this backend.");
            }

            return string.Empty;
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_outputLock)
            {
                Backend.SetTitle(value);
            }
        }
    }

    /// <summary>
    /// Emits an audible beep (best effort).
    /// </summary>
    public void Beep()
    {
        lock (_outputLock)
        {
            Backend.Beep();
        }
    }

    /// <summary>
    /// Gets or sets the 0-based cursor column (best effort).
    /// </summary>
    public int CursorLeft
    {
        get => Cursor.Position.Column;
        set => Cursor.Position = new TerminalPosition(value, Cursor.Position.Row);
    }

    /// <summary>
    /// Gets or sets the 0-based cursor row (best effort).
    /// </summary>
    public int CursorTop
    {
        get => Cursor.Position.Row;
        set => Cursor.Position = new TerminalPosition(Cursor.Position.Column, value);
    }

    /// <summary>
    /// Sets the cursor position (0-based).
    /// </summary>
    public void SetCursorPosition(int left, int top) => SetCursorPosition(new TerminalPosition(left, top));

    /// <summary>
    /// Gets the cursor position (0-based).
    /// </summary>
    public TerminalPosition GetCursorPosition()
    {
        if (TryGetCursorPosition(out var position))
        {
            return position;
        }

        if (Options.StrictMode)
        {
            throw new NotSupportedException("Cursor position is not supported by this backend.");
        }

        return default;
    }

    /// <summary>
    /// Gets the cursor position asynchronously (0-based).
    /// </summary>
    public async ValueTask<TerminalPosition> GetCursorPositionAsync(CancellationToken cancellationToken = default)
    {
        if (await TryGetCursorPositionAsync(timeout: null, cancellationToken).ConfigureAwait(false) is { } position)
        {
            return position;
        }

        if (Options.StrictMode)
        {
            throw new NotSupportedException("Cursor position is not supported by this backend.");
        }

        return default;
    }

    /// <summary>
    /// Tries to get the cursor position (0-based).
    /// </summary>
    public bool TryGetCursorPosition(out TerminalPosition position) => Backend.TryGetCursorPosition(out position);

    /// <summary>
    /// Tries to get the cursor position asynchronously (0-based).
    /// </summary>
    public ValueTask<TerminalPosition?> TryGetCursorPositionAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && Backend is Backends.UnixTerminalBackend unix)
        {
            var timeoutMs = timeout.HasValue ? (int)Math.Clamp(timeout.Value.TotalMilliseconds, 0, int.MaxValue) : 250;
            return unix.TryGetCursorPositionAsync(timeoutMs, cancellationToken);
        }

        return Backend.TryGetCursorPosition(out var position)
            ? ValueTask.FromResult<TerminalPosition?>(position)
            : ValueTask.FromResult<TerminalPosition?>(null);
    }

    /// <summary>
    /// Sets the cursor position (0-based, best effort).
    /// </summary>
    public void SetCursorPosition(TerminalPosition position)
    {
        if (position.Column < 0) throw new ArgumentOutOfRangeException(nameof(position), "Column must be >= 0.");
        if (position.Row < 0) throw new ArgumentOutOfRangeException(nameof(position), "Row must be >= 0.");

        if (Capabilities.SupportsCursorPositionSet)
        {
            lock (_outputLock)
            {
                Backend.SetCursorPosition(position);
            }
            return;
        }

        if (Capabilities.AnsiEnabled && !Capabilities.IsOutputRedirected)
        {
            lock (_outputLock)
            {
                GetAnsiWriterUnsafe().CursorPosition(position.Row + 1, position.Column + 1);
            }
            return;
        }

        if (Options.StrictMode)
        {
            throw new NotSupportedException("Cursor position cannot be set by this backend.");
        }
    }

    /// <summary>
    /// Gets the cursor visibility (best effort).
    /// </summary>
    public bool GetCursorVisible()
    {
        if (Backend.TryGetCursorVisible(out var visible))
        {
            return visible;
        }

        if (Options.StrictMode)
        {
            throw new NotSupportedException("Cursor visibility is not supported by this backend.");
        }

        return true;
    }

    /// <summary>
    /// Sets the cursor visibility (best effort).
    /// </summary>
    public void SetCursorVisible(bool visible)
    {
        if (Capabilities.SupportsCursorVisibility)
        {
            lock (_outputLock)
            {
                Backend.SetCursorVisible(visible);
            }
            return;
        }

        if (Capabilities.AnsiEnabled && !Capabilities.IsOutputRedirected)
        {
            lock (_outputLock)
            {
                GetAnsiWriterUnsafe().ShowCursor(visible);
            }
            return;
        }

        if (Options.StrictMode)
        {
            throw new NotSupportedException("Cursor visibility cannot be changed by this backend.");
        }
    }

    /// <summary>
    /// Saves the current cursor position and restores it when disposed (best effort).
    /// </summary>
    public TerminalScope UseCursorPosition()
    {
        if (Capabilities.SupportsCursorPositionGet && Capabilities.SupportsCursorPositionSet && Backend.TryGetCursorPosition(out var previous))
        {
            return TerminalScope.Create(() =>
            {
                lock (_outputLock)
                {
                    Backend.SetCursorPosition(previous);
                }
            });
        }

        if (Capabilities.AnsiEnabled && !Capabilities.IsOutputRedirected)
        {
            lock (_outputLock)
            {
                GetAnsiWriterUnsafe().SaveCursorPosition();
            }

            return TerminalScope.Create(() =>
            {
                lock (_outputLock)
                {
                    GetAnsiWriterUnsafe().RestoreCursorPosition();
                }
            });
        }

        if (Options.StrictMode)
        {
            throw new NotSupportedException("Saving/restoring cursor position is not supported by this backend.");
        }

        return TerminalScope.Empty;
    }

    /// <summary>
    /// Sets the cursor position and restores the previous position when disposed (best effort).
    /// </summary>
    public TerminalScope UseCursorPosition(TerminalPosition position)
    {
        var restore = UseCursorPosition();
        if (restore.IsEmpty)
        {
            SetCursorPosition(position);
            return restore;
        }

        SetCursorPosition(position);
        return restore;
    }

    /// <summary>
    /// Gets or sets the window width in character cells (best effort).
    /// </summary>
    public int WindowWidth
    {
        get => GetWindowSize().Columns;
        set => SetWindowSize(new TerminalSize(value, WindowHeight));
    }

    /// <summary>
    /// Gets or sets the window height in character cells (best effort).
    /// </summary>
    public int WindowHeight
    {
        get => GetWindowSize().Rows;
        set => SetWindowSize(new TerminalSize(WindowWidth, value));
    }

    /// <summary>
    /// Gets or sets the buffer width in character cells (best effort).
    /// </summary>
    public int BufferWidth
    {
        get => GetBufferSize().Columns;
        set => SetBufferSize(new TerminalSize(value, BufferHeight));
    }

    /// <summary>
    /// Gets or sets the buffer height in character cells (best effort).
    /// </summary>
    public int BufferHeight
    {
        get => GetBufferSize().Rows;
        set => SetBufferSize(new TerminalSize(BufferWidth, value));
    }

    /// <summary>
    /// Gets the largest supported window width in character cells (best effort).
    /// </summary>
    public int LargestWindowWidth => GetLargestWindowSize().Columns;

    /// <summary>
    /// Gets the largest supported window height in character cells (best effort).
    /// </summary>
    public int LargestWindowHeight => GetLargestWindowSize().Rows;

    /// <summary>
    /// Gets the current window size in character cells (best effort).
    /// </summary>
    public TerminalSize GetWindowSize() => Backend.GetWindowSize();

    /// <summary>
    /// Gets the current buffer size in character cells (best effort).
    /// </summary>
    public TerminalSize GetBufferSize() => Backend.GetBufferSize();

    /// <summary>
    /// Gets the largest supported window size in character cells (best effort).
    /// </summary>
    public TerminalSize GetLargestWindowSize() => Backend.GetLargestWindowSize();

    /// <summary>
    /// Sets the window size in character cells (best effort).
    /// </summary>
    public void SetWindowSize(TerminalSize size)
    {
        lock (_outputLock)
        {
            Backend.SetWindowSize(size);
        }
    }

    /// <summary>
    /// Sets the buffer size in character cells (best effort).
    /// </summary>
    public void SetBufferSize(TerminalSize size)
    {
        lock (_outputLock)
        {
            Backend.SetBufferSize(size);
        }
    }

    /// <summary>
    /// Gets a serialized <see cref="TextWriter"/> for terminal standard output.
    /// </summary>
    /// <remarks>
    /// Use this writer to avoid interleaving escape sequences between threads.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Thrown if the instance is not initialized.</exception>
    public TextWriter Out => _out ?? throw new InvalidOperationException("Terminal is not initialized.");

    /// <summary>
    /// Gets a serialized <see cref="TextWriter"/> for terminal standard error.
    /// </summary>
    /// <remarks>
    /// Use this writer to avoid interleaving escape sequences between threads.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Thrown if the instance is not initialized.</exception>
    public TextWriter Error => _error ?? throw new InvalidOperationException("Terminal is not initialized.");

    internal void Initialize(ITerminalBackend? backend, TerminalOptions? options)
    {
        ThrowIfDisposed();

        if (_isInitialized)
        {
            throw new InvalidOperationException("TerminalInstance is already initialized.");
        }

        _options = options ?? new TerminalOptions();
        _backend = backend ?? CreateDefaultBackend();
        _backend.Initialize(_options);

        _rawOut = _backend.Out;
        _rawError = _backend.Error;

        _out = new SynchronizedTextWriter(_rawOut, _outputLock);
        _error = new SynchronizedTextWriter(_rawError, _outputLock);

        _ansiCapabilities = Internal.TerminalAnsiCapabilities.Create(_backend.Capabilities, _options);
        _writerUnsafe = new AnsiWriter(_rawOut, _ansiCapabilities);
        _markupUnsafe = CreateMarkupUnsafe(_writerUnsafe, _customMarkupStyles);
        _markupUnsafeCustomStylesRevision = Volatile.Read(ref _customMarkupStylesRevision);
        _markupUnsafeCustomStyles = _customMarkupStyles;
        _markupUnsafeCustomStylesCount = _customMarkupStyles?.Count ?? 0;

        _style = AnsiStyle.Default;

        _isInitialized = true;
    }

    /// <summary>
    /// Resets this instance for tests by disposing the backend (best effort) and clearing internal state.
    /// </summary>
    /// <remarks>
    /// This method is intended for test processes only.
    /// </remarks>
    internal void ResetForTests()
    {
        if (!_isInitialized)
        {
            return;
        }

        try
        {
            try
            {
                StopDiscoveryAsync().GetAwaiter().GetResult();
            }
            finally
            {
                _backend?.Dispose();
            }
        }
        catch
        {
            // Best-effort; test reset must not throw.
        }

        _isInitialized = false;
        _synchronizedOutputActive = false;
        _backend = null;
        Volatile.Write(ref _graphicsSnapshot, null);
        _options = null;
        _rawOut = null;
        _rawError = null;
        _out = null;
        _error = null;
        _ansiCapabilities = null;
        _writerUnsafe = null;
        _markupUnsafe = null;
        _markupUnsafeCustomStylesRevision = -1;
        _markupUnsafeCustomStyles = null;
        _markupUnsafeCustomStylesCount = 0;
        _customMarkupStyles = null;
        _customMarkupStylesRevision = 0;
        _style = AnsiStyle.Default;
        lock (_defaultInputQueueLock)
        {
            _defaultInputQueue.Clear();
            ResetDoubleClickState();
        }
        Volatile.Write(ref _inputOptions, null);
    }

    /// <summary>
    /// Writes text to the terminal output.
    /// </summary>
    /// <param name="text">The text to write.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_outputLock)
        {
            GetRawOutUnsafe().Write(text);
        }
        return this;
    }

    /// <summary>
    /// Writes text to the terminal output.
    /// </summary>
    /// <param name="text">The text to write.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance Write(ReadOnlySpan<char> text)
    {
        lock (_outputLock)
        {
            GetRawOutUnsafe().Write(text);
        }
        return this;
    }

    /// <summary>
    /// Writes a line terminator, or writes text followed by a line terminator.
    /// </summary>
    /// <param name="text">Optional text to write before the line terminator.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance WriteLine(string? text = null)
    {
        lock (_outputLock)
        {
            GetRawOutUnsafe().WriteLine(text);
        }
        return this;
    }

    /// <summary>
    /// Writes text followed by a line terminator.
    /// </summary>
    /// <param name="text">The text to write.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance WriteLine(ReadOnlySpan<char> text)
    {
        lock (_outputLock)
        {
            var outWriter = GetRawOutUnsafe();
            outWriter.Write(text);
            outWriter.WriteLine();
        }
        return this;
    }

    /// <summary>
    /// Writes markup text using <see cref="AnsiMarkup"/>.
    /// </summary>
    /// <param name="markup">The markup to write.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance WriteMarkup(string markup)
    {
        ArgumentNullException.ThrowIfNull(markup);
        SetStyleCore(AnsiStyle.Default);
        lock (_outputLock)
        {
            GetMarkupUnsafe().Write(markup.AsSpan());
        }
        return this;
    }

    /// <summary>
    /// Writes markup text using <see cref="AnsiMarkup"/>.
    /// </summary>
    /// <param name="markup">The markup to write.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance WriteMarkup(ReadOnlySpan<char> markup)
    {
        SetStyleCore(AnsiStyle.Default);
        lock (_outputLock)
        {
            GetMarkupUnsafe().Write(markup);
        }
        return this;
    }

    /// <summary>
    /// Writes markup text built using an interpolated string handler.
    /// </summary>
    /// <param name="markup">The interpolated handler containing the markup.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance WriteMarkup(ref AnsiMarkupInterpolatedStringHandler markup)
    {
        SetStyleCore(AnsiStyle.Default);
        lock (_outputLock)
        {
            GetMarkupUnsafe().Write(ref markup);
        }
        return this;
    }

    /// <summary>
    /// Writes markup text followed by a line terminator.
    /// </summary>
    /// <param name="markup">The markup to write.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance WriteMarkupLine(string markup)
    {
        WriteMarkup(markup);
        WriteLine();
        return this;
    }

    /// <summary>
    /// Writes markup text built using an interpolated string handler followed by a line terminator.
    /// </summary>
    /// <param name="markup">The interpolated handler containing the markup.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance WriteMarkupLine(ref AnsiMarkupInterpolatedStringHandler markup)
    {
        SetStyleCore(AnsiStyle.Default);
        lock (_outputLock)
        {
            GetMarkupUnsafe().Write(ref markup);
            GetRawOutUnsafe().WriteLine();
        }
        return this;
    }

    /// <summary>
    /// Measures the visible width of a string that contains ANSI escape sequences or XenoAtom markup.
    /// </summary>
    /// <param name="textWithAnsiOrMarkup">The string to measure.</param>
    /// <returns>The visible cell width.</returns>
    public int MeasureStyledWidth(string textWithAnsiOrMarkup)
    {
        ArgumentNullException.ThrowIfNull(textWithAnsiOrMarkup);

        if (textWithAnsiOrMarkup.AsSpan().Contains('\x1b'))
        {
            return AnsiText.GetVisibleWidth(textWithAnsiOrMarkup.AsSpan());
        }

        if (!_isInitialized || _ansiCapabilities is null)
        {
            throw new InvalidOperationException("Terminal is not initialized.");
        }

        using var builder = new AnsiBuilder(textWithAnsiOrMarkup.Length + 16);
        var writer = new AnsiWriter(builder, _ansiCapabilities);
        var customStyles = _customMarkupStyles;
        var formatter = customStyles is null || customStyles.Count == 0
            ? new AnsiMarkup(writer)
            : new AnsiMarkup(writer, customStyles);
        formatter.Write(textWithAnsiOrMarkup.AsSpan());
        return AnsiText.GetVisibleWidth(builder.UnsafeAsSpan());
    }

    /// <summary>
    /// Updates or adds a custom markup style token and invalidates cached markup renderers.
    /// </summary>
    /// <param name="token">The token name (e.g. <c>primary</c>).</param>
    /// <param name="style">The style associated with the token.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance SetMarkupStyle(string token, AnsiStyle style)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var customStyles = _customMarkupStyles;
        if (customStyles is null)
        {
            customStyles = new Dictionary<string, AnsiStyle>(StringComparer.OrdinalIgnoreCase);
            _customMarkupStyles = customStyles;
        }

        customStyles[token] = style;
        Interlocked.Increment(ref _customMarkupStylesRevision);
        return this;
    }

    /// <summary>
    /// Removes a custom markup style token and invalidates cached markup renderers.
    /// </summary>
    /// <param name="token">The token name to remove.</param>
    /// <returns><see langword="true"/> if the token was removed; otherwise <see langword="false"/>.</returns>
    public bool RemoveMarkupStyle(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var customStyles = _customMarkupStyles;
        if (customStyles is null || !customStyles.Remove(token))
        {
            return false;
        }

        Interlocked.Increment(ref _customMarkupStylesRevision);
        return true;
    }

    /// <summary>
    /// Notifies this instance that <see cref="MarkupStyles"/> was mutated in-place and cached markup renderers should be rebuilt.
    /// </summary>
    public void NotifyMarkupStylesChanged()
    {
        ThrowIfDisposed();
        Interlocked.Increment(ref _customMarkupStylesRevision);
    }

    /// <summary>
    /// Ensures multiple ANSI writes are not interleaved with other terminal output.
    /// </summary>
    /// <param name="write">The write callback that receives an <see cref="AnsiWriter"/>.</param>
    public void WriteAtomic(Action<AnsiWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_outputLock)
        {
            write(GetAnsiWriterUnsafe());
        }
    }

    /// <summary>
    /// Ensures multiple text writes are not interleaved with other terminal output.
    /// </summary>
    /// <param name="write">The write callback that receives a <see cref="TextWriter"/>.</param>
    public void WriteAtomic(Action<TextWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_outputLock)
        {
            write(GetRawOutUnsafe());
        }
    }

    /// <summary>
    /// Ensures multiple text writes to standard error are not interleaved with other terminal output.
    /// </summary>
    /// <param name="write">The write callback that receives a <see cref="TextWriter"/>.</param>
    public void WriteErrorAtomic(Action<TextWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_outputLock)
        {
            write(_rawError!);
        }
    }

    /// <summary>
    /// Flushes the underlying backend output (best effort).
    /// </summary>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance Flush()
    {
        lock (_outputLock)
        {
            _backend!.Flush();
        }
        return this;
    }

    /// <summary>
    /// Clears the terminal (best effort).
    /// </summary>
    /// <param name="kind">The clear mode.</param>
    /// <returns>This instance for fluent usage.</returns>
    public TerminalInstance Clear(TerminalClearKind kind = TerminalClearKind.Screen)
    {
        lock (_outputLock)
        {
            _backend!.Clear(kind);
        }
        return this;
    }

    /// <summary>
    /// Enables raw/cbreak mode within a scope and restores the previous mode when disposed.
    /// </summary>
    /// <param name="kind">The raw mode kind (use <see cref="TerminalRawModeKind.CBreak"/> as the portable default for TUIs).</param>
    /// <returns>A scope that restores the previous mode on dispose.</returns>
    /// <remarks>
    /// <see cref="TerminalRawModeKind.CBreak"/> disables canonical input and echo. On Unix it also disables software flow control
    /// (so Ctrl+S/Ctrl+Q are delivered as keys) and disables CR-to-NL translation (so Enter typically yields <c>'\r'</c>).
    /// <see cref="TerminalRawModeKind.Raw"/> is more invasive (Unix <c>cfmakeraw</c>) and can change how newlines are handled.
    /// </remarks>
    public TerminalScope UseRawMode(TerminalRawModeKind kind = TerminalRawModeKind.CBreak) => UseBackendScope(b => b.UseRawMode(kind));

    /// <summary>
    /// Enables the alternate screen buffer within a scope and restores the previous state when disposed (best effort).
    /// </summary>
    /// <returns>A scope that restores the previous state on dispose.</returns>
    public TerminalScope UseAlternateScreen() => UseBackendScope(b => b.UseAlternateScreen());

    /// <summary>
    /// Hides the cursor within a scope and restores the previous state when disposed (best effort).
    /// </summary>
    /// <returns>A scope that restores the previous state on dispose.</returns>
    public TerminalScope HideCursor() => UseBackendScope(b => b.HideCursor());

    /// <summary>
    /// Enables mouse reporting within a scope and restores the previous state when disposed (best effort).
    /// </summary>
    /// <param name="mode">The mouse reporting mode.</param>
    /// <returns>A scope that restores the previous state on dispose.</returns>
    public TerminalScope EnableMouse(TerminalMouseMode mode = TerminalMouseMode.Drag) => UseBackendScope(b => b.EnableMouse(mode));

    /// <summary>
    /// Enables mouse input end-to-end: ensures mouse events are published by the input loop and enables mouse reporting on the backend.
    /// </summary>
    /// <param name="mode">The mouse reporting mode.</param>
    /// <returns>A scope that restores the previous state on dispose.</returns>
    public TerminalScope EnableMouseInput(TerminalMouseMode mode = TerminalMouseMode.Drag)
    {
        var inputScope = UseInputOptionsScope(options =>
        {
            options.EnableMouseEvents = true;
            if (ModeRank(options.MouseMode) < ModeRank(mode))
            {
                options.MouseMode = mode;
            }
        });

        var backendScope = EnableMouse(mode);

        if (inputScope.IsEmpty)
        {
            return backendScope;
        }

        if (backendScope.IsEmpty)
        {
            return inputScope;
        }

        return TerminalScope.Create(() =>
        {
            backendScope.Dispose();
            inputScope.Dispose();
        });
    }

    /// <summary>
    /// Enables bracketed paste within a scope and restores the previous state when disposed (best effort).
    /// </summary>
    /// <returns>A scope that restores the previous state on dispose.</returns>
    public TerminalScope EnableBracketedPaste() => UseBackendScope(b => b.EnableBracketedPaste());

    /// <summary>
    /// Enables bracketed paste end-to-end: ensures the input loop is running and enables bracketed paste on the backend.
    /// </summary>
    /// <returns>A scope that restores the previous state on dispose.</returns>
    public TerminalScope EnableBracketedPasteInput()
    {
        var inputScope = EnsureInputRunningScope();
        var backendScope = EnableBracketedPaste();

        if (inputScope.IsEmpty)
        {
            return backendScope;
        }

        if (backendScope.IsEmpty)
        {
            return inputScope;
        }

        return TerminalScope.Create(() =>
        {
            backendScope.Dispose();
            inputScope.Dispose();
        });
    }

    /// <summary>
    /// Sets the terminal title within a scope and restores the previous title when disposed (best effort).
    /// </summary>
    /// <param name="title">The title to set.</param>
    /// <returns>A scope that restores the previous title on dispose.</returns>
    public TerminalScope UseTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        return UseBackendScope(b => b.UseTitle(title));
    }

    /// <summary>
    /// Enables or disables input echo within a scope and restores the previous state when disposed (best effort).
    /// </summary>
    /// <param name="enabled">Whether echo is enabled.</param>
    /// <returns>A scope that restores the previous state on dispose.</returns>
    public TerminalScope SetInputEcho(bool enabled) => UseBackendScope(b => b.SetInputEcho(enabled));

    private TerminalScope UseBackendScope(Func<ITerminalBackend, TerminalScope> createScope)
    {
        TerminalScope backendScope;
        lock (_outputLock)
        {
            backendScope = createScope(_backend!);
        }

        if (backendScope.IsEmpty)
        {
            return backendScope;
        }

        return TerminalScope.Create(() =>
        {
            lock (_outputLock)
            {
                backendScope.Dispose();
            }
        });
    }

    /// <summary>
    /// Gets a value indicating whether the input loop is currently running.
    /// </summary>
    public bool IsInputRunning => Backend.IsInputRunning;

    /// <summary>
    /// Queues events recovered by an exclusive startup probe, in their original order.
    /// Call before starting input. Readers of the default event stream see these events first.
    /// </summary>
    /// <param name="events">The events captured by the startup probe.</param>
    /// <exception cref="InvalidOperationException">Input is already running or stopping.</exception>
    /// <exception cref="ArgumentNullException">An event in the span is null.</exception>
    public void ReplayStartupInput(ReadOnlySpan<TerminalEvent> events)
    {
        lock (_discoveryLock)
        {
            lock (_defaultInputQueueLock)
            {
                if (_inputStops != 0 || IsInputRunning)
                {
                    throw new InvalidOperationException("Startup input must be replayed before input starts.");
                }
                foreach (var ev in events)
                {
                    ArgumentNullException.ThrowIfNull(ev);
                }
                foreach (var ev in events)
                {
                    _defaultInputQueue.Enqueue(ev);
                }
            }
        }
    }

    /// <summary>
    /// Starts the input loop (idempotent).
    /// </summary>
    /// <remarks>A native input worker that is still stopping completes its cleanup before restarting.</remarks>
    /// <param name="options">Optional input options.</param>
    public void StartInput(TerminalInputOptions? options = null)
    {
        var effectiveOptions = options is null ? CreateDefaultInputOptions() : CopyInputOptions(options);
        NormalizeInputOptions(effectiveOptions);
        lock (_discoveryLock)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (_inputStops != 0)
            {
                return;
            }

            Volatile.Write(ref _inputOptions, CopyInputOptions(effectiveOptions));
            var backend = Backend;
            backend.StartInput(effectiveOptions);
            if (_discovery is null && Options.Graphics.DiscoverOnInputStart &&
                !TerminalGraphicsDetector.IsProbingDisabled(Options.Graphics) && backend.IsInputRunning &&
                backend is ITerminalGraphicsProbeBackend { SupportsVtGraphicsReplies: true })
            {
                _discoveryCancellation = new CancellationTokenSource();
                var token = _discoveryCancellation.Token;
                _discovery = Task.Run(() => DiscoverCapabilitiesAsync(token));
            }
        }
    }

    internal async ValueTask<TerminalGraphicsProbeResult?> SendGraphicsProbeAsync(
        ITerminalGraphicsProbeBackend backend, CancellationToken cancellationToken,
        TerminalProbeKind kind = TerminalProbeKind.Full)
    {
        var timeout = Options.Graphics.ProbeTimeout;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        TimeSpan Remaining() => timeout == Timeout.InfiniteTimeSpan
            ? timeout : TimeSpan.FromTicks(Math.Max(0, (timeout - System.Diagnostics.Stopwatch.GetElapsedTime(start)).Ticks));

        var coordinator = backend.GraphicsProbeCoordinator;
        Task ready;
        long generation;
        lock (_discoveryLock)
        {
            if (_isDisposed || _inputStops != 0 || !Backend.IsInputRunning)
            {
                return null;
            }
            ready = backend.VtInputReady;
            generation = coordinator.InputGeneration;
        }

        try
        {
            await ready.WaitAsync(Remaining(), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var resizeRetries = 0;
        while (true)
        {
            // Keep output acquisition cancellable, including when StopInput is called inside WriteAtomic.
            var delay = 1;
            while (!_outputLock.TryEnter())
            {
                var remaining = Remaining();
                if (remaining == TimeSpan.Zero || !coordinator.IsCurrentInput(generation))
                {
                    return null;
                }

                var interval = TimeSpan.FromMilliseconds(delay);
                if (remaining != Timeout.InfiniteTimeSpan && remaining < interval)
                {
                    interval = remaining;
                }
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                delay = Math.Min(delay * 2, 32);
            }

            Task? conflict;
            TaskCompletionSource? writing = null;
            ValueTask<TerminalGraphicsProbeResult?> pending = default;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = Remaining();
                if (timeout != TimeSpan.Zero && remaining == TimeSpan.Zero)
                {
                    return null;
                }

                // Reserve the write before stop can begin. A request waiting
                // for output must never migrate to a new input session.
                lock (_discoveryLock)
                {
                    if (_isDisposed || _inputStops != 0 || !Backend.IsInputRunning ||
                        !coordinator.IsCurrentInput(generation) || !ReferenceEquals(ready, backend.VtInputReady))
                    {
                        return null;
                    }

                    remaining = Remaining();
                    if (timeout != TimeSpan.Zero && remaining == TimeSpan.Zero)
                    {
                        return null;
                    }
                    conflict = coordinator.GetConflictingRequest(kind);
                    if (conflict is null)
                    {
                        writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _probeWrite = writing;
                    }
                }

                if (writing is not null)
                {
                    // This call writes synchronously, then returns the independently
                    // owned reply task. Do not hold the lifecycle lock during I/O.
                    TerminalSize? geometrySize = kind == TerminalProbeKind.SynchronizedOutput ? null : Backend.GetSize();
                    if (geometrySize is { } size)
                    {
                        coordinator.ObservePixelGeometrySize(size);
                    }
                    var geometryVersion = coordinator.PixelGeometryVersion;
                    pending = coordinator.QuerySupportAsync(backend, remaining, cancellationToken, kind,
                        reply => UpdateGraphicsCapabilities(reply, geometryVersion, geometrySize));
                }
            }
            finally
            {
                if (writing is not null)
                {
                    lock (_discoveryLock)
                    {
                        _probeWrite = null;
                        writing.TrySetResult();
                    }
                }
                _outputLock.Exit();
            }

            if (conflict is null)
            {
                var result = await pending.ConfigureAwait(false);
                var remaining = Remaining();
                if (kind != TerminalProbeKind.PixelMetrics || result is not { PixelMetrics: null } ||
                    !coordinator.AwaitingResizedGeometry || remaining == TimeSpan.Zero || resizeRetries >= 3)
                {
                    return result;
                }

                // Retry a temporarily outdated geometry reply without extending
                // the original timeout or sending another query before DA1.
                var interval = TimeSpan.FromMilliseconds(25 * ++resizeRetries);
                if (remaining != Timeout.InfiniteTimeSpan && remaining < interval)
                {
                    interval = remaining;
                }
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await conflict.WaitAsync(Remaining(), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }
    }

    private async Task DiscoverCapabilitiesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Graphics.RefreshCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Input initialization failed or discovery was canceled.
        }
    }

    private async Task StopDiscoveryAsync()
    {
        Task? pending;
        CancellationTokenSource? cancellation;
        lock (_discoveryLock)
        {
            pending = _discovery;
            cancellation = _discoveryCancellation;
            _discovery = null;
            _discoveryCancellation = null;
        }

        if (cancellation is not null)
        {
            using (cancellation)
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
                await pending!.ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stops the input loop and disposes any input resources (idempotent).
    /// </summary>
    /// <remarks>Any in-flight probe write completes before input stops. Cancellation may end the wait for the native worker, which remains responsible for cleanup.</remarks>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task StopInputAsync(CancellationToken cancellationToken = default)
    {
        Task? writing;
        lock (_discoveryLock)
        {
            _inputStops++;
            writing = _probeWrite?.Task;
        }

        try
        {
            if (writing is not null)
            {
                // Keep the decoder alive until any reserved query has been sent.
                await writing.ConfigureAwait(false);
            }
            try
            {
                await StopDiscoveryAsync().ConfigureAwait(false);
            }
            finally
            {
                await Backend.StopInputAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_discoveryLock)
            {
                try
                {
                    Volatile.Write(ref _inputOptions, null);
                    lock (_defaultInputQueueLock)
                    {
                        _defaultInputQueue.Clear();
                        ResetDoubleClickState();
                    }

                    // Drain any remaining default-stream events before allowing another input start.
                    while (Backend.TryReadEvent(out _))
                    {
                    }
                }
                finally
                {
                    _inputStops--;
                }
            }
        }
    }

    private TerminalScope EnsureInputRunningScope()
    {
        if (Backend.IsInputRunning)
        {
            return TerminalScope.Empty;
        }

        StartInput();
        return TerminalScope.Create(() => StopInputAsync(CancellationToken.None).GetAwaiter().GetResult());
    }

    private TerminalScope UseInputOptionsScope(Action<TerminalInputOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var wasRunning = Backend.IsInputRunning;
        var previous = Volatile.Read(ref _inputOptions);
        var updated = previous is null ? CreateDefaultInputOptions() : CopyInputOptions(previous);

        configure(updated);
        NormalizeInputOptions(updated);

        if (!wasRunning)
        {
            StartInput(updated);
            return TerminalScope.Create(() => StopInputAsync(CancellationToken.None).GetAwaiter().GetResult());
        }

        StartInput(updated);

        return TerminalScope.Create(() =>
        {
            if (Backend.IsInputRunning && previous is not null)
            {
                StartInput(previous);
            }
        });
    }

    /// <summary>
    /// Reads terminal input events as an async stream.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>An async stream of terminal events.</returns>
    /// <remarks>
    /// When <see cref="TerminalOptions.ImplicitStartInput"/> is enabled, this method starts the input loop automatically.
    /// </remarks>
    public IAsyncEnumerable<TerminalEvent> ReadEventsAsync(CancellationToken cancellationToken = default)
    {
        if (!Backend.IsInputRunning && Options.ImplicitStartInput)
        {
            StartInput();
        }

        return ReadEventsFromDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Tries to read a single event without awaiting.
    /// </summary>
    /// <param name="ev">When this method returns <see langword="true"/>, contains the event.</param>
    /// <returns><see langword="true"/> when an event was available; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// When <see cref="TerminalOptions.ImplicitStartInput"/> is enabled, this method starts the input loop automatically.
    /// </remarks>
    public bool TryReadEvent(out TerminalEvent ev)
    {
        if (!Backend.IsInputRunning && Options.ImplicitStartInput)
        {
            StartInput();
        }

        while (TryReadDefaultEvent(out ev))
        {
            if (ShouldPublishEvent(ev))
            {
                return true;
            }
        }

        ev = null!;
        return false;
    }

    /// <summary>
    /// Reads the next event asynchronously.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The next terminal event.</returns>
    /// <remarks>
    /// When <see cref="TerminalOptions.ImplicitStartInput"/> is enabled, this method starts the input loop automatically.
    /// </remarks>
    public ValueTask<TerminalEvent> ReadEventAsync(CancellationToken cancellationToken = default)
    {
        if (!Backend.IsInputRunning && Options.ImplicitStartInput)
        {
            StartInput();
        }

        return ReadEventFilteredAsync(cancellationToken);
    }

    /// <summary>
    /// Gets a value indicating whether a key event is available on the default input stream.
    /// </summary>
    public bool KeyAvailable
    {
        get
        {
            if (!Backend.IsInputRunning && Options.ImplicitStartInput)
            {
                StartInput();
            }

            if (!TryPeekDefaultEvent(out var ev))
            {
                return false;
            }

            return ev is TerminalKeyEvent;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether Ctrl+C / Ctrl+Break are treated as regular key input (best effort).
    /// </summary>
    /// <remarks>
    /// This is similar to <see cref="Console.TreatControlCAsInput"/>.
    /// </remarks>
    public bool TreatControlCAsInput
    {
        get => Options.TreatControlCAsInput;
        set
        {
            Options.TreatControlCAsInput = value;
            if (Backend.IsInputRunning)
            {
                var current = Volatile.Read(ref _inputOptions) ?? CreateDefaultInputOptions();
                var updated = CopyInputOptions(current);
                updated.TreatControlCAsInput = value;
                NormalizeInputOptions(updated);
                StartInput(updated);
            }
        }
    }

    /// <summary>
    /// Reads the next key from the default input stream.
    /// </summary>
    public TerminalKeyInfo ReadKey(bool intercept = false) => ReadKey(new TerminalReadKeyOptions { Intercept = intercept });

    /// <summary>
    /// Reads the next key from the default input stream.
    /// </summary>
    public TerminalKeyInfo ReadKey(TerminalReadKeyOptions? options = null)
        => ReadKeyAsync(options, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Reads the next key from the default input stream.
    /// </summary>
    public ValueTask<TerminalKeyInfo> ReadKeyAsync(bool intercept, CancellationToken cancellationToken = default)
        => ReadKeyAsync(new TerminalReadKeyOptions { Intercept = intercept }, cancellationToken);

    /// <summary>
    /// Reads the next key from the default input stream.
    /// </summary>
    public async ValueTask<TerminalKeyInfo> ReadKeyAsync(TerminalReadKeyOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new TerminalReadKeyOptions();

        if (!Backend.IsInputRunning)
        {
            if (Options.ImplicitStartInput)
            {
                StartInput();
            }
            else
            {
                throw new InvalidOperationException("Terminal input is not running. Call Terminal.StartInput(...) first, or enable TerminalOptions.ImplicitStartInput.");
            }
        }

        using var _noEchoScope = SetInputEcho(enabled: false);

        while (true)
        {
            TerminalEvent ev;
            try
            {
                ev = await ReadEventAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
                throw new InvalidOperationException("Terminal input completed.");
            }
            cancellationToken.ThrowIfCancellationRequested();

            switch (ev)
            {
                case TerminalSignalEvent:
                    if (!TreatControlCAsInput)
                    {
                        throw new OperationCanceledException("ReadKey interrupted by terminal signal.");
                    }
                    break;

                case TerminalKeyEvent key:
                    if (!options.Intercept)
                    {
                        EchoKey(key);
                    }

                    return new TerminalKeyInfo(key.Key, key.Char ?? '\0', key.Modifiers);
            }
        }
    }

    /// <summary>
    /// Reads a line of text from the terminal using terminal input events.
    /// </summary>
    /// <param name="options">Optional read options.</param>
    /// <returns>The line read from the terminal, or <see langword="null"/> if input completed.</returns>
    public string? ReadLine(TerminalReadLineOptions? options = null)
        => ReadLineAsync(options, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Reads a line of text from the terminal using terminal input events.
    /// </summary>
    /// <param name="options">Optional read options.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The line read from the terminal, or <see langword="null"/> if input completed.</returns>
    public async ValueTask<string?> ReadLineAsync(TerminalReadLineOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new TerminalReadLineOptions();

        if (!Backend.IsInputRunning)
        {
            if (Options.ImplicitStartInput)
            {
                StartInput();
            }
            else
            {
                throw new InvalidOperationException("Terminal input is not running. Call Terminal.StartInput(...) first, or enable TerminalOptions.ImplicitStartInput.");
            }
        }

        using var _inputOptionsScope = EnsureInputOptionsForReadLine(options);
        using var _noEchoScope = SetInputEcho(enabled: false);
        using var _pasteScope = options.EnableBracketedPaste ? EnableBracketedPaste() : TerminalScope.Empty;
        using var _mouseScope = options.EnableMouseEditing && Capabilities.SupportsMouse && !Capabilities.IsOutputRedirected
            ? EnableMouse(TerminalMouseMode.Move)
            : TerminalScope.Empty;
        if ((!_pasteScope.IsEmpty || !_mouseScope.IsEmpty) && !Capabilities.IsOutputRedirected)
        {
            Flush();
        }

        if (!options.EnableEditing || Capabilities.IsOutputRedirected || !Capabilities.SupportsCursorPositionSet)
        {
            return await ReadLineSimpleAsync(options, cancellationToken).ConfigureAwait(false);
        }

        return await ReadLineEditorAsync(options, cancellationToken).ConfigureAwait(false);
    }

    private TerminalScope EnsureInputOptionsForReadLine(TerminalReadLineOptions options)
    {
        if (!Backend.IsInputRunning)
        {
            return TerminalScope.Empty;
        }

        var needsMouse = (options.EnableMouseEditing || options.MouseHandler is not null) && Capabilities.SupportsMouse && !Capabilities.IsOutputRedirected;
        var needsCtrlAsInput = Capabilities.SupportsRawMode && !Capabilities.IsInputRedirected;

        if (!needsMouse && !needsCtrlAsInput)
        {
            return TerminalScope.Empty;
        }

        var current = Volatile.Read(ref _inputOptions);
        if (current is null)
        {
            return TerminalScope.Empty;
        }

        var updated = CopyInputOptions(current);
        var changed = false;

        if (needsMouse)
        {
            if (!updated.EnableMouseEvents)
            {
                updated.EnableMouseEvents = true;
                changed = true;
            }

            if (ModeRank(updated.MouseMode) < ModeRank(TerminalMouseMode.Move))
            {
                updated.MouseMode = TerminalMouseMode.Move;
                changed = true;
            }
        }

        if (needsCtrlAsInput && !updated.TreatControlCAsInput)
        {
            updated.TreatControlCAsInput = true;
            changed = true;
        }

        if (!changed)
        {
            return TerminalScope.Empty;
        }

        StartInput(updated);

        return TerminalScope.Create(() =>
        {
            if (Backend.IsInputRunning)
            {
                StartInput(current);
            }
        });
    }

    private static int ModeRank(TerminalMouseMode mode) => mode switch
    {
        TerminalMouseMode.Off => 0,
        TerminalMouseMode.Clicks => 1,
        TerminalMouseMode.Drag => 2,
        _ => 3,
    };

    private static TerminalInputOptions CopyInputOptions(TerminalInputOptions options)
    {
        return new TerminalInputOptions
        {
            EnableMouseEvents = options.EnableMouseEvents,
            MouseMode = options.MouseMode,
            TreatControlCAsInput = options.TreatControlCAsInput,
            CaptureCtrlC = options.CaptureCtrlC,
            CaptureCtrlBreak = options.CaptureCtrlBreak,
        };
    }

    private TerminalInputOptions CreateDefaultInputOptions()
    {
        var options = new TerminalInputOptions
        {
            EnableMouseEvents = false,
            MouseMode = TerminalMouseMode.Off,
            TreatControlCAsInput = Options.TreatControlCAsInput,
            CaptureCtrlC = true,
            CaptureCtrlBreak = true,
        };

        NormalizeInputOptions(options);
        return options;
    }

    private static void NormalizeInputOptions(TerminalInputOptions options)
    {
        if (options.TreatControlCAsInput)
        {
            options.CaptureCtrlC = false;
            options.CaptureCtrlBreak = false;
        }
    }

    private bool ShouldPublishEvent(TerminalEvent ev)
    {
        var options = Volatile.Read(ref _inputOptions);
        if (options is null)
        {
            return true;
        }

        return ev switch
        {
            TerminalMouseEvent mouse => ShouldPublishMouseEvent(mouse, options),
            _ => true,
        };
    }

    private static bool ShouldPublishMouseEvent(TerminalMouseEvent mouse, TerminalInputOptions options)
    {
        if (!options.EnableMouseEvents)
        {
            return false;
        }

        return options.MouseMode switch
        {
            TerminalMouseMode.Off => false,
            TerminalMouseMode.Clicks => mouse.Kind is TerminalMouseKind.Down or TerminalMouseKind.Up or TerminalMouseKind.DoubleClick or TerminalMouseKind.Wheel,
            TerminalMouseMode.Drag => mouse.Kind is TerminalMouseKind.Down or TerminalMouseKind.Up or TerminalMouseKind.DoubleClick or TerminalMouseKind.Wheel or TerminalMouseKind.Drag,
            _ => true,
        };
    }

    private async IAsyncEnumerable<TerminalEvent> ReadEventsFromDefaultAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TerminalEvent ev;
            try
            {
                ev = await ReadEventAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
                yield break;
            }

            yield return ev;
        }
    }

    private async ValueTask<TerminalEvent> ReadEventFilteredAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var ev = await ReadDefaultEventAsync(cancellationToken).ConfigureAwait(false);
            if (ShouldPublishEvent(ev))
            {
                return ev;
            }
        }
    }

    private bool TryReadDefaultEvent(out TerminalEvent ev)
    {
        lock (_defaultInputQueueLock)
        {
            if (_defaultInputQueue.Count > 0)
            {
                ev = _defaultInputQueue.Dequeue();
                return true;
            }
        }

        if (!Backend.TryReadEvent(out ev))
        {
            return false;
        }

        EnqueueSynthesizedMouseEventsAfterReturn(ev);
        return true;
    }

    private bool TryPeekDefaultEvent(out TerminalEvent ev)
    {
        while (true)
        {
            lock (_defaultInputQueueLock)
            {
                if (_defaultInputQueue.Count > 0)
                {
                    ev = _defaultInputQueue.Peek();
                    return true;
                }
            }

            if (!Backend.TryReadEvent(out ev))
            {
                ev = null!;
                return false;
            }

            if (!ShouldPublishEvent(ev))
            {
                continue;
            }

            lock (_defaultInputQueueLock)
            {
                _defaultInputQueue.Enqueue(ev);
                EnqueueSynthesizedMouseEventsUnsafe(ev);
            }
        }
    }

    private async ValueTask<TerminalEvent> ReadDefaultEventAsync(CancellationToken cancellationToken)
    {
        lock (_defaultInputQueueLock)
        {
            if (_defaultInputQueue.Count > 0)
            {
                return _defaultInputQueue.Dequeue();
            }
        }

        var ev = await Backend.ReadEventAsync(cancellationToken).ConfigureAwait(false);
        EnqueueSynthesizedMouseEventsAfterReturn(ev);
        return ev;
    }

    private void EnqueueSynthesizedMouseEventsAfterReturn(TerminalEvent ev)
    {
        lock (_defaultInputQueueLock)
        {
            EnqueueSynthesizedMouseEventsUnsafe(ev);
        }
    }

    private void EnqueueSynthesizedMouseEventsUnsafe(TerminalEvent ev)
    {
        if (ev is not TerminalMouseEvent { Kind: TerminalMouseKind.Down } mouse)
        {
            return;
        }

        var options = Volatile.Read(ref _inputOptions);
        if (options is null || !options.EnableMouseEvents || options.MouseMode == TerminalMouseMode.Off)
        {
            return;
        }

        if (mouse.Button == TerminalMouseButton.None || mouse.Button == TerminalMouseButton.Wheel)
        {
            return;
        }

        const int doubleClickThresholdMs = 500;
        const int doubleClickMaxDistanceCells = 1;

        var now = Environment.TickCount64;
        var isDoubleClick =
            _lastMouseDownTick >= 0
            && unchecked(now - _lastMouseDownTick) <= doubleClickThresholdMs
            && mouse.Button == _lastMouseDownButton
            && Math.Abs(mouse.X - _lastMouseDownX) <= doubleClickMaxDistanceCells
            && Math.Abs(mouse.Y - _lastMouseDownY) <= doubleClickMaxDistanceCells;

        _lastMouseDownTick = now;
        _lastMouseDownX = mouse.X;
        _lastMouseDownY = mouse.Y;
        _lastMouseDownButton = mouse.Button;

        if (!isDoubleClick)
        {
            return;
        }

        _defaultInputQueue.Enqueue(new TerminalMouseEvent
        {
            X = mouse.X,
            Y = mouse.Y,
            Button = mouse.Button,
            Kind = TerminalMouseKind.DoubleClick,
            Modifiers = mouse.Modifiers,
            WheelDelta = 0,
        });
    }

    private void ResetDoubleClickState()
    {
        _lastMouseDownTick = -1;
        _lastMouseDownX = -1;
        _lastMouseDownY = -1;
        _lastMouseDownButton = TerminalMouseButton.None;
    }

    private void EchoKey(TerminalKeyEvent key)
    {
        if (key.Key == TerminalKey.Enter)
        {
            WriteLine();
            return;
        }

        if (key.Key == TerminalKey.Backspace)
        {
            WriteAtomic(static (TextWriter w) => w.Write("\b \b"));
            return;
        }

        if (key.Char is { } c && !char.IsControl(c))
        {
            WriteAtomic(w => w.Write(c));
        }
    }

    private void SetStyleCore(AnsiStyle style)
    {
        var capture = GetActiveCapture();
        var previous = capture?.Style ?? _style;
        var next = style.ResolveMissingFrom(previous);
        lock (_outputLock)
        {
            if (_writerUnsafe is null || _ansiCapabilities is null)
            {
                throw new InvalidOperationException("Terminal is not initialized.");
            }

            if (Capabilities.AnsiEnabled)
            {
                GetAnsiWriterUnsafe().StyleTransition(previous, next);
            }
            else
            {
                ApplyColorFallback(next);
            }
        }

        if (capture is not null)
        {
            capture.Style = next;
        }
        else
        {
            _style = next;
        }
    }

    /// <summary>
    /// Captures the terminal output of this instance performed on the current thread into the provided <see cref="AnsiBuilder"/>.
    /// </summary>
    /// <remarks>
    /// This is primarily useful for scenarios that need to interleave regular terminal output with an inline
    /// "live" region (e.g. a terminal UI host), so that writes can be replayed above the live region in a single
    /// atomic operation.
    /// <para>
    /// Only output of this instance is captured: output of other instances on the same thread still goes to their own backend.
    /// Captures on one thread must be ended in reverse order of creation.
    /// </para>
    /// </remarks>
    /// <param name="builder">The builder receiving the captured ANSI/text output.</param>
    /// <returns>A scope that ends the capture when disposed.</returns>
    public TerminalOutputCaptureScope CaptureOutput(AnsiBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!_isInitialized || _ansiCapabilities is null)
        {
            throw new InvalidOperationException("Terminal is not initialized.");
        }

        return new TerminalOutputCaptureScope(this, builder);
    }

    /// <summary>
    /// Returns the innermost capture of the current thread that targets this instance, or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Captures are stored per thread, so a capture started on another instance can be the innermost one.
    /// Walking the chain keeps output of this instance going to its own capture, and output of other instances out of it.
    /// </remarks>
    private OutputCaptureContext? GetActiveCapture()
    {
        for (var capture = _outputCapture; capture is not null; capture = capture.Previous)
        {
            if (ReferenceEquals(capture.Owner, this))
            {
                return capture;
            }
        }

        return null;
    }

    private TextWriter GetRawOutUnsafe()
        => GetActiveCapture()?.RawOut ?? _rawOut ?? throw new InvalidOperationException("Terminal is not initialized.");

    private AnsiWriter GetAnsiWriterUnsafe()
        => GetActiveCapture()?.Writer ?? _writerUnsafe ?? throw new InvalidOperationException("Terminal is not initialized.");

    private AnsiMarkup GetMarkupUnsafe()
    {
        if (!_isInitialized || _writerUnsafe is null)
        {
            throw new InvalidOperationException("Terminal is not initialized.");
        }

        var customStyles = _customMarkupStyles;
        var customStylesRevision = Volatile.Read(ref _customMarkupStylesRevision);
        var customStylesCount = customStyles?.Count ?? 0;

        var capture = GetActiveCapture();
        if (capture is not null)
        {
            return capture.GetMarkup(customStylesRevision, customStyles, customStylesCount);
        }

        if (_markupUnsafe is null
            || _markupUnsafeCustomStylesRevision != customStylesRevision
            || !ReferenceEquals(_markupUnsafeCustomStyles, customStyles)
            || _markupUnsafeCustomStylesCount != customStylesCount)
        {
            _markupUnsafe = CreateMarkupUnsafe(_writerUnsafe, customStyles);
            _markupUnsafeCustomStylesRevision = customStylesRevision;
            _markupUnsafeCustomStyles = customStyles;
            _markupUnsafeCustomStylesCount = customStylesCount;
        }

        return _markupUnsafe;
    }

    private static AnsiMarkup CreateMarkupUnsafe(AnsiWriter writer, Dictionary<string, AnsiStyle>? customStyles)
    {
        if (customStyles is null || customStyles.Count == 0)
        {
            return new AnsiMarkup(writer);
        }

        return new AnsiMarkup(writer, customStyles);
    }

    private sealed class OutputCaptureContext
    {
        private AnsiMarkup _markup;
        private int _customStylesRevision;
        private Dictionary<string, AnsiStyle>? _customStyles;
        private int _customStylesCount;

        public OutputCaptureContext(TerminalInstance owner, OutputCaptureContext? previous, AnsiBuilder builder, AnsiCapabilities capabilities, AnsiStyle initialStyle, int customStylesRevision, Dictionary<string, AnsiStyle>? customStyles, int customStylesCount)
        {
            Owner = owner;
            Previous = previous;
            Builder = builder;
            RawOut = new AnsiBuilderTextWriter(builder);
            Writer = new AnsiWriter(builder, capabilities);

            _markup = CreateMarkupUnsafe(Writer, customStyles);
            _customStylesRevision = customStylesRevision;
            _customStyles = customStyles;
            _customStylesCount = customStylesCount;
            Style = initialStyle;
        }

        /// <summary>The instance whose output this capture receives.</summary>
        public TerminalInstance Owner { get; }
        /// <summary>The capture that was active on the thread when this one started.</summary>
        public OutputCaptureContext? Previous { get; }
        public AnsiBuilder Builder { get; }
        public TextWriter RawOut { get; }
        public AnsiWriter Writer { get; }
        public AnsiStyle Style { get; set; }

        public AnsiMarkup GetMarkup(int customStylesRevision, Dictionary<string, AnsiStyle>? customStyles, int customStylesCount)
        {
            if (_customStylesRevision != customStylesRevision
                || !ReferenceEquals(_customStyles, customStyles)
                || _customStylesCount != customStylesCount)
            {
                _markup = CreateMarkupUnsafe(Writer, customStyles);
                _customStylesRevision = customStylesRevision;
                _customStyles = customStyles;
                _customStylesCount = customStylesCount;
            }

            return _markup;
        }
    }

    /// <summary>
    /// A scope that captures terminal output for the current thread.
    /// </summary>
    public readonly struct TerminalOutputCaptureScope : IDisposable
    {
        private readonly OutputCaptureContext? _previous;
        private readonly OutputCaptureContext? _context;
        private readonly TerminalInstance _terminal;

        internal TerminalOutputCaptureScope(TerminalInstance terminal, AnsiBuilder builder)
        {
            _terminal = terminal;
            _previous = _outputCapture;
            builder.Clear();

            var customStyles = terminal._customMarkupStyles;
            _context = new OutputCaptureContext(
                terminal,
                _previous,
                builder,
                terminal._ansiCapabilities!,
                terminal._style,
                Volatile.Read(ref terminal._customMarkupStylesRevision),
                customStyles,
                customStyles?.Count ?? 0);
            _outputCapture = _context;
        }

        /// <summary>
        /// Gets the builder receiving the captured output.
        /// </summary>
        public AnsiBuilder Builder => _context?.Builder ?? throw new InvalidOperationException("No active capture.");

        /// <summary>
        /// Gets a span over the captured content.
        /// </summary>
        public ReadOnlySpan<char> GetCapturedSpan() => Builder.UnsafeAsSpan();

        /// <summary>
        /// Gets a value indicating whether any output has been captured.
        /// </summary>
        public bool HasOutput => Builder.Length > 0;

        /// <summary>
        /// Ends the capture.
        /// </summary>
        public void Dispose()
        {
            _outputCapture = _previous;
        }
    }

    private void ApplyColorFallback(AnsiStyle style)
    {
        // Best-effort fallback for environments where ANSI styling is disabled.
        // Only foreground/background colors are applied (decorations are ignored).
        if (style.Foreground is { } fg)
        {
            if (fg.Kind == AnsiColorKind.Default)
            {
                Backend.ResetColors();
            }
            else
            {
                Backend.SetForegroundColor(fg);
            }
        }

        if (style.Background is { } bg)
        {
            if (bg.Kind == AnsiColorKind.Default)
            {
                Backend.ResetColors();
            }
            else
            {
                Backend.SetBackgroundColor(bg);
            }
        }
    }

    private ITerminalBackend CreateDefaultBackend()
    {
        if (Console.IsOutputRedirected && VirtualTerminalBackend.TryDetectKnownCapabilities(out var known))
        {
            return new VirtualTerminalBackend(capabilities: known, initialSize: new(180, 100));
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsConsoleTerminalBackend();
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return new Backends.UnixTerminalBackend(_outputLock);
        }

        throw new PlatformNotSupportedException("This platform is not supported by XenoAtom.Terminal.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (_isDisposed)
        {
            throw new ObjectDisposedException(nameof(TerminalInstance));
        }
    }

    /// <summary>
    /// Disposes this terminal instance and its backend (best effort).
    /// </summary>
    public void Dispose()
    {
        Task? writing;
        lock (_discoveryLock)
        {
            if (_isDisposed)
            {
                return;
            }
            _isDisposed = true;
            writing = _probeWrite?.Task;
        }
        Terminal.UntrackStandaloneInstance(this);
        writing?.GetAwaiter().GetResult();
        try
        {
            try
            {
                StopDiscoveryAsync().GetAwaiter().GetResult();
            }
            finally
            {
                _backend?.Dispose();
            }
        }
        catch
        {
            // Best-effort
        }
    }
}
