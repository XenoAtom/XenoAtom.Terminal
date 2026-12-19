// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Terminal.Internal;

namespace XenoAtom.Terminal.Tests;

[TestClass]
public sealed class VtInputDecoderTests
{
    [TestMethod]
    public void Decode_CsiArrowKey_ProducesKeyEvent()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[A".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.Up, key.Key);
    }

    [TestMethod]
    [DataRow("\x1b[1;5P", TerminalKey.F1)]
    [DataRow("\x1b[1;5Q", TerminalKey.F2)]
    [DataRow("\x1b[1;5R", TerminalKey.F3)]
    [DataRow("\x1b[1;5S", TerminalKey.F4)]
    [DataRow("\x1b[15;5~", TerminalKey.F5)]
    [DataRow("\x1b[17;5~", TerminalKey.F6)]
    [DataRow("\x1b[18;5~", TerminalKey.F7)]
    [DataRow("\x1b[19;5~", TerminalKey.F8)]
    [DataRow("\x1b[20;5~", TerminalKey.F9)]
    [DataRow("\x1b[21;5~", TerminalKey.F10)]
    [DataRow("\x1b[23;5~", TerminalKey.F11)]
    [DataRow("\x1b[24;5~", TerminalKey.F12)]
    public void Decode_CtrlFunctionKey_ProducesKeyEvent(string sequence, TerminalKey expectedKey)
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode(sequence.AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(expectedKey, key.Key);
        Assert.AreEqual(TerminalModifiers.Ctrl, key.Modifiers);
    }

    [TestMethod]
    public void Decode_CsiR_IsKeyEvent_WhenCursorPositionReportIsNotExpected()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var reportReceived = false;

        decoder.Decode("\x1b[1;5R".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster, _ =>
        {
            reportReceived = true;
            return false;
        });

        Assert.IsTrue(reportReceived);
        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.F3, key.Key);
        Assert.AreEqual(TerminalModifiers.Ctrl, key.Modifiers);
    }

    [TestMethod]
    public void Decode_CsiR_IsConsumed_WhenCursorPositionReportIsExpected()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var reportReceived = false;

        decoder.Decode("\x1b[1;5R".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster, _ =>
        {
            reportReceived = true;
            return true;
        });

        Assert.IsTrue(reportReceived);
        Assert.IsFalse(broadcaster.TryReadEvent(out _));
    }

    [TestMethod]
    public void Decode_EscapeKey_RequiresFinalFlushInStreamingMode()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b".AsSpan(), isFinalChunk: false, options: new TerminalInputOptions(), broadcaster);
        Assert.IsFalse(broadcaster.TryReadEvent(out _));

        decoder.Decode(ReadOnlySpan<char>.Empty, isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.Escape, key.Key);
    }

    [TestMethod]
    public void Decode_AltChar_EscToken_ProducesAltModifiedKey()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode(("\x1b" + "a").AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.Unknown, key.Key);
        Assert.AreEqual('a', key.Char);
        Assert.IsTrue(key.Modifiers.HasFlag(TerminalModifiers.Alt));
    }

    [TestMethod]
    public void Decode_BracketedPaste_ProducesPasteEvent()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[200~hello\x1b[201~".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var paste = (TerminalPasteEvent)ev;
        Assert.AreEqual("hello", paste.Text);
    }

    [TestMethod]
    public void Decode_BracketedPaste_NormalizesLineEndings()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[200~a\rb\r\nc\n\x1b[201~".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var paste = (TerminalPasteEvent)ev;
        Assert.AreEqual("a\nb\nc\n", paste.Text);
    }

    [TestMethod]
    public void Decode_BracketedPaste_Chunked_ProducesPasteEvent()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        // Windows VT input can deliver sequences character-by-character; ensure streaming decode works.
        const string input = "\x1b[200~hello\x1b[201~";
        Span<char> one = stackalloc char[1];
        foreach (var ch in input)
        {
            one[0] = ch;
            decoder.Decode(one, isFinalChunk: false, options: new TerminalInputOptions(), broadcaster);
        }

        decoder.Decode(ReadOnlySpan<char>.Empty, isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        Assert.IsInstanceOfType(ev, typeof(TerminalPasteEvent));
        Assert.AreEqual("hello", ((TerminalPasteEvent)ev).Text);
        Assert.IsFalse(broadcaster.TryReadEvent(out _));
    }

    [TestMethod]
    public void Decode_SgrMouseEvent_RequiresMouseEnabled()
    {
        using var decoder = new VtInputDecoder();

        using var broadcasterDisabled = new TerminalEventBroadcaster();
        decoder.Decode("\x1b[<0;10;5M".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions { EnableMouseEvents = false }, broadcasterDisabled);
        Assert.IsFalse(broadcasterDisabled.TryReadEvent(out _));

        using var broadcasterEnabled = new TerminalEventBroadcaster();
        decoder.Decode("\x1b[<0;10;5M".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions { EnableMouseEvents = true }, broadcasterEnabled);

        Assert.IsTrue(broadcasterEnabled.TryReadEvent(out var ev));
        var mouse = (TerminalMouseEvent)ev;
        Assert.AreEqual(TerminalMouseKind.Down, mouse.Kind);
        Assert.AreEqual(TerminalMouseButton.Left, mouse.Button);
        Assert.AreEqual(9, mouse.X);
        Assert.AreEqual(4, mouse.Y);
    }

    [TestMethod]
    public void Decode_CtrlC_ControlChar_PublishesSignal_WhenCaptureEnabled()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode(TerminalChar.CtrlC.ToString().AsSpan(), isFinalChunk: true, options: new TerminalInputOptions { CaptureCtrlC = true, TreatControlCAsInput = false }, broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var first));
        Assert.IsInstanceOfType(first, typeof(TerminalSignalEvent));
        Assert.AreEqual(TerminalSignalKind.Interrupt, ((TerminalSignalEvent)first).Kind);

        Assert.IsTrue(broadcaster.TryReadEvent(out var second));
        Assert.IsInstanceOfType(second, typeof(TerminalKeyEvent));
        Assert.AreEqual(TerminalChar.CtrlC, ((TerminalKeyEvent)second).Char);
    }

    [TestMethod]
    public void Decode_KittyShiftEnter_ProducesShiftEnterKeyEvent()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[13;2u".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.Enter, key.Key);
        Assert.AreEqual('\r', key.Char);
        Assert.AreEqual(TerminalModifiers.Shift, key.Modifiers);
        Assert.IsFalse(broadcaster.TryReadEvent(out _));
    }

    [TestMethod]
    public void Decode_KittyCtrlI_DistinguishesFromTab()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[105;5u".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.Unknown, key.Key);
        Assert.AreEqual(TerminalChar.CtrlI, key.Char);
        Assert.AreEqual(TerminalModifiers.Ctrl, key.Modifiers);
    }

    [TestMethod]
    public void Decode_KittyCtrlA_MapsControlCharacter()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[97;5u".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.Unknown, key.Key);
        Assert.AreEqual(TerminalChar.CtrlA, key.Char);
        Assert.AreEqual(TerminalModifiers.Ctrl, key.Modifiers);
    }

    [TestMethod]
    public void Decode_KittyRegularKey_MapsUnicodeCharacter()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[97u".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var ev));
        var key = (TerminalKeyEvent)ev;
        Assert.AreEqual(TerminalKey.Unknown, key.Key);
        Assert.AreEqual('a', key.Char);
        Assert.AreEqual(TerminalModifiers.None, key.Modifiers);

        Assert.IsTrue(broadcaster.TryReadEvent(out var textEvent));
        Assert.AreEqual("a", ((TerminalTextEvent)textEvent).Text);
    }

    [TestMethod]
    public void Decode_KittyAssociatedText_ProducesKeyAndTextEvents()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[97;2;65u".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var first));
        var key = (TerminalKeyEvent)first;
        Assert.AreEqual(TerminalKey.Unknown, key.Key);
        Assert.AreEqual('A', key.Char);
        Assert.AreEqual(TerminalModifiers.Shift, key.Modifiers);

        Assert.IsTrue(broadcaster.TryReadEvent(out var second));
        var text = (TerminalTextEvent)second;
        Assert.AreEqual("A", text.Text);
    }

    [TestMethod]
    public void Decode_KittyCtrlC_PublishesSignal_WhenCaptureEnabled()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();

        decoder.Decode("\x1b[99;5u".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions { CaptureCtrlC = true, TreatControlCAsInput = false }, broadcaster);

        Assert.IsTrue(broadcaster.TryReadEvent(out var first));
        Assert.IsInstanceOfType(first, typeof(TerminalSignalEvent));
        Assert.AreEqual(TerminalSignalKind.Interrupt, ((TerminalSignalEvent)first).Kind);

        Assert.IsTrue(broadcaster.TryReadEvent(out var second));
        var key = (TerminalKeyEvent)second;
        Assert.AreEqual(TerminalKey.Unknown, key.Key);
        Assert.AreEqual(TerminalChar.CtrlC, key.Char);
        Assert.AreEqual(TerminalModifiers.Ctrl, key.Modifiers);
    }

    [TestMethod]
    public void Decode_KittyQueryReply_IsConsumedByKeyboardProbeCoordinator()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var keyboardProbeCoordinator = new TerminalKeyboardProbeCoordinator();

        keyboardProbeCoordinator.BeginKittyKeyboardQuery();
        decoder.Decode("\x1b[?25u".AsSpan(), isFinalChunk: true, options: new TerminalInputOptions(), broadcaster, keyboardProbeCoordinator: keyboardProbeCoordinator);

        Assert.IsTrue(keyboardProbeCoordinator.HasObservedKittyKeyboardReply);
        Assert.IsFalse(keyboardProbeCoordinator.TryGetKittyKeyboardQueryResult(out _));
        decoder.Decode("\x1b[?64c", true, null, broadcaster, keyboardProbeCoordinator: keyboardProbeCoordinator);
        Assert.IsTrue(keyboardProbeCoordinator.TryGetKittyKeyboardQueryResult(out var flags));
        Assert.AreEqual(25, flags);
        Assert.IsFalse(broadcaster.TryReadEvent(out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Decode_LateKeyboardDa1DoesNotCompleteGraphicsBatch(bool keyboardReplied)
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        using var backend = new XenoAtom.Terminal.Backends.VirtualTerminalBackend(TextWriter.Null, TextWriter.Null);
        var probeBackend = (ITerminalGraphicsProbeBackend)backend;
        var graphics = probeBackend.GraphicsProbeCoordinator;
        var keyboard = new TerminalKeyboardProbeCoordinator();
        backend.StartInput(new TerminalInputOptions());
        keyboard.BeginKittyKeyboardQuery();
        if (keyboardReplied)
        {
            decoder.Decode("\x1b[?1u", true, null, broadcaster, keyboardProbeCoordinator: keyboard);
        }
        keyboard.EndKittyKeyboardQuery();
        var pending = graphics.QuerySupportAsync(probeBackend, Timeout.InfiniteTimeSpan, CancellationToken.None).AsTask();
        if (!keyboardReplied)
        {
            decoder.Decode("\x1b[?0u", true, null, broadcaster, graphicsProbeCoordinator: graphics, keyboardProbeCoordinator: keyboard);
        }
        Assert.IsTrue(keyboard.HasObservedKittyKeyboardReply);
        decoder.Decode("\x1b[?65;3c", true, null, broadcaster, graphicsProbeCoordinator: graphics, keyboardProbeCoordinator: keyboard);
        Assert.IsFalse(pending.IsCompleted);
        decoder.Decode("\x1b[?2026;2$y\x1b[?64;4c", true, null, broadcaster, graphicsProbeCoordinator: graphics, keyboardProbeCoordinator: keyboard);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(64, result?.DeviceClass);
        Assert.IsTrue(result?.SynchronizedOutputSupported);
        Assert.IsTrue(result?.SupportsSixel);
        Assert.IsFalse(result?.SupportsRegis);
    }

    [TestMethod]
    public void Decode_EchoedOrMalformedKeyboardQueryDoesNotEnableKeyboard()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var keyboard = new TerminalKeyboardProbeCoordinator();
        keyboard.BeginKittyKeyboardQuery();
        decoder.Decode("\x1b[?u\x1b[?1;2u\x1b[?64c", true, null, broadcaster, keyboardProbeCoordinator: keyboard);
        Assert.IsTrue(keyboard.TryGetKittyKeyboardQueryResult(out var flags));
        Assert.IsNull(flags);
        Assert.IsFalse(broadcaster.TryReadEvent(out _));
    }

    [TestMethod]
    public async Task Decode_IdlePollDoesNotSplitProbeRepliesIntoKeys()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        using var output = new StringWriter();
        using var backend = new XenoAtom.Terminal.Backends.VirtualTerminalBackend(output, TextWriter.Null);
        backend.Initialize(new TerminalOptions());
        backend.StartInput(new TerminalInputOptions());
        var probeBackend = (ITerminalGraphicsProbeBackend)backend;
        var graphics = probeBackend.GraphicsProbeCoordinator;
        var pending = graphics.QuerySupportAsync(probeBackend, TimeSpan.FromSeconds(1), CancellationToken.None);
        var id = System.Text.RegularExpressions.Regex.Match(output.ToString(), @"\x1b_Gi=(\d+),").Groups[1].Value;
        foreach (var chunk in new[] { "\x1b_Gi=", id + ";OK\x1b\\\x1bP>|Term", "(1)\x1b\\\x1b[?20", "26;2$y\x1b[?64;", "4c" })
        {
            decoder.Decode(chunk, false, null, broadcaster, graphicsProbeCoordinator: graphics);
            decoder.Decode([], true, null, broadcaster, graphicsProbeCoordinator: graphics, isIdlePoll: true);
        }

        Assert.IsFalse(broadcaster.TryReadEvent(out _));
        var result = await pending;
        Assert.AreEqual("OK", result?.KittyReply?.Status);
        Assert.AreEqual("Term(1)", result?.TerminalIdentity);
        Assert.IsTrue(result?.SynchronizedOutputSupported);
        Assert.IsTrue(result?.SupportsSixel);
    }

    [TestMethod]
    public void Decode_IdlePollWithoutPendingProbeFlushesPartialSequence()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var graphics = new TerminalGraphicsProbeCoordinator();

        // Alt+[ sends ESC [. Without a probe it must not wait for the rest of a CSI and turn the next key into an arrow.
        decoder.Decode("\x1b[", false, null, broadcaster, graphicsProbeCoordinator: graphics);
        decoder.Decode([], true, null, broadcaster, graphicsProbeCoordinator: graphics, isIdlePoll: true);
        decoder.Decode("A", false, null, broadcaster, graphicsProbeCoordinator: graphics);

        Assert.IsTrue(broadcaster.TryReadEvent(out var key));
        Assert.AreEqual('A', ((TerminalKeyEvent)key).Char);
        Assert.AreNotEqual(TerminalKey.Up, ((TerminalKeyEvent)key).Key);
        Assert.IsTrue(broadcaster.TryReadEvent(out var text));
        Assert.AreEqual("A", ((TerminalTextEvent)text).Text);
        Assert.IsFalse(broadcaster.TryReadEvent(out _));
    }

    [TestMethod]
    public void Decode_KeyboardReplyAfterDa1DoesNotEnableKeyboard()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var keyboard = new TerminalKeyboardProbeCoordinator();
        keyboard.BeginKittyKeyboardQuery();
        keyboard.EndKittyKeyboardQuery();
        decoder.Decode("\x1b[?64c\x1b[?0u", true, null, broadcaster, keyboardProbeCoordinator: keyboard);
        Assert.IsFalse(keyboard.HasObservedKittyKeyboardReply);
    }

    [TestMethod]
    public void Decode_KeyboardReplyAfterFailedWriteDoesNotEnableKeyboard()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var keyboard = new TerminalKeyboardProbeCoordinator();
        keyboard.BeginKittyKeyboardQuery();
        keyboard.EndKittyKeyboardQuery(sent: false);
        decoder.Decode("\x1b[?0u", true, null, broadcaster, keyboardProbeCoordinator: keyboard);
        Assert.IsFalse(keyboard.HasObservedKittyKeyboardReply);
    }

    [TestMethod]
    public void Decode_KeyboardProbeDoesNotConsumePastedReplies()
    {
        using var decoder = new VtInputDecoder();
        using var broadcaster = new TerminalEventBroadcaster();
        var keyboard = new TerminalKeyboardProbeCoordinator();
        keyboard.BeginKittyKeyboardQuery();
        decoder.Decode("\x1b[200~\x1b[?1u\x1b[?64c\x1b[201~", true, null, broadcaster, keyboardProbeCoordinator: keyboard);
        Assert.IsFalse(keyboard.TryGetKittyKeyboardQueryResult(out _));
        Assert.IsTrue(broadcaster.TryReadEvent(out var paste));
        Assert.AreEqual("\x1b[?1u\x1b[?64c", ((TerminalPasteEvent)paste).Text);
        decoder.Decode("\x1b[?64c", true, null, broadcaster, keyboardProbeCoordinator: keyboard);
        Assert.IsTrue(keyboard.TryGetKittyKeyboardQueryResult(out var flags));
        Assert.IsNull(flags);
    }
}
