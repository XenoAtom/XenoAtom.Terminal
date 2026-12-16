// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.Versioning;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using XenoAtom.Ansi;
using XenoAtom.Terminal.Internal;
using XenoAtom.Terminal.Internal.Unix;

namespace XenoAtom.Terminal.Backends;

/// <summary>
/// Unix terminal backend using POSIX APIs (termios + poll/read) and VT sequences for output features.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal sealed class UnixTerminalBackend : ITerminalBackend, ITerminalGraphicsProbeBackend
{
    private readonly Lock _inputLock = new();
    private readonly Lock _termiosLock = new();
    private readonly TerminalEventBroadcaster _events = new();
    private readonly TerminalGraphicsProbeCoordinator _graphicsProbeCoordinator = new();
    private readonly TerminalKeyboardProbeCoordinator _keyboardProbeCoordinator = new();
    private readonly Lock _cursorPositionLock = new();

    private readonly Func<AnsiCursorPosition, bool> _cursorPositionReportHandler;
    private TaskCompletionSource<TerminalPosition>? _cursorPositionRequest;

    private TerminalOptions? _options;
    private TerminalInputOptions? _inputOptions;
    private AnsiWriter _ansi = null!;
    private UnixClipboard.Provider _clipboardProvider;

    private Task? _inputTask;
    private CancellationTokenSource? _inputCts;

    private bool _hasSavedInputTermios;
    private LibC.termios_linux _savedInputTermiosLinux;
    private LibC.termios_macos _savedInputTermiosMac;

    private TerminalSize _lastPublishedResizeSize;

    private int _altScreenRefCount;
    private int _hideCursorRefCount;
    private bool _cursorVisible = true;

    private TerminalMouseMode _mouseMode;
    private int _mouseRefCount;

    private bool _bracketedPasteEnabled;
    private int _bracketedPasteRefCount;

    private bool? _kittyKeyboardSupported;
    private bool _kittyKeyboardEnabled;

    private string _title = string.Empty;

    private ConsoleCancelEventHandler? _cancelKeyPressHandler;
    private bool _isCancelKeyPressHooked;

    public UnixTerminalBackend()
    {
        _cursorPositionReportHandler = OnCursorPositionReport;
    }

    /// <inheritdoc />
    public TerminalCapabilities Capabilities { get; private set; } = new TerminalCapabilities
    {
        AnsiEnabled = false,
        ColorLevel = TerminalColorLevel.None,
        SupportsOsc8Links = false,
        SupportsAlternateScreen = false,
        SupportsCursorVisibility = false,
        SupportsMouse = false,
        SupportsBracketedPaste = false,
        SupportsPrivateModes = false,
        SupportsRawMode = false,
        SupportsCursorPositionGet = false,
        SupportsCursorPositionSet = false,
        SupportsClipboard = false,
        SupportsClipboardGet = false,
        SupportsClipboardSet = false,
        SupportsClipboardFormatsGet = false,
        SupportsClipboardFormatsSet = false,
        SupportsOsc52Clipboard = false,
        SupportsTitleGet = true,
        SupportsTitleSet = false,
        SupportsWindowSize = false,
        SupportsWindowSizeSet = false,
        SupportsBufferSize = false,
        SupportsBufferSizeSet = false,
        SupportsBeep = false,
        IsOutputRedirected = true,
        IsInputRedirected = true,
        TerminalName = "Unix",
    };

    /// <inheritdoc />
    public TextWriter Out { get; private set; } = TextWriter.Null;

    /// <inheritdoc />
    public TextWriter Error { get; private set; } = TextWriter.Null;

    /// <inheritdoc />
    public void Initialize(TerminalOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;

        if (options.PreferUtf8Output)
        {
            try
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                Console.OutputEncoding = utf8NoBom;
                Console.InputEncoding = utf8NoBom;
            }
            catch
            {
                // Best-effort.
            }
        }

        Out = Console.Out;
        Error = Console.Error;

        var isOutputRedirected = Console.IsOutputRedirected || LibC.isatty(LibC.STDOUT_FILENO) != 1;
        var isInputRedirected = Console.IsInputRedirected || LibC.isatty(LibC.STDIN_FILENO) != 1;

        var term = Environment.GetEnvironmentVariable("TERM") ?? string.Empty;
        var termProgram = Environment.GetEnvironmentVariable("TERM_PROGRAM") ?? string.Empty;
        var terminalName = !string.IsNullOrEmpty(termProgram) ? termProgram : (!string.IsNullOrEmpty(term) ? term : "Unix");

        var ansiEnabled = options.ForceAnsi || (!isOutputRedirected && !string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase));
        var terminfo = UnixTerminfo.TryLoad(term, out var loadedTerminfo) ? loadedTerminfo : null;

        var detectedColor = ansiEnabled ? DetectColorLevel(term, terminfo) : TerminalColorLevel.None;
        var colorLevel = ansiEnabled ? MinColorLevel(detectedColor, options.PreferredColorLevel) : TerminalColorLevel.None;

        if (options.RespectNoColor && !options.ForceAnsi && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
        {
            colorLevel = TerminalColorLevel.None;
        }

        var supportsOsc8 = ansiEnabled && !string.Equals(term, "linux", StringComparison.OrdinalIgnoreCase);

        var hasClipboardProvider = UnixClipboard.TryDetectProvider(out _clipboardProvider);
        var supportsOsc52Clipboard = ansiEnabled && !isOutputRedirected && !string.Equals(term, "linux", StringComparison.OrdinalIgnoreCase);
        var supportsClipboardGet = hasClipboardProvider && _clipboardProvider.SupportsText;
        var supportsClipboardSet = (hasClipboardProvider && _clipboardProvider.SupportsText) || supportsOsc52Clipboard;
        var supportsClipboardFormatsGet = hasClipboardProvider && _clipboardProvider.SupportsFormats;
        var supportsClipboardFormatsSet = hasClipboardProvider && _clipboardProvider.SupportsFormats;

        var supportsAlternateScreen = ansiEnabled && !isOutputRedirected;
        var supportsCursorVisibility = ansiEnabled && !isOutputRedirected;
        var supportsCursorPositionSet = !isOutputRedirected;

        if (terminfo is not null)
        {
            supportsAlternateScreen &= terminfo.SupportsAlternateScreen;
            supportsCursorVisibility &= terminfo.SupportsCursorVisibility;
            supportsCursorPositionSet &= terminfo.SupportsCursorPositioning;
        }

        var graphics = TerminalGraphicsDetector.Detect(
            ansiEnabled,
            isOutputRedirected,
            isInputRedirected,
            terminalName,
            default,
            options.Graphics,
            TerminalGraphicsDetector.CaptureEnvironment());
        Capabilities = new TerminalCapabilities
        {
            AnsiEnabled = ansiEnabled,
            ColorLevel = colorLevel,
            SupportsOsc8Links = supportsOsc8,
            SupportsAlternateScreen = supportsAlternateScreen,
            SupportsCursorVisibility = supportsCursorVisibility,
            SupportsMouse = ansiEnabled && !isInputRedirected && !isOutputRedirected,
            SupportsBracketedPaste = ansiEnabled && !isOutputRedirected,
            SupportsPrivateModes = ansiEnabled && !isOutputRedirected,
            SupportsRawMode = !isInputRedirected,
            SupportsCursorPositionGet = ansiEnabled && !isInputRedirected && !isOutputRedirected,
            SupportsCursorPositionSet = supportsCursorPositionSet,
            SupportsClipboardGet = supportsClipboardGet,
            SupportsClipboardSet = supportsClipboardSet,
            SupportsClipboardFormatsGet = supportsClipboardFormatsGet,
            SupportsClipboardFormatsSet = supportsClipboardFormatsSet,
            SupportsOsc52Clipboard = supportsOsc52Clipboard,
            SupportsClipboard = supportsClipboardGet || supportsClipboardSet,
            SupportsTitleGet = true,
            SupportsTitleSet = ansiEnabled && !isOutputRedirected,
            SupportsWindowSize = !isOutputRedirected,
            SupportsWindowSizeSet = false,
            SupportsBufferSize = !isOutputRedirected,
            SupportsBufferSizeSet = false,
            SupportsBeep = !isOutputRedirected,
            IsOutputRedirected = isOutputRedirected,
            IsInputRedirected = isInputRedirected,
            TerminalName = terminalName,
            Graphics = graphics,
        };

        _title = string.Empty;
        _ansi = new AnsiWriter(Out, TerminalAnsiCapabilities.Create(Capabilities, options));
    }

    /// <inheritdoc />
    public TerminalSize GetSize() => GetWindowSize();

    /// <inheritdoc />
    public TerminalSize GetWindowSize()
    {
        if (Capabilities.IsOutputRedirected)
        {
            return default;
        }

        try
        {
            return new TerminalSize(Console.WindowWidth, Console.WindowHeight);
        }
        catch
        {
            return default;
        }
    }

    /// <inheritdoc />
    public TerminalSize GetBufferSize() => GetWindowSize();

    /// <inheritdoc />
    public TerminalSize GetLargestWindowSize() => GetWindowSize();

    /// <inheritdoc />
    public void SetWindowSize(TerminalSize size)
    {
        if (_options?.StrictMode == true)
        {
            throw new NotSupportedException("Window size cannot be changed on this backend.");
        }
    }

    /// <inheritdoc />
    public void SetBufferSize(TerminalSize size)
    {
        if (_options?.StrictMode == true)
        {
            throw new NotSupportedException("Buffer size cannot be changed on this backend.");
        }
    }

    /// <inheritdoc />
    public bool TryGetCursorPosition(out TerminalPosition position)
    {
        if (Capabilities.IsOutputRedirected || Capabilities.IsInputRedirected || !Capabilities.AnsiEnabled)
        {
            position = default;
            return false;
        }

        if (IsInputRunning)
        {
            return TryRequestCursorPositionFromInputLoop(out position);
        }

        return TryQueryCursorPositionDirect(out position);
    }

    internal async ValueTask<TerminalPosition?> TryGetCursorPositionAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        if (Capabilities.IsOutputRedirected || Capabilities.IsInputRedirected || !Capabilities.AnsiEnabled)
        {
            return null;
        }

        if (IsInputRunning)
        {
            return await RequestCursorPositionFromInputLoopAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
        }

        return TryQueryCursorPositionDirect(out var position) ? position : null;
    }

    private bool OnCursorPositionReport(AnsiCursorPosition position)
    {
        TaskCompletionSource<TerminalPosition>? request = null;
        lock (_cursorPositionLock)
        {
            request = _cursorPositionRequest;
            _cursorPositionRequest = null;
        }

        if (request is null)
        {
            return false;
        }

        // CPR is 1-based.
        request.TrySetResult(new TerminalPosition(position.Column - 1, position.Row - 1));
        return true;
    }

    private bool TryRequestCursorPositionFromInputLoop(out TerminalPosition position)
    {
        position = default;

        var tcs = new TaskCompletionSource<TerminalPosition>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_cursorPositionLock)
        {
            _cursorPositionRequest?.TrySetCanceled();
            _cursorPositionRequest = tcs;
        }

        // Device Status Report (DSR): request cursor position (CPR response).
        try
        {
            Out.Write("\x1b[6n");
            Out.Flush();
        }
        catch
        {
            lock (_cursorPositionLock)
            {
                if (ReferenceEquals(_cursorPositionRequest, tcs))
                {
                    _cursorPositionRequest = null;
                }
            }
            return false;
        }

        const int timeoutMs = 250;
        try
        {
            if (!tcs.Task.Wait(timeoutMs))
            {
                lock (_cursorPositionLock)
                {
                    if (ReferenceEquals(_cursorPositionRequest, tcs))
                    {
                        _cursorPositionRequest = null;
                    }
                }
                return false;
            }

            position = tcs.Task.Result;
            return true;
        }
        catch
        {
            lock (_cursorPositionLock)
            {
                if (ReferenceEquals(_cursorPositionRequest, tcs))
                {
                    _cursorPositionRequest = null;
                }
            }
            return false;
        }
    }

    private unsafe bool TryQueryCursorPositionDirect(out TerminalPosition position)
    {
        position = default;

        using var _raw = UseRawMode();

        try
        {
            Out.Write("\x1b[6n");
            Out.Flush();
        }
        catch
        {
            return false;
        }

        var pollFd = new LibC.PollFd { fd = LibC.STDIN_FILENO, events = LibC.POLLIN, revents = 0 };

        var state = 0;
        var row = 0;
        var col = 0;

        var deadline = Environment.TickCount64 + 250;
        Span<byte> bytes = stackalloc byte[128];
        while (Environment.TickCount64 < deadline)
        {
            var pollResult = LibC.poll(&pollFd, 1, 50);
            if (pollResult <= 0 || (pollFd.revents & LibC.POLLIN) == 0)
            {
                continue;
            }

            fixed (byte* buffer = bytes)
            {
                var read = LibC.read(LibC.STDIN_FILENO, buffer, (nuint)bytes.Length);
                if (read <= 0)
                {
                    return false;
                }

                for (var i = 0; i < (int)read; i++)
                {
                    var b = bytes[i];
                    switch (state)
                    {
                        case 0: // ESC
                            if (b == 0x1B) state = 1;
                            break;
                        case 1: // [
                            if (b == (byte)'[')
                            {
                                state = 2;
                                row = 0;
                                col = 0;
                            }
                            else
                            {
                                state = b == 0x1B ? 1 : 0;
                            }
                            break;
                        case 2: // row digits until ;
                            if (b is >= (byte)'0' and <= (byte)'9')
                            {
                                row = (row * 10) + (b - (byte)'0');
                            }
                            else if (b == (byte)';')
                            {
                                state = 3;
                            }
                            else
                            {
                                state = b == 0x1B ? 1 : 0;
                            }
                            break;
                        case 3: // col digits until R
                            if (b is >= (byte)'0' and <= (byte)'9')
                            {
                                col = (col * 10) + (b - (byte)'0');
                            }
                            else if (b == (byte)'R')
                            {
                                if (row >= 1 && col >= 1)
                                {
                                    position = new TerminalPosition(col - 1, row - 1);
                                    return true;
                                }
                                state = 0;
                            }
                            else
                            {
                                state = b == 0x1B ? 1 : 0;
                            }
                            break;
                    }
                }
            }
        }

        return false;
    }

    /// <inheritdoc />
    public void SetCursorPosition(TerminalPosition position)
    {
        if (Capabilities.IsOutputRedirected)
        {
            if (_options?.StrictMode == true)
            {
                throw new NotSupportedException("Cursor position cannot be changed when output is redirected.");
            }
            return;
        }

        try
        {
            Console.SetCursorPosition(position.Column, position.Row);
        }
        catch
        {
            if (_options?.StrictMode == true)
            {
                throw;
            }
        }
    }

    /// <inheritdoc />
    public bool TryGetCursorVisible(out bool visible)
    {
        visible = _cursorVisible;
        return !Capabilities.IsOutputRedirected;
    }

    /// <inheritdoc />
    public void SetCursorVisible(bool visible)
    {
        if (!Capabilities.SupportsCursorVisibility || Capabilities.IsOutputRedirected)
        {
            if (_options?.StrictMode == true)
            {
                throw new NotSupportedException("Cursor visibility cannot be changed on this backend.");
            }
            return;
        }

        _cursorVisible = visible;
        _ansi.ShowCursor(visible);
    }

    /// <inheritdoc />
    public bool TryGetTitle(out string title)
    {
        title = _title;
        return true;
    }

    /// <inheritdoc />
    public void SetTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        _title = title;

        if (!Capabilities.SupportsTitleSet || Capabilities.IsOutputRedirected)
        {
            return;
        }

        _ansi.IconAndWindowTitle(title);
    }

    /// <inheritdoc />
    public void SetForegroundColor(AnsiColor color)
    {
        // Best-effort: only used when ANSI styling is disabled.
    }

    /// <inheritdoc />
    public void SetBackgroundColor(AnsiColor color)
    {
        // Best-effort: only used when ANSI styling is disabled.
    }

    /// <inheritdoc />
    public void ResetColors()
    {
        // Best-effort: only used when ANSI styling is disabled.
    }

    /// <inheritdoc />
    public bool TryGetClipboardText([NotNullWhen(true)] out string? text)
    {
        return UnixClipboard.TryGetText(_clipboardProvider, out text);
    }

    /// <inheritdoc />
    public bool TryGetClipboardFormats([NotNullWhen(true)] out IReadOnlyList<string>? formats)
    {
        return UnixClipboard.TryGetFormats(_clipboardProvider, out formats);
    }

    /// <inheritdoc />
    public bool TryGetClipboardData(string format, [NotNullWhen(true)] out byte[]? data)
    {
        return UnixClipboard.TryGetData(_clipboardProvider, format, out data);
    }

    private async ValueTask<TerminalPosition?> RequestCursorPositionFromInputLoopAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<TerminalPosition>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_cursorPositionLock)
        {
            _cursorPositionRequest?.TrySetCanceled();
            _cursorPositionRequest = tcs;
        }

        try
        {
            Out.Write("\x1b[6n");
            Out.Flush();
        }
        catch
        {
            lock (_cursorPositionLock)
            {
                if (ReferenceEquals(_cursorPositionRequest, tcs))
                {
                    _cursorPositionRequest = null;
                }
            }
            return null;
        }

        try
        {
            var delay = Task.Delay(Math.Max(0, timeoutMs), cancellationToken);
            var completed = await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false);
            if (ReferenceEquals(completed, tcs.Task))
            {
                return await tcs.Task.ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_cursorPositionLock)
            {
                if (ReferenceEquals(_cursorPositionRequest, tcs))
                {
                    _cursorPositionRequest = null;
                }
            }
            return null;
        }
        catch
        {
            lock (_cursorPositionLock)
            {
                if (ReferenceEquals(_cursorPositionRequest, tcs))
                {
                    _cursorPositionRequest = null;
                }
            }
            throw;
        }
    }

    /// <inheritdoc />
    public bool TrySetClipboardText(ReadOnlySpan<char> text)
    {
        if (UnixClipboard.TrySetText(_clipboardProvider, text))
        {
            return true;
        }

        if (_options?.EnableOsc52Clipboard != true)
        {
            return false;
        }

        if (!Capabilities.SupportsOsc52Clipboard || !Capabilities.AnsiEnabled || Capabilities.IsOutputRedirected)
        {
            return false;
        }

        return Osc52Clipboard.TrySetText(Out, text, _options.Osc52ClipboardMaxBytes);
    }

    /// <inheritdoc />
    public bool TrySetClipboardData(string format, ReadOnlySpan<byte> data)
    {
        if (UnixClipboard.TrySetData(_clipboardProvider, format, data))
        {
            return true;
        }

        if (!TerminalClipboardFormatHelper.IsText(format))
        {
            return false;
        }

        return TrySetClipboardText(Encoding.UTF8.GetString(data).AsSpan());
    }

    /// <inheritdoc />
    public void Beep()
    {
        if (Capabilities.IsOutputRedirected)
        {
            return;
        }

        Out.Write('\a');
        Out.Flush();
    }

    /// <inheritdoc />

    public void Flush()

    {

        Out.Flush();

        Error.Flush();

    }


    bool ITerminalGraphicsProbeBackend.TryWriteGraphicsProbe(string sequence)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        if (!Capabilities.AnsiEnabled || Capabilities.IsOutputRedirected || Capabilities.IsInputRedirected)
        {
            return false;
        }

        try
        {
            Out.Write(sequence);
            Out.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public TerminalScope UseRawMode(TerminalRawModeKind kind = TerminalRawModeKind.CBreak)
    {
        if (!Capabilities.SupportsRawMode)
        {
            return NoOpScopeOrThrow();
        }

        lock (_termiosLock)
        {
            if (OperatingSystem.IsMacOS())
            {
                if (LibC.tcgetattr_macos(LibC.STDIN_FILENO, out var previous) != 0)
                {
                    return NoOpScopeOrThrow();
                }

                var desired = previous;
                if (kind == TerminalRawModeKind.Raw)
                {
                    LibC.cfmakeraw_macos(ref desired);
                }
                else
                {
                    var enableSignals = (previous.c_lflag & LibC.MACOS_ISIG) != 0;
                    UnixTermiosModes.ConfigureCbreak(ref desired, enableSignals);
                }

                if (LibC.tcsetattr_macos(LibC.STDIN_FILENO, LibC.TCSANOW, desired) != 0)
                {
                    return NoOpScopeOrThrow();
                }

                return TerminalScope.Create(() =>
                {
                    lock (_termiosLock)
                    {
                        LibC.tcsetattr_macos(LibC.STDIN_FILENO, LibC.TCSANOW, previous);
                    }
                });
            }

            if (LibC.tcgetattr_linux(LibC.STDIN_FILENO, out var previousLinux) != 0)
            {
                return NoOpScopeOrThrow();
            }

            var desiredLinux = previousLinux;
            if (kind == TerminalRawModeKind.Raw)
            {
                LibC.cfmakeraw_linux(ref desiredLinux);
            }
            else
            {
                var enableSignals = (previousLinux.c_lflag & LibC.LINUX_ISIG) != 0;
                UnixTermiosModes.ConfigureCbreak(ref desiredLinux, enableSignals);
            }

            if (LibC.tcsetattr_linux(LibC.STDIN_FILENO, LibC.TCSANOW, desiredLinux) != 0)
            {
                return NoOpScopeOrThrow();
            }

            return TerminalScope.Create(() =>
            {
                lock (_termiosLock)
                {
                    LibC.tcsetattr_linux(LibC.STDIN_FILENO, LibC.TCSANOW, previousLinux);
                }
            });
        }
    }

    /// <inheritdoc />
    public TerminalScope UseAlternateScreen()
    {
        if (!Capabilities.SupportsAlternateScreen || Capabilities.IsOutputRedirected)
        {
            return NoOpScopeOrThrow();
        }

        if (Interlocked.Increment(ref _altScreenRefCount) == 1)
        {
            _ansi.EnterAlternateScreen();
        }

        return TerminalScope.Create(() =>
        {
            if (Interlocked.Decrement(ref _altScreenRefCount) == 0)
            {
                _ansi.LeaveAlternateScreen();
            }
        });
    }

    /// <inheritdoc />
    public TerminalScope HideCursor()
    {
        if (!Capabilities.SupportsCursorVisibility || Capabilities.IsOutputRedirected)
        {
            return NoOpScopeOrThrow();
        }

        if (Interlocked.Increment(ref _hideCursorRefCount) == 1)
        {
            _cursorVisible = false;
            _ansi.ShowCursor(false);
        }

        return TerminalScope.Create(() =>
        {
            if (Interlocked.Decrement(ref _hideCursorRefCount) == 0)
            {
                _cursorVisible = true;
                _ansi.ShowCursor(true);
            }
        });
    }

    /// <inheritdoc />
    public TerminalScope EnableMouse(TerminalMouseMode mode)
    {
        if (!Capabilities.SupportsMouse || Capabilities.IsOutputRedirected)
        {
            return NoOpScopeOrThrow();
        }

        lock (_inputLock)
        {
            if (mode == TerminalMouseMode.Off)
            {
                return TerminalScope.Empty;
            }

            var shouldEnable = Interlocked.Increment(ref _mouseRefCount) == 1;
            if (shouldEnable || ModeRank(mode) > ModeRank(_mouseMode))
            {
                SetMouseMode(mode);
            }

            return TerminalScope.Create(() =>
            {
                lock (_inputLock)
                {
                    if (Interlocked.Decrement(ref _mouseRefCount) == 0)
                    {
                        SetMouseMode(TerminalMouseMode.Off);
                    }
                }
            });
        }
    }

    /// <inheritdoc />
    public TerminalScope EnableBracketedPaste()
    {
        if (!Capabilities.SupportsBracketedPaste || Capabilities.IsOutputRedirected)
        {
            return NoOpScopeOrThrow();
        }

        lock (_inputLock)
        {
            if (Interlocked.Increment(ref _bracketedPasteRefCount) == 1)
            {
                SetBracketedPasteEnabled(true);
            }

            return TerminalScope.Create(() =>
            {
                lock (_inputLock)
                {
                    if (Interlocked.Decrement(ref _bracketedPasteRefCount) == 0)
                    {
                        SetBracketedPasteEnabled(false);
                    }
                }
            });
        }
    }

    /// <inheritdoc />
    public TerminalScope UseTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        if (!Capabilities.SupportsTitleSet || Capabilities.IsOutputRedirected)
        {
            return NoOpScopeOrThrow();
        }

        var previous = _title;
        SetTitle(title);
        return TerminalScope.Create(() => SetTitle(previous));
    }

    /// <inheritdoc />
    public TerminalScope SetInputEcho(bool enabled)
    {
        if (!Capabilities.SupportsRawMode)
        {
            return NoOpScopeOrThrow();
        }

        lock (_termiosLock)
        {
            if (OperatingSystem.IsMacOS())
            {
                if (LibC.tcgetattr_macos(LibC.STDIN_FILENO, out var previous) != 0)
                {
                    return NoOpScopeOrThrow();
                }

                var wasEnabled = (previous.c_lflag & LibC.MACOS_ECHO) != 0;
                if (wasEnabled == enabled)
                {
                    return TerminalScope.Empty;
                }

                var desired = previous;
                if (enabled) desired.c_lflag |= LibC.MACOS_ECHO;
                else desired.c_lflag &= ~LibC.MACOS_ECHO;

                if (LibC.tcsetattr_macos(LibC.STDIN_FILENO, LibC.TCSANOW, desired) != 0)
                {
                    return NoOpScopeOrThrow();
                }

                return TerminalScope.Create(() =>
                {
                    lock (_termiosLock)
                    {
                        // Only restore the ECHO flag to avoid undoing raw/cbreak mode set by the input loop.
                        if (LibC.tcgetattr_macos(LibC.STDIN_FILENO, out var current) != 0)
                        {
                            return;
                        }

                        var restore = current;
                        if (wasEnabled) restore.c_lflag |= LibC.MACOS_ECHO;
                        else restore.c_lflag &= ~LibC.MACOS_ECHO;
                        LibC.tcsetattr_macos(LibC.STDIN_FILENO, LibC.TCSANOW, restore);
                    }
                });
            }

            if (LibC.tcgetattr_linux(LibC.STDIN_FILENO, out var previousLinux) != 0)
            {
                return NoOpScopeOrThrow();
            }

            var wasEnabledLinux = (previousLinux.c_lflag & LibC.LINUX_ECHO) != 0;
            if (wasEnabledLinux == enabled)
            {
                return TerminalScope.Empty;
            }

            var desiredLinux = previousLinux;
            if (enabled) desiredLinux.c_lflag |= LibC.LINUX_ECHO;
            else desiredLinux.c_lflag &= ~LibC.LINUX_ECHO;

            if (LibC.tcsetattr_linux(LibC.STDIN_FILENO, LibC.TCSANOW, desiredLinux) != 0)
            {
                return NoOpScopeOrThrow();
            }

            return TerminalScope.Create(() =>
            {
                lock (_termiosLock)
                {
                    // Only restore the ECHO flag to avoid undoing raw/cbreak mode set by the input loop.
                    if (LibC.tcgetattr_linux(LibC.STDIN_FILENO, out var currentLinux) != 0)
                    {
                        return;
                    }

                    var restoreLinux = currentLinux;
                    if (wasEnabledLinux) restoreLinux.c_lflag |= LibC.LINUX_ECHO;
                    else restoreLinux.c_lflag &= ~LibC.LINUX_ECHO;
                    LibC.tcsetattr_linux(LibC.STDIN_FILENO, LibC.TCSANOW, restoreLinux);
                }
            });
        }
    }

    /// <inheritdoc />
    public void Clear(TerminalClearKind kind)
    {
        if (!Capabilities.AnsiEnabled || Capabilities.IsOutputRedirected)
        {
            if (!Capabilities.IsOutputRedirected && kind == TerminalClearKind.Screen)
            {
                try
                {
                    Console.Clear();
                }
                catch
                {
                    // Best-effort.
                }
            }
            return;
        }

        switch (kind)
        {
            case TerminalClearKind.Line:
                _ansi.EraseLine(2).Write("\r");
                break;
            case TerminalClearKind.Screen:
                _ansi.EraseDisplay(2).CursorPosition(1, 1);
                break;
            case TerminalClearKind.ScreenAndScrollback:
                _ansi.EraseDisplay(3).EraseDisplay(2).CursorPosition(1, 1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    TerminalGraphicsProbeCoordinator ITerminalGraphicsProbeBackend.GraphicsProbeCoordinator => _graphicsProbeCoordinator;

    private Task _vtInputReady = Task.CompletedTask;
    Task ITerminalGraphicsProbeBackend.VtInputReady => Volatile.Read(ref _vtInputReady);

    /// <inheritdoc />
    public bool IsInputRunning
    {
        get
        {
            lock (_inputLock)
            {
                return _inputTask is not null;
            }
        }
    }

    /// <inheritdoc />
    public void StartInput(TerminalInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var applyMode = false;

        lock (_inputLock)
        {
            if (_inputTask is not null)
            {
                _inputOptions = options;
                UpdateCancelKeyPressHook();
                applyMode = true;
            }
            else
            {
                _inputOptions = options;
                UpdateCancelKeyPressHook();
                _inputCts = new CancellationTokenSource();
                var token = _inputCts.Token;
                var ready = _options?.Graphics is { DiscoverOnInputStart: true } graphics &&
                    !TerminalGraphicsDetector.IsProbingDisabled(graphics)
                    ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    : null;
                Volatile.Write(ref _vtInputReady, ready?.Task ?? Task.CompletedTask);
                _inputTask = Task.Run(() => InputLoop(token, ready), token);
            }
        }

        if (applyMode)
        {
            PrepareInputMode();
        }
    }

    /// <inheritdoc />
    public async Task StopInputAsync(CancellationToken cancellationToken)
    {
        Task? task;
        CancellationTokenSource? cts;

        lock (_inputLock)
        {
            task = _inputTask;
            cts = _inputCts;
            _inputTask = null;
            _inputCts = null;
        }

        RestoreSavedInputTermios();

        if (task is null)
        {
            return;
        }

        cts!.Cancel();
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cts.Dispose();
        }

        RemoveCancelKeyPressHook();
    }

    /// <inheritdoc />
    public bool TryReadEvent(out TerminalEvent ev) => _events.TryReadEvent(out ev);

    /// <inheritdoc />
    public ValueTask<TerminalEvent> ReadEventAsync(CancellationToken cancellationToken) => _events.ReadEventAsync(cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<TerminalEvent> ReadEventsAsync(CancellationToken cancellationToken) => _events.ReadEventsAsync(cancellationToken);

    private unsafe void InputLoop(CancellationToken cancellationToken, TaskCompletionSource? ready)
    {
        PrepareInputMode();

        using var decoder = new VtInputDecoder();

        var bytes = new byte[4096];
        var chars = new char[4096];
        var utf8Decoder = Encoding.UTF8.GetDecoder();

        var pollFd = new LibC.PollFd { fd = LibC.STDIN_FILENO, events = LibC.POLLIN, revents = 0 };

        try
        {
            TryEnableKittyKeyboard(decoder, bytes, chars, cancellationToken);
            ready?.TrySetResult();

            while (!cancellationToken.IsCancellationRequested)
            {
                PublishResizeIfChanged();

                var pollResult = LibC.poll(&pollFd, 1, 50);
                if (pollResult == 0)
                {
                    // Flush pending partial sequences (notably ESC-as-a-key) after an idle period.
                    decoder.Decode(ReadOnlySpan<char>.Empty, isFinalChunk: true, _inputOptions, _events, _cursorPositionReportHandler, _graphicsProbeCoordinator, _keyboardProbeCoordinator);
                    continue;
                }

                if (pollResult < 0)
                {
                    Thread.Sleep(1);
                    continue;
                }

                if ((pollFd.revents & LibC.POLLIN) == 0)
                {
                    continue;
                }

                fixed (byte* buffer = bytes)
                {
                    var read = LibC.read(LibC.STDIN_FILENO, buffer, (nuint)bytes.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    var byteCount = (int)read;
                    var byteOffset = 0;
                    while (byteOffset < byteCount)
                    {
                        utf8Decoder.Convert(bytes, byteOffset, byteCount - byteOffset, chars, 0, chars.Length, flush: false, out var bytesUsed, out var charsUsed, out _);
                        if (charsUsed > 0)
                        {
                            decoder.Decode(chars.AsSpan(0, charsUsed), isFinalChunk: false, _inputOptions, _events, _cursorPositionReportHandler, _graphicsProbeCoordinator, _keyboardProbeCoordinator);
                        }

                        if (bytesUsed <= 0)
                        {
                            break;
                        }
                        byteOffset += bytesUsed;
                    }
                }
            }
        }
        finally
        {
            DisableKittyKeyboard();
        }

        decoder.Decode(ReadOnlySpan<char>.Empty, isFinalChunk: true, _inputOptions, _events, _cursorPositionReportHandler, _graphicsProbeCoordinator, _keyboardProbeCoordinator);
    }

    private unsafe void TryEnableKittyKeyboard(VtInputDecoder decoder, byte[] bytes, char[] chars, CancellationToken cancellationToken)
    {
        if (_kittyKeyboardEnabled || !Capabilities.AnsiEnabled || Capabilities.IsInputRedirected || Capabilities.IsOutputRedirected)
        {
            return;
        }

        if (_kittyKeyboardSupported == false)
        {
            return;
        }

        if (_kittyKeyboardSupported != true && !TryProbeKittyKeyboard(decoder, bytes, chars, cancellationToken))
        {
            _kittyKeyboardSupported = false;
            return;
        }

        try
        {
            // Request only disambiguation. This keeps ordinary text as UTF-8 while allowing
            // modified keys such as Shift+Enter and Ctrl+letter to arrive as CSI u.
            Out.Write("\x1b[>1u");
            Out.Flush();
            _kittyKeyboardEnabled = true;
            _kittyKeyboardSupported = true;
            Capabilities = Capabilities.WithExtendedKeys(true, TerminalExtendedKeyProtocol.KittyKeyboard);
        }
        catch
        {
            _kittyKeyboardEnabled = false;
        }
    }

    private unsafe bool TryProbeKittyKeyboard(VtInputDecoder decoder, byte[] bytes, char[] chars, CancellationToken cancellationToken)
    {
        _keyboardProbeCoordinator.BeginKittyKeyboardQuery();
        try
        {
            Out.Write("\x1b[?u\x1b[c");
            Out.Flush();
        }
        catch
        {
            _keyboardProbeCoordinator.EndKittyKeyboardQuery();
            return false;
        }

        var pollFd = new LibC.PollFd { fd = LibC.STDIN_FILENO, events = LibC.POLLIN, revents = 0 };
        var utf8Decoder = Encoding.UTF8.GetDecoder();
        var deadline = Environment.TickCount64 + 250;

        try
        {
            while (!cancellationToken.IsCancellationRequested && Environment.TickCount64 < deadline)
            {
                var pollResult = LibC.poll(&pollFd, 1, 25);
                if (pollResult < 0)
                {
                    Thread.Sleep(1);
                    continue;
                }

                if (pollResult > 0 && (pollFd.revents & LibC.POLLIN) != 0)
                {
                    fixed (byte* buffer = bytes)
                    {
                        var read = LibC.read(LibC.STDIN_FILENO, buffer, (nuint)bytes.Length);
                        if (read <= 0)
                        {
                            return false;
                        }

                        var byteCount = (int)read;
                        var byteOffset = 0;
                        while (byteOffset < byteCount)
                        {
                            utf8Decoder.Convert(bytes, byteOffset, byteCount - byteOffset, chars, 0, chars.Length, flush: false, out var bytesUsed, out var charsUsed, out _);
                            if (charsUsed > 0)
                            {
                                decoder.Decode(chars.AsSpan(0, charsUsed), isFinalChunk: false, _inputOptions, _events, _cursorPositionReportHandler, _graphicsProbeCoordinator, _keyboardProbeCoordinator);
                            }

                            if (_keyboardProbeCoordinator.TryGetKittyKeyboardQueryResult(out var flags))
                            {
                                return flags.HasValue;
                            }

                            if (bytesUsed <= 0)
                            {
                                break;
                            }

                            byteOffset += bytesUsed;
                        }
                    }
                }

                if (_keyboardProbeCoordinator.TryGetKittyKeyboardQueryResult(out var result))
                {
                    return result.HasValue;
                }
            }

            return false;
        }
        finally
        {
            _keyboardProbeCoordinator.EndKittyKeyboardQuery();
        }
    }

    private void DisableKittyKeyboard()
    {
        if (!_kittyKeyboardEnabled)
        {
            return;
        }

        _kittyKeyboardEnabled = false;
        try
        {
            Out.Write("\x1b[<1u");
            Out.Flush();
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private void PublishResizeIfChanged()
    {
        var size = GetWindowSize();
        if (size.Equals(_lastPublishedResizeSize))
        {
            return;
        }

        _lastPublishedResizeSize = size;
        _events.Publish(new TerminalResizeEvent { Size = size });
    }

    private void PrepareInputMode()
    {
        if (!Capabilities.SupportsRawMode)
        {
            return;
        }

        lock (_termiosLock)
        {
            if (OperatingSystem.IsMacOS())
            {
                if (LibC.tcgetattr_macos(LibC.STDIN_FILENO, out var current) != 0)
                {
                    return;
                }

                if (!_hasSavedInputTermios)
                {
                    _savedInputTermiosMac = current;
                    _hasSavedInputTermios = true;
                }

                var desired = current;
                var enableSignals = _inputOptions?.TreatControlCAsInput != true;
                UnixTermiosModes.ConfigureCbreak(ref desired, enableSignals);

                LibC.tcsetattr_macos(LibC.STDIN_FILENO, LibC.TCSANOW, desired);
                return;
            }

            if (LibC.tcgetattr_linux(LibC.STDIN_FILENO, out var currentLinux) != 0)
            {
                return;
            }

            if (!_hasSavedInputTermios)
            {
                _savedInputTermiosLinux = currentLinux;
                _hasSavedInputTermios = true;
            }

            var desiredLinux = currentLinux;
            var enableSignalsLinux = _inputOptions?.TreatControlCAsInput != true;
            UnixTermiosModes.ConfigureCbreak(ref desiredLinux, enableSignalsLinux);

            LibC.tcsetattr_linux(LibC.STDIN_FILENO, LibC.TCSANOW, desiredLinux);
        }
    }

    private void RestoreSavedInputTermios()
    {
        if (!_hasSavedInputTermios)
        {
            return;
        }

        lock (_termiosLock)
        {
            if (OperatingSystem.IsMacOS())
            {
                LibC.tcsetattr_macos(LibC.STDIN_FILENO, LibC.TCSANOW, _savedInputTermiosMac);
            }
            else
            {
                LibC.tcsetattr_linux(LibC.STDIN_FILENO, LibC.TCSANOW, _savedInputTermiosLinux);
            }

            _hasSavedInputTermios = false;
        }
    }

    private void UpdateCancelKeyPressHook()
    {
        var captureCtrlC = _inputOptions?.CaptureCtrlC == true;
        var captureCtrlBreak = _inputOptions?.CaptureCtrlBreak == true;
        var shouldHook = (captureCtrlC || captureCtrlBreak) && _inputOptions?.TreatControlCAsInput != true;

        if (!shouldHook)
        {
            RemoveCancelKeyPressHook();
            return;
        }

        if (_isCancelKeyPressHooked)
        {
            return;
        }

        _cancelKeyPressHandler = (_, e) =>
        {
            var options = _inputOptions;
            if (options is null)
            {
                return;
            }

            if (e.SpecialKey == ConsoleSpecialKey.ControlC && options.CaptureCtrlC)
            {
                e.Cancel = true;
                _events.Publish(new TerminalSignalEvent { Kind = TerminalSignalKind.Interrupt });
            }
            else if (e.SpecialKey == ConsoleSpecialKey.ControlBreak && options.CaptureCtrlBreak)
            {
                e.Cancel = true;
                _events.Publish(new TerminalSignalEvent { Kind = TerminalSignalKind.Break });
            }
        };

        Console.CancelKeyPress += _cancelKeyPressHandler;
        _isCancelKeyPressHooked = true;
    }

    private void RemoveCancelKeyPressHook()
    {
        if (!_isCancelKeyPressHooked || _cancelKeyPressHandler is null)
        {
            return;
        }

        try
        {
            Console.CancelKeyPress -= _cancelKeyPressHandler;
        }
        catch
        {
            // Best-effort.
        }
        finally
        {
            _isCancelKeyPressHooked = false;
            _cancelKeyPressHandler = null;
        }
    }

    private void SetMouseMode(TerminalMouseMode mode)
    {
        if (_mouseMode == mode)
        {
            return;
        }

        _mouseMode = mode;

        if (mode == TerminalMouseMode.Off)
        {
            _ansi.PrivateMode(1000, enabled: false)
                .PrivateMode(1002, enabled: false)
                .PrivateMode(1003, enabled: false)
                .PrivateMode(1006, enabled: false);
            try { Out.Flush(); } catch { }
            return;
        }

        _ansi.PrivateMode(1006, enabled: true);
        switch (mode)
        {
            case TerminalMouseMode.Clicks:
                _ansi.PrivateMode(1000, enabled: true)
                    .PrivateMode(1002, enabled: false)
                    .PrivateMode(1003, enabled: false);
                break;
            case TerminalMouseMode.Drag:
                _ansi.PrivateMode(1000, enabled: true)
                    .PrivateMode(1002, enabled: true)
                    .PrivateMode(1003, enabled: false);
                break;
            case TerminalMouseMode.Move:
                _ansi.PrivateMode(1000, enabled: true)
                    .PrivateMode(1002, enabled: false)
                    .PrivateMode(1003, enabled: true);
                break;
        }

        try { Out.Flush(); } catch { }
    }

    private static int ModeRank(TerminalMouseMode mode) => mode switch
    {
        TerminalMouseMode.Off => 0,
        TerminalMouseMode.Clicks => 1,
        TerminalMouseMode.Drag => 2,
        _ => 3,
    };

    private void SetBracketedPasteEnabled(bool enabled)
    {
        if (_bracketedPasteEnabled == enabled)
        {
            return;
        }

        _bracketedPasteEnabled = enabled;
        _ansi.PrivateMode(2004, enabled);
        try { Out.Flush(); } catch { }
    }

    private TerminalScope NoOpScopeOrThrow()
    {
        if (_options?.StrictMode == true)
        {
            throw new NotSupportedException("The requested operation is not supported by this terminal backend.");
        }

        return TerminalScope.Empty;
    }

    private static TerminalColorLevel DetectColorLevel(string term, UnixTerminfo? terminfo)
    {
        var envColor = DetectColorLevelFromEnvironment(term);
        if (terminfo is null)
        {
            return envColor;
        }

        var terminfoColor = terminfo.GetColorLevel(TerminalColorLevel.None);
        return terminfoColor == TerminalColorLevel.None ? envColor : MaxColorLevel(envColor, terminfoColor);
    }

    private static TerminalColorLevel DetectColorLevelFromEnvironment(string term)
    {
        var colorTerm = Environment.GetEnvironmentVariable("COLORTERM") ?? string.Empty;
        if (colorTerm.Contains("truecolor", StringComparison.OrdinalIgnoreCase) || colorTerm.Contains("24bit", StringComparison.OrdinalIgnoreCase))
        {
            return TerminalColorLevel.TrueColor;
        }

        if (term.Contains("256color", StringComparison.OrdinalIgnoreCase))
        {
            return TerminalColorLevel.Color256;
        }

        return TerminalColorLevel.Color16;
    }

    private static TerminalColorLevel MinColorLevel(TerminalColorLevel a, TerminalColorLevel b)
        => ColorLevelRank(a) <= ColorLevelRank(b) ? a : b;

    private static TerminalColorLevel MaxColorLevel(TerminalColorLevel a, TerminalColorLevel b)
        => ColorLevelRank(a) >= ColorLevelRank(b) ? a : b;

    private static int ColorLevelRank(TerminalColorLevel v) => v switch
    {
        TerminalColorLevel.None => 0,
        TerminalColorLevel.Color16 => 1,
        TerminalColorLevel.Color256 => 2,
        _ => 3,
    };

    // Control character manipulation is centralized in UnixTermiosModes.

    /// <inheritdoc />
    public void Dispose()
    {
        StopInputAsync(CancellationToken.None).GetAwaiter().GetResult();
        RemoveCancelKeyPressHook();
        _events.Dispose();
    }
}
