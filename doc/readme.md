# XenoAtom.Terminal User Guide

XenoAtom.Terminal is a modern replacement for `System.Console` designed for TUI/CLI apps.
It keeps a familiar Console-like surface while adding terminal-native features that `System.Console` does not provide: **atomic ANSI-safe output**, **markup/styling**, **unified input events**, **scopes for state restore**, and **deterministic testing**.

> [!NOTE]
> XenoAtom.Terminal is a terminal API, not a widget framework. It focuses on safe I/O, state/scopes, and input events; higher-level libraries can build screen buffers and widgets on top.

- [Contents](#contents)
- [Why Terminal? (vs `System.Console`)](#why-terminal-vs-systemconsole)
- [Getting started](#getting-started)
  - [Initialization](#initialization)
- [Capabilities and backends](#capabilities-and-backends)
- [Output](#output)
  - [Plain text output (serialized)](#plain-text-output-serialized)
  - [ANSI-aware output (`AnsiWriter`)](#ansi-aware-output-ansiwriter)
  - [Markup](#markup)
  - [Atomic output](#atomic-output)
  - [Links (OSC 8)](#links-osc-8)
  - [Terminal graphics and inline images](#terminal-graphics-and-inline-images)
- [Console-like state (title, style, cursor, window)](#console-like-state-title-style-cursor-window)
  - [Title](#title)
  - [Style and colors (`AnsiStyle` / `AnsiColor`)](#style-and-colors-ansistyle--ansicolor)
  - [Cursor](#cursor)
  - [Window and buffer sizes](#window-and-buffer-sizes)
  - [Clipboard](#clipboard)
- [Input](#input)
  - [Why mouse and bracketed paste are opt-in](#why-mouse-and-bracketed-paste-are-opt-in)
  - [Important: do not mix Console input APIs](#important-do-not-mix-console-input-apis)
  - [Event types](#event-types)
  - [ReadKey / KeyAvailable (Console-like)](#readkey--keyavailable-console-like)
  - [Ctrl+C behavior](#ctrlc-behavior)
- [ReadLine editor](#readline-editor)
  - [Basic usage](#basic-usage)
  - [Prompt (plain or markup)](#prompt-plain-or-markup)
  - [History (scoped, not global)](#history-scoped-not-global)
  - [Completion (Tab)](#completion-tab)
  - [Extending the editor (custom key/mouse handlers)](#extending-the-editor-custom-keymouse-handlers)
  - [Mouse editing (optional)](#mouse-editing-optional)
    - [Why mouse “does nothing” in terminals](#why-mouse-does-nothing-in-terminals)
  - [Rendering and styling the editable line](#rendering-and-styling-the-editable-line)
  - [Fixed-width view, ellipsis, max length](#fixed-width-view-ellipsis-max-length)
  - [Undo/redo, reverse search, key bindings](#undoredo-reverse-search-key-bindings)
  - [Text utilities (cell width, word boundaries)](#text-utilities-cell-width-word-boundaries)
  - [Cancellation and newline emission](#cancellation-and-newline-emission)
- [Troubleshooting](#troubleshooting)
- [Scopes](#scopes)
- [Testing](#testing)
- [Samples](#samples)

## Why Terminal? (vs `System.Console`)

`System.Console` is great for simple apps, but it is not designed as a terminal UI foundation. Many features that modern terminals support are either missing entirely or require piecing together platform-specific code.

XenoAtom.Terminal is intentionally shaped for TUI/CLI apps:

- Keeps a familiar, Console-like surface (`Write`, `ReadKey`, cursor, colors).
- Adds terminal-native features (ANSI/VT output control, mouse/paste events, alternate screen).
- Provides a unified, async event stream for input (ideal for TUIs).
- Makes terminal state changes safe via restore-on-dispose scopes.
- Makes testing easy via backends (including an in-memory backend).

### What Terminal adds over `System.Console`

Legend: ✅ supported · ⚠️ partial/limited · ❌ not supported

| Feature | XenoAtom.Terminal | `System.Console` |
|---|---|---|
| Atomic, ANSI-safe output | ✅ (serialized writers + `WriteAtomic`) | ❌ |
| Markup and styling | ✅ (`WriteMarkup`, `AnsiStyle`, `AnsiColor`) | ❌ |
| Hyperlinks (OSC 8) | ✅ (when ANSI is enabled) | ❌ |
| Terminal graphics capabilities | ✅ (`Terminal.Graphics`) | ❌ |
| Alternate screen + cursor scopes | ✅ (`UseAlternateScreen`, `HideCursor`, `UseRawMode`, …) | ❌ |
| Unified async input events | ✅ (`ReadEventsAsync`) | ❌ |
| Mouse events | ✅ (opt-in; when supported) | ❌ |
| Bracketed paste as an event | ✅ (opt-in; when supported) | ❌ |
| Resize events stream | ✅ | ⚠️ (polling only via `WindowWidth`/`WindowHeight`) |
| Rich `ReadLine` editor | ✅ (history, selection, completion, clipboard, rendering) | ⚠️ (basic line input) |
| Clipboard API | ✅ (`Terminal.Clipboard`) | ❌ |
| Capability detection | ✅ (`Terminal.Capabilities`) | ⚠️ |
| Testable backends | ✅ (virtual + in-memory) | ❌ |

## Getting started

Add the NuGet package, then write normally:

```csharp
using XenoAtom.Terminal;

Terminal.WriteLine("Hello");
Terminal.WriteMarkup("[bold green]Hello[/] [gray]world[/]!");
```

### Initialization

The first use initializes the global instance lazily. You can also initialize explicitly:

```csharp
Terminal.Initialize(options: new TerminalOptions
{
    PreferUtf8Output = true,
    Prefer7BitC1 = true,
    ForceAnsi = false,
    StrictMode = false,
});
```

For deterministic cleanup (restoring input modes, stopping the input loop), open a session:

```csharp
using var session = Terminal.Open(options: new TerminalOptions { PreferUtf8Output = true });
```

For deterministic tests or headless scenarios, pass a backend:

```csharp
using XenoAtom.Terminal.Backends;

var backend = new InMemoryTerminalBackend();
Terminal.Initialize(backend);
```

#### Standalone instances

To use a terminal without touching the global instance (for example one terminal per thread or per test), create a standalone `TerminalInstance` over a backend. It is initialized on construction, owns the backend (which is disposed too if the construction fails), and is never registered as the global instance. Dispose it when you are done with it; if you do not, it is disposed when the process exits, like the global instance:

```csharp
using XenoAtom.Terminal.Backends;

using var terminal = new TerminalInstance(new InMemoryTerminalBackend());
terminal.WriteLine("Hello from a standalone terminal");
```

`Terminal.UseInstance(terminal)` makes it the ambient instance of the current thread until the returned scope is disposed, so library code calling `Terminal.*` reaches that instance on this thread (other threads keep using the global instance):

```csharp
using (Terminal.UseInstance(terminal))
{
    Terminal.WriteLine("Written to the standalone terminal");
}
```

The ambient instance is per thread: it does not flow to other threads or tasks, and scopes must be disposed on the thread that created them in reverse order of creation (avoid `await` inside the scope unless the continuation resumes on the same thread). Disposing an active scope on another thread or out of order throws `InvalidOperationException` without consuming it; it can still be disposed correctly afterwards. Repeated disposal after successful disposal has no effect.

A component that owns a scope while user code creates scopes inside it can opt in to ending its own scope first with `Terminal.UseInstance(terminal, allowOutOfOrderDisposal: true)`. Disposing that scope while inner scopes are still active unlinks it: the inner scopes keep their terminal, and when they end they restore the scope that was active before the unlinked one, never the unlinked terminal. Scopes created without the option keep the strict behavior, even when they are nested inside an opted-in scope:

```csharp
var owner = Terminal.UseInstance(uiTerminal, allowOutOfOrderDisposal: true);
using (Terminal.UseInstance(userTerminal))
{
    owner.Dispose(); // allowed: unlinks the owner; the user scope stays ambient
    Terminal.WriteLine("Still written to the user terminal");
}
// The global instance is ambient again, not uiTerminal.
```

`Terminal.IsInitialized`, `Terminal.Initialize`, `Terminal.Open` and `Terminal.Close` keep operating on the global instance. If global initialization fails, the selected backend is disposed and initialization can be retried.

## Capabilities and backends

XenoAtom.Terminal selects a backend automatically (Windows Console on Windows, Unix on Linux/macOS, and a virtual CI backend when output is redirected but ANSI is supported).

Inspect the detected capabilities:

```csharp
Terminal.WriteLine($"Ansi={Terminal.Capabilities.AnsiEnabled}, Color={Terminal.Capabilities.ColorLevel}, Mouse={Terminal.Capabilities.SupportsMouse}, Graphics={Terminal.Graphics.Capabilities.PreferredProtocol}");
```

> [!NOTE]
> Terminal capabilities vary by host (terminal emulator, CI log, SSH, etc.). Some APIs are best-effort or capability-dependent; check the API/XML documentation for per-member details. In CI-style redirected backends, private modes are usually disabled to avoid leaking raw control sequences into logs.

## Output

### Plain text output (serialized)

Use `Terminal.Out` and `Terminal.Error` to write plain text safely from multiple threads (writes are serialized):

```csharp
Terminal.Out.WriteLine("stdout");
Terminal.Error.WriteLine("stderr");
```

### ANSI-aware output (`AnsiWriter`)

Use `Terminal.Writer` (or `Terminal.WriteAtomic(Action<AnsiWriter>)`) for ANSI/VT styling and cursor operations:

```csharp
Terminal.WriteAtomic(w =>
{
    w.Foreground(ConsoleColor.DarkGray);
    w.Write("[");
    w.Write(DateTimeOffset.UtcNow.ToString("HH:mm:ss.fff"));
    w.Write("] ");
    w.ResetStyle();
    w.Write("message\n");
});
```

For fluent usage, `Terminal.T` is a convenience alias for the instance:

```csharp
Terminal.T.Foreground(ConsoleColor.Green).Write("ok").ResetStyle().WriteLine();
```

### Markup

Markup is provided by `XenoAtom.Ansi.AnsiMarkup` and rendered to ANSI:

```csharp
Terminal.WriteMarkup("[bold yellow]Warning:[/] something happened");
```

#### Custom markup tokens

You can register custom markup tokens (e.g. to match your UI/theme vocabulary) and use them with `WriteMarkup`:

```csharp
Terminal.SetMarkupStyle("primary", AnsiStyle.Default with { Foreground = (AnsiColor)ConsoleColor.Cyan, Decorations = AnsiDecorations.Bold });
Terminal.SetMarkupStyle("danger", AnsiStyle.Default with { Foreground = (AnsiColor)ConsoleColor.Red, Decorations = AnsiDecorations.Bold });

Terminal.WriteMarkup("[primary]Hello[/] [danger]world[/]!");
```

The underlying dictionary is available via `Terminal.MarkupStyles` / `TerminalInstance.MarkupStyles` so higher-level libraries can share it with their own `AnsiMarkup` usage.
If you mutate `MarkupStyles` in-place, call `Terminal.NotifyMarkupStylesChanged()` so cached markup renderers can be rebuilt.

### Atomic output

Atomic writes guarantee that a multi-step output sequence is not interleaved with other concurrent output (important for styling transitions and cursor ops):

```csharp
Terminal.WriteAtomic(w =>
{
    w.Foreground(ConsoleColor.Red).Write("Error: ").ResetStyle();
    w.Write("something went wrong\n");
});
```

### Links (OSC 8)

When supported, you can emit hyperlinks:

```csharp
Terminal.WriteAtomic(w =>
{
    w.BeginLink("https://github.com/XenoAtom/XenoAtom.Terminal");
    w.Write("XenoAtom.Terminal");
    w.EndLink();
    w.Write("\n");
});
```

### Terminal graphics and inline images

Use `await terminal.Graphics.RefreshCapabilitiesAsync(cancellationToken)` to confirm graphics support
through a running VT input decoder. Positive replies update both `terminal.Graphics.Capabilities` and
`terminal.Capabilities.Graphics`. DA1 can advertise Sixel and ReGIS. A matching Kitty success reply
confirms Kitty support. ReGIS is reported as a capability flag. Missing replies preserve existing
capabilities, and explicit graphics policy still takes precedence.

Set `TerminalOptions.Graphics.DiscoverOnInputStart` to let a terminal instance schedule this
refresh in the background when input starts (off by default). On Windows, queries require active VT input;
use `TerminalWindowsVtInputDecoderMode.Enabled` to request it. Discovery waits for input initialization, including
any keyboard negotiation, before sending the query. Rendering can proceed with the initial
capabilities, and stopping input cancels a pending discovery. On Unix, a valid late Kitty
keyboard reply can enable extended keys after the initial keyboard probe has timed out.

For access to the individual replies, use
`await terminal.Graphics.QuerySupportAsync(cancellationToken)` to request primary device attributes
and a correlated Kitty graphics reply. This also requests DEC private mode 2026. A report that the
mode can be toggled enables synchronized output. A negative report suppresses new markers from
`terminal.PrivateMode(2026, ...)` and direct image writes, but an open frame can still be closed.
Raw `AnsiWriter` calls do not apply this policy; check `terminal.Capabilities.SupportsSynchronizedOutput`.
If DA1 arrives without a mode report, synchronized output is considered unsupported. If the
query times out without either reply, the previous capability or usual private-mode policy is preserved.
Use `QuerySynchronizedOutputAsync()` to query mode 2026 without sending image queries.
This explicit mode query ignores `Graphics.DisableProbing`, but setting
`XENOATOM_TERMINAL_GRAPHICS_PROBING=0` disables all graphics service queries. All probe batches end
with DA1. After a batch times out without DA1, subsequent batches are skipped until the untagged
reply is drained. Compatible concurrent queries share a batch, and other queries wait for the
active probe to finish. Canceling a caller cancels its wait independently of the shared probe.
The probe timeout (default 250 ms) covers readiness, waiting for the output lock and reply collection.
It cannot interrupt a synchronous write. Input shutdown waits for in-flight writes, and a native restart
waits for the previous worker to restore its terminal modes.
Cell size alone does not produce a geometry snapshot. Window dimensions and text rows and columns can establish
cell size if the terminal omits the cell-size reply.
The result includes the DA1 class and every feature code, reported pixel geometry and XTVERSION
identity, and separate masks for known and supported Kitty graphics features. The Kitty queries use
the protocol's optional feature reporting, with identity-based estimates for older Kitty versions.
A plain Kitty success reply confirms transmission but leaves optional features unknown. Read the
accumulated observations through `terminal.Capabilities.VtProbe`. Configured pixel geometry
continues to take precedence in `terminal.Graphics.Capabilities.PixelMetrics`.

Probed geometry is invalidated on resize, including when a resize occurs while a probe is pending. The next pixel query can refresh the geometry.

The result distinguishes a DA1 reply from a timeout and
reports any Kitty reply received before the fence. Keyboard and paste input stays on the normal
event stream. Full and mode-only probes do not alter the decoder mode or start input.
`QueryPixelMetricsAsync()` returns cached geometry when available. Otherwise, it can start input
if `ImplicitStartInput` is enabled and a VT decoder is available.

Applications that own an exclusive startup probe can call `terminal.ReplayStartupInput(events)`
before starting the input reader to preserve captured events in order.

`XenoAtom.Terminal` owns graphics capability detection and diagnostics. It does not decode images itself; direct image output is provided by the optional `XenoAtom.Terminal.Graphics` package.

```csharp
var capabilities = Terminal.Graphics.Capabilities;
Terminal.WriteLine($"Graphics={capabilities.PreferredProtocol}, State={capabilities.SupportState}");
foreach (var diagnostic in capabilities.Diagnostics)
{
    Terminal.WriteLine($"- {diagnostic}");
}
```

The detector selects Kitty graphics, Sixel, or iTerm2 inline images from explicit options, environment overrides, terminal environment variables, and backend capabilities. Windows Terminal is treated as a Sixel-capable terminal when `WT_SESSION`/`WT_PROFILE_ID`, the terminal name, or the Windows Terminal parent/console-host heuristic identifies it. Visual Studio debug sessions may launch a Windows Terminal window without propagating those `WT_*` variables, so `VSAPPIDNAME`/`__VSAPPIDDIR` are also treated as a diagnosable Sixel heuristic; set `XENOATOM_TERMINAL_GRAPHICS=none` if that debug host is actually a console without Sixel support.

Useful validation overrides:

```powershell
$env:XENOATOM_TERMINAL_GRAPHICS = "sixel"   # auto|none|kitty|iterm2|sixel
$env:XENOATOM_TERMINAL_CELL_SIZE = "9x18"   # optional WIDTHxHEIGHT cell metrics
```

To write an image directly, reference `XenoAtom.Terminal.Graphics`:

```csharp
using XenoAtom.Terminal.Graphics;

await TerminalGraphics.WriteImageAsync(
    TerminalImageSource.FromFile("logo.png"),
    new TerminalImageWriteOptions
    {
        CellSize = new TerminalImageSize(24, 12),
        ReserveCellArea = true,
        FallbackText = "[logo]\n",
    });
```

`TerminalImageWriteOptions.Quality` selects the filter used when an image is scaled to its target size: `Nearest` keeps hard
pixel edges and is the fastest, `Linear` interpolates, `Medium` adds mipmaps, and `High` (the default) uses a cubic filter to
enlarge and mipmaps to reduce. Use `Nearest` for pixel art or when frames are rasterized in real time.

Sixel output is cached by source identity/version, target size, pixel metrics, matte/quality settings, payload chunking, and
Sixel encoder options. Static images therefore decode, rasterize, palette-map, and produce their Sixel payload once per
unique request instead of repeating quantization on every redraw. Floyd-Steinberg dithering is disabled by default because
it is much more expensive than nearest-palette quantization; enable it only when the visual quality tradeoff is worth the
one-time encode cost for a cached/static image.

For high-throughput Sixel streams where speed is more important than adaptive color fidelity, use the fixed RGB332 palette:

```csharp
await TerminalGraphics.WriteImageAsync(
    frameSource,
    new TerminalImageWriteOptions
    {
        Protocol = TerminalGraphicsProtocol.Sixel,
        SixelOptions = new TerminalSixelEncoderOptions
        {
            PaletteMode = TerminalSixelPaletteMode.FixedRgb332,
            EnableDithering = false,
        },
    });
```

For retained UI controls, use `XenoAtom.Terminal.UI.Graphics.Image` and `TerminalImageGraphicsPresenter` from the UI packages.

## Console-like state (title, style, cursor, window)

### Title

```csharp
Terminal.Title = "My App";
```

### Style and colors (`AnsiStyle` / `AnsiColor`)

Terminal exposes style via `XenoAtom.Ansi` types. `AnsiColor` supports default colors and has an implicit converter from `ConsoleColor`.

```csharp
Terminal.ForegroundColor = (XenoAtom.Ansi.AnsiColor)ConsoleColor.Green;
Terminal.BackgroundColor = XenoAtom.Ansi.AnsiColor.Default;
Terminal.Decorations = XenoAtom.Ansi.AnsiDecorations.Bold;
```

> [!NOTE]
> These properties reflect style changes made via Terminal APIs. If raw ANSI is written outside of Terminal APIs, the tracked state can become inaccurate.

On Unix backends, capability detection combines environment hints (`TERM`, `COLORTERM`) with terminfo capabilities (`colors` plus truecolor extensions like `Tc`/`RGB` or `setrgbf`/`setrgbb`) to decide between 16-color, 256-color, and truecolor output. Terminfo is also used to refine features like alternate screen support and cursor visibility. You can still clamp/override the color result with `TerminalOptions.PreferredColorLevel`.

### Cursor

```csharp
Terminal.Cursor.Visible = false;
Terminal.Cursor.Position = new TerminalPosition(0, 0);
Terminal.Cursor.Style = XenoAtom.Ansi.AnsiCursorStyle.Bar;
Terminal.WriteLine("Top-left");
Terminal.Cursor.Visible = true;
```

Async position query:

```csharp
var pos = await Terminal.Cursor.GetPositionAsync();
```

Scoped cursor restore:

```csharp
using var _pos = Terminal.UseCursorPosition();
Terminal.SetCursorPosition(10, 5);
Terminal.WriteLine("Temporarily moved");
```

### Window and buffer sizes

The API mirrors `System.Console` where possible:

- `Terminal.WindowWidth`, `Terminal.WindowHeight`
- `Terminal.BufferWidth`, `Terminal.BufferHeight`
- `Terminal.LargestWindowWidth`, `Terminal.LargestWindowHeight`

### Clipboard

Terminal provides clipboard access via `Terminal.Clipboard`:

```csharp
Terminal.Clipboard.Text = "Hello from XenoAtom.Terminal";
var text = Terminal.Clipboard.Text;
```

The low-level clipboard API also supports named binary formats, so terminal applications can exchange image payloads
and other native clipboard representations without taking an image dependency:

```csharp
byte[] pngBytes = GetClipboardReadyPngBytes();

Terminal.Clipboard.TrySetData(TerminalClipboardFormats.Png, pngBytes);

if (Terminal.Clipboard.TryGetFormats(out var formats) &&
    formats.Contains(TerminalClipboardFormats.Png) &&
    Terminal.Clipboard.TryGetData(TerminalClipboardFormats.Png, out var pastedPng))
{
    UsePngBytes(pastedPng);
}
```

`TerminalClipboardFormats` provides normalized cross-platform identifiers for common formats:

- `text/plain`
- `text/html`
- `text/rtf`
- `image/png`
- `image/tiff`
- `application/x-win32-cf-dib`
- `application/x-win32-cf-dibv5`

Clipboard image/data APIs expose the raw bytes provided by the OS. XenoAtom.Terminal does not decode or convert
between image formats.

Clipboard support is platform-dependent:

- Windows: Win32 clipboard (`CF_UNICODETEXT`, registered formats such as `PNG`, and native DIB formats)
- macOS: AppKit pasteboard access for named formats; `pbcopy` / `pbpaste` remain a text fallback
- Linux: prefers `wl-copy` / `wl-paste` (Wayland), then `xclip` (X11) for named formats, then `xsel` as a text fallback

When a local system clipboard is not available (common in remote shells), Terminal can also set clipboard text via **OSC 52**
when ANSI output is enabled. You can disable this fallback via `TerminalOptions.EnableOsc52Clipboard`.

Async helpers are available when you want timeout/cancellation:

```csharp
var text = await Terminal.Clipboard.GetTextAsync(timeoutMs: 500);
await Terminal.Clipboard.TrySetTextAsync("Hello".AsMemory(), timeoutMs: 500);
var image = await Terminal.Clipboard.GetDataAsync(TerminalClipboardFormats.Png, timeoutMs: 500);
```

## Input

XenoAtom.Terminal uses a single unified event stream for input. This is the preferred API for TUIs.

On Windows, some hosts can deliver input as ANSI/VT sequences when the console input mode enables `ENABLE_VIRTUAL_TERMINAL_INPUT`.
Terminal will only use the VT decoder when that flag is enabled (or if you request enabling it via `TerminalOptions.WindowsVtInputDecoder`).

Extended key modifiers are supported in two ways. Native Windows console input reports modifier state directly, so `TerminalKeyEvent.Modifiers` can include Shift even for text-producing keys. On ANSI/VT Unix terminals, the input loop probes for the Kitty keyboard protocol (`CSI ? u` plus a device-attributes sentinel); when supported it pushes Kitty keyboard disambiguation mode and pops it on input shutdown. Check `Terminal.Capabilities.SupportsExtendedKeys` and `Terminal.Capabilities.ExtendedKeyProtocol` after input has started to see whether extended keys are active (`WindowsConsole` or `KittyKeyboard`).

```csharp
// Resize events are published automatically when supported.
// Mouse and bracketed paste are opt-in because enabling them can change terminal behavior (selection/paste semantics).
using var _mouse = Terminal.EnableMouseInput(TerminalMouseMode.Drag);
using var _paste = Terminal.EnableBracketedPasteInput();

await foreach (var ev in Terminal.ReadEventsAsync())
{
    if (ev is TerminalKeyEvent { Key: TerminalKey.Escape })
        break;
}
```

### Why mouse and bracketed paste are opt-in

- Mouse reporting can disable the terminal's own selection UI (and on Windows console it disables Quick Edit), so apps should enable it only when needed.
- Bracketed paste changes how pasted text is delivered (as `TerminalPasteEvent` instead of regular text), which not all apps want.
- On Windows, bracketed paste requires VT input decoding (`ENABLE_VIRTUAL_TERMINAL_INPUT`). If your host doesn't provide VT input sequences, `EnableBracketedPasteInput()` won't produce `TerminalPasteEvent`.

### Important: do not mix Console input APIs

When the input loop is running, do not call `Console.ReadKey`, `Console.ReadLine`, `Console.KeyAvailable`, etc. They read from the same underlying stream and will steal input.

### Event types

The default input stream can publish:

- `TerminalKeyEvent` (non-text keys and some control sequences)
- `TerminalTextEvent` (text input)
- `TerminalPasteEvent` (bracketed paste text when enabled/supported)
- `TerminalMouseEvent` (mouse move/down/up/drag/wheel)
- `TerminalResizeEvent` (terminal resized)
- `TerminalSignalEvent` (interrupt/break)

### ReadKey / KeyAvailable (Console-like)

```csharp
Terminal.StartInput();
if (Terminal.KeyAvailable)
{
    var key = Terminal.ReadKey(intercept: true);
    var consoleKeyInfo = key.ToConsoleKeyInfo();
}
```

### Ctrl+C behavior

By default, Ctrl+C/Ctrl+Break are published as `TerminalSignalEvent` (and can interrupt reads).
If you want Console-like behavior where Ctrl+C is treated as input:

```csharp
Terminal.TreatControlCAsInput = true;
```

## ReadLine editor

`Terminal.ReadLineAsync(...)` is built on the terminal event stream (so apps don't need `Console.ReadLine`).

When supported (interactive output + cursor positioning), it provides an in-terminal editor; otherwise it falls back to a simple non-editing mode.

### Basic usage

```csharp
Terminal.StartInput();
var line = await Terminal.ReadLineAsync(new TerminalReadLineOptions { Echo = true });
```

### Prompt (plain or markup)

Use `Prompt` for plain text prompts, or `PromptMarkup` for styled prompts:

```csharp
var counter = 1;
var options = new TerminalReadLineOptions
{
    Echo = true,
    PromptMarkup = () => $"[gray]{counter++}[/] [cyan]>[/] ",
};

var line = await Terminal.ReadLineAsync(options);
```

### History (scoped, not global)

History lives on `TerminalReadLineOptions` so you can scope/share it explicitly:

```csharp
Terminal.StartInput();
var options = new TerminalReadLineOptions { Echo = true, PromptMarkup = () => "[cyan]>[/] " };

while (true)
{
    var line = await Terminal.ReadLineAsync(options);
    if (line is null || line.Length == 0) break;
}
```

### Completion (Tab)

```csharp
var options = new TerminalReadLineOptions
{
    Echo = true,
    CompletionHandler = static (text, cursor, selectionStart, selectionLength) =>
    {
        _ = selectionStart;
        _ = selectionLength;

        // Return candidates, then press Tab repeatedly to cycle through them until you type another key.
        return new TerminalReadLineCompletion
        {
            Handled = true,
            Candidates = ["help", "hello", "helium"],
            ReplaceStart = 0,
            ReplaceLength = cursor,
        };
    },
};
```

### Extending the editor (custom key/mouse handlers)

Use `KeyHandler` and `MouseHandler` to react to keys (including `Esc`, `F1`..`F12`, etc.) or mouse input.
Handlers receive a `TerminalReadLineController` that can edit the line:

```csharp
var options = new TerminalReadLineOptions
{
    Echo = true,
    KeyHandler = static (ctl, key) =>
    {
        if (key.Key == TerminalKey.Escape) ctl.Cancel();
        if (key.Key == TerminalKey.F2) ctl.Insert(" --flag".AsSpan());
        if (key.Key == TerminalKey.F3) ctl.SetCursorIndex(0);
        if (key.Key == TerminalKey.F4) ctl.Select(0, ctl.Length);
    },
};
```

### Mouse editing (optional)

Mouse-based cursor positioning and selection is opt-in:

```csharp
using var _mouse = Terminal.EnableMouseInput(TerminalMouseMode.Drag);
var line = await Terminal.ReadLineAsync(new TerminalReadLineOptions { EnableMouseEditing = true });
```

`EnableMouseInput(...)` enables mouse reporting and ensures mouse events are published by the input loop.

#### Why mouse “does nothing” in terminals

Most terminal emulators (including Windows Terminal) use the mouse for **their own UI** by default (text selection, copy/paste, context menus).
Applications only receive mouse events after they explicitly enable *mouse reporting*.

When mouse reporting is enabled, the terminal typically stops doing its own text selection and instead sends mouse events to the application.
In many terminals you can still force “terminal selection” by holding a modifier (commonly **Shift**) while dragging.

### Rendering and styling the editable line

Use `MarkupRenderer` to control how the visible slice of the line is rendered (e.g. highlighting matches or selection):

```csharp
var options = new TerminalReadLineOptions
{
    Echo = true,
    MarkupRenderer = static (text, cursor, viewStart, viewLength, selectionStart, selectionLength)
        => XenoAtom.Ansi.AnsiMarkup.Escape(text.Slice(viewStart, viewLength)),
};
```

### Fixed-width view, ellipsis, max length

For constrained UI regions, use:

- `ViewWidth` (cells) to restrict the visible editing region
- `ShowEllipsis` / `Ellipsis` to indicate truncation
- `MaxLength` to cap input length

### Undo/redo, reverse search, key bindings

The interactive editor includes a few “readline-style” behaviors by default:

- Undo/redo: Ctrl+Z / Ctrl+Y
- Reverse incremental history search: Ctrl+R

You can customize bindings via `TerminalReadLineOptions.KeyBindings`:

```csharp
var bindings = TerminalReadLineKeyBindings.CreateDefault();
bindings.Bind(TerminalKey.Left, TerminalModifiers.None, TerminalReadLineCommand.Ignore); // disable Left

var options = new TerminalReadLineOptions
{
    Echo = true,
    KeyBindings = bindings,
};
```

For Ctrl+letter bindings, use `TerminalChar` for readability:

```csharp
bindings.BindChar(TerminalChar.CtrlA, TerminalModifiers.Ctrl, TerminalReadLineCommand.CursorHome);
bindings.BindChar(TerminalChar.Ctrl('E'), TerminalModifiers.Ctrl, TerminalReadLineCommand.CursorEnd);
```

`TerminalKeyGesture` can also format and parse gestures:

```csharp
var gesture = TerminalKeyGesture.Parse("CTRL+R");
Console.WriteLine(gesture); // CTRL+R
```

### Text utilities (cell width, word boundaries)

For higher-level controls (layout, clipping, hit testing), use `TerminalTextUtility`:

```csharp
var cells = TerminalTextUtility.GetWidth("A😃中".AsSpan());
TerminalTextUtility.TryGetIndexAtCell("hello world".AsSpan(), cellOffset: 6, out var index);

var wordStart = TerminalTextUtility.GetWordStart("hello_world".AsSpan(), index: 8);
var wordEnd = TerminalTextUtility.GetWordEnd("hello_world".AsSpan(), index: 8);
```

Width and hit testing are grapheme-cluster aware (emoji/ZWJ/combining sequences are treated as a single unit):

```csharp
var emojiCells = TerminalTextUtility.GetWidth("\U0001F5C3\uFE0F".AsSpan()); // 🗃️ => 2
```

### Cancellation and newline emission

- Ctrl+C copies the current selection when present; otherwise it cancels the editor (throws `OperationCanceledException`).
- Ctrl+X cuts the selection (or the whole line when nothing is selected) to the clipboard.
- Ctrl+V pastes clipboard text.
- Set `EmitNewLineOnAccept = false` to accept without writing a newline.

If `TerminalOptions.ImplicitStartInput` is disabled, callers must start input explicitly (e.g. `Terminal.StartInput()`) before calling `ReadLineAsync`.

## Troubleshooting

Some operations depend on the current backend and host terminal; unsupported operations can become no-ops unless `TerminalOptions.StrictMode` is enabled. When in doubt, check the API/XML docs for notes about host requirements.

| Symptom | Likely cause | Fix |
|---|---|---|
| No mouse events | Mouse reporting isn't enabled | Wrap your code in `using var _ = Terminal.EnableMouseInput(...)` and ensure input is running (`Terminal.StartInput()`). |
| No `TerminalPasteEvent` on Windows | VT input decoding not active (or host doesn't emit VT sequences) | Use Windows Terminal / a VT-capable host and set `TerminalOptions.WindowsVtInputDecoder = Enabled` (or `Auto` if your host already enables it). Then use `using var _ = Terminal.EnableBracketedPasteInput();`. |
| Terminal selection/copy stops working | Mouse reporting replaces the terminal's own selection UI | Hold **Shift** while dragging in most terminals, or disable mouse reporting when not needed. |
| ReadLine editor is "basic" (no cursor movement) | Output is redirected or cursor positioning is unavailable | Run on an interactive terminal; avoid piping output; if needed for colors only, use `TerminalOptions.ForceAnsi`. |
| Clipboard on Linux does nothing | No clipboard provider installed or no GUI session | Install `wl-copy`/`wl-paste` (Wayland) or `xclip` for named formats (`xsel` only supports text). |
| Clipboard set doesn't work over SSH | No local system clipboard | Enable OSC 52 fallback (`TerminalOptions.EnableOsc52Clipboard`, enabled by default) and use a terminal that supports it. |
| Windows mouse doesn’t work in some terminals | The host may require VT input mode for certain sequences | Set `TerminalOptions.WindowsVtInputDecoder = Enabled`. |
| Unexpected input when mixing with `Console.*` | `Console.ReadLine/ReadKey` consumes the same stream | When input is running, use `Terminal.ReadEventsAsync`/`ReadLineAsync` instead of `Console.*`. |

## Scopes

Scoped operations restore terminal state reliably when disposed:

```csharp
using var _title = Terminal.UseTitle("My App");
using var _alt = Terminal.UseAlternateScreen();
using var _cursor = Terminal.HideCursor();
using var _raw = Terminal.UseRawMode();
using var _paste = Terminal.EnableBracketedPaste();

Terminal.Clear();
Terminal.WriteLine("Hello from the alternate screen");
```

### Raw mode (cbreak vs raw)

`Terminal.UseRawMode()` defaults to **CBreak**, which is the recommended portable default for TUIs:

- Disables line buffering (characters are available immediately).
- Disables echo.
- On Unix, disables **software flow control** so Ctrl+S / Ctrl+Q are delivered as input (instead of pausing/resuming output).
- On Unix, disables CR-to-NL translation so Enter typically yields `'\r'` (matching Windows), while some terminals can still produce `'\n'` for Ctrl+Enter.
- On Windows, keeps processed input by default so Ctrl+C remains a signal unless `TerminalOptions.TreatControlCAsInput` is enabled.

`Terminal.UseRawMode(TerminalRawModeKind.Raw)` is more invasive (Unix `cfmakeraw` / Windows processed input off) and is intended for scenarios that truly need the lowest-level input behavior.

## Testing

Use the in-memory backend for deterministic tests (captures output and lets you inject events):

```csharp
using XenoAtom.Terminal.Backends;

var backend = new InMemoryTerminalBackend();
Terminal.Initialize(backend);
Terminal.StartInput(new TerminalInputOptions { EnableMouseEvents = false });

var task = Terminal.ReadLineAsync(new TerminalReadLineOptions { Echo = false }).AsTask();
backend.PushEvent(new TerminalTextEvent { Text = "abc" });
backend.PushEvent(new TerminalKeyEvent { Key = TerminalKey.Enter });

var line = await task;
var outText = backend.GetOutText();
```

`PushEvent` publishes an already decoded event. To exercise the real VT input decoding instead (the path a real terminal's bytes take on Unix, and on Windows in VT input mode), feed raw input with `FeedInput`. It is decoded with the options passed to `StartInput`, so mouse reports require `EnableMouseEvents`, and pending partial sequences are flushed after each call as when the input goes idle (a lone `ESC` becomes an Escape key); pass `isFinalChunk: false` to feed a sequence in several chunks:

```csharp
Terminal.StartInput(new TerminalInputOptions { EnableMouseEvents = true, MouseMode = TerminalMouseMode.Clicks });

backend.FeedInput("\x1b[A");            // Up arrow
backend.FeedInput("\x1b[<0;3;2M");      // SGR mouse: left button down at (2, 1)
backend.FeedInput("\x1b[", isFinalChunk: false);
backend.FeedInput("B");                 // Down arrow, decoded across two chunks
```

## Samples

- `samples/HelloImage` displays a small markup header and a sample image with terminal graphics.
- `samples/HelloTerminal` prints all input events and demonstrates scopes.
- `samples/HelloReadLine` demonstrates the interactive editor (prompt markup, history, selection, mouse, completion, custom handlers).
- `samples/LogTerminal` prints colored pseudo log lines and is run in CI to validate ANSI output.
