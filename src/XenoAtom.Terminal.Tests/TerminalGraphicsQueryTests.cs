// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.RegularExpressions;
using XenoAtom.Terminal.Backends;

namespace XenoAtom.Terminal.Tests;

[TestClass]
public sealed class TerminalGraphicsQueryTests
{
    [TestMethod]
    public async Task QuerySupportAsync_CorrelatesKittyAndDa1WithoutTakingInput()
    {
        using var output = new StringWriter();
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null));
        terminal.StartInput();
        var backend = (VirtualTerminalBackend)terminal.Backend;
        var pending = terminal.Graphics.QuerySupportAsync().AsTask();
        var id = ReadQueryId(output);
        backend.FeedInput("\x1b[A\x1b_Gi=99;ERR\x1b\\");
        Assert.IsFalse(pending.IsCompleted);

        backend.FeedInput($"\x1b_Gi={id};OK\x1b\\\x1b[?64;3;", isFinalChunk: false);
        Assert.IsFalse(pending.IsCompleted);
        backend.FeedInput("4c\x1b[B");
        var result = await pending;
        Assert.IsNotNull(result);
        Assert.IsTrue(result.Value.DeviceAttributesReceived);
        Assert.IsTrue(result.Value.SupportsSixel);
        Assert.IsTrue(result.Value.SupportsRegis);
        Assert.AreEqual("OK", result.Value.KittyReply?.Status);
        Assert.IsTrue(terminal.TryReadEvent(out var up));
        Assert.AreEqual(TerminalKey.Up, ((TerminalKeyEvent)up).Key);
        Assert.IsTrue(terminal.TryReadEvent(out var down));
        Assert.AreEqual(TerminalKey.Down, ((TerminalKeyEvent)down).Key);
        Assert.IsFalse(terminal.TryReadEvent(out _));
    }

    [TestMethod]
    public async Task QuerySupportAsync_HandlesSingleCharacterInputChunks()
    {
        using var output = new StringWriter();
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null));
        terminal.StartInput();
        var pending = terminal.Graphics.QuerySupportAsync().AsTask();
        var response = $"\x1b_Gi={ReadQueryId(output)};OK\x1b\\\x1b[?65;1;3;4;314c";
        var backend = (VirtualTerminalBackend)terminal.Backend;
        for (var index = 0; index < response.Length; index++)
        {
            backend.FeedInput(response.AsSpan(index, 1), isFinalChunk: false);
        }

        var result = await pending;
        Assert.IsNotNull(result);
        Assert.IsTrue(result.Value.DeviceAttributesReceived);
        Assert.IsTrue(result.Value.SupportsSixel);
        Assert.IsTrue(result.Value.SupportsRegis);
        Assert.AreEqual("OK", result.Value.KittyReply?.Status);
    }

    [TestMethod]
    public async Task QuerySupportAsync_CancellationReleasesTheRequest()
    {
        using var output = new StringWriter();
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null));
        terminal.StartInput();
        using var cancellation = new CancellationTokenSource();
        var canceled = terminal.Graphics.QuerySupportAsync(cancellation.Token).AsTask();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await terminal.Graphics.QuerySupportAsync());
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await canceled);

        var pending = terminal.Graphics.QuerySupportAsync().AsTask();
        ((VirtualTerminalBackend)terminal.Backend).FeedInput("\x1b[?64c");
        var result = await pending;
        Assert.IsNotNull(result);
        Assert.IsTrue(result.Value.DeviceAttributesReceived);
        Assert.IsFalse(result.Value.SupportsSixel);
        Assert.IsNull(result.Value.KittyReply);
    }

    [TestMethod]
    public async Task QuerySupportAsync_TimeoutReturnsPartialReplyAndRetainsPaste()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromMilliseconds(250);
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();
        var backend = (VirtualTerminalBackend)terminal.Backend;
        var pending = terminal.Graphics.QuerySupportAsync().AsTask();
        var id = ReadQueryId(output);
        backend.FeedInput("\x1b[200~text\x1b[?64;4c\x1b[201~");
        backend.FeedInput($"\x1b_Gi={id};OK\x1b\\");
        var result = await pending;

        Assert.IsNotNull(result);
        Assert.IsFalse(result.Value.DeviceAttributesReceived);
        Assert.AreEqual("OK", result.Value.KittyReply?.Status);
        Assert.IsTrue(terminal.TryReadEvent(out var paste));
        Assert.AreEqual("text\x1b[?64;4c", ((TerminalPasteEvent)paste).Text);
    }

    [TestMethod]
    public async Task RefreshCapabilitiesAsync_PublishesConfirmedProtocolsAndRegis()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProtocolOrder = [TerminalGraphicsProtocol.Sixel, TerminalGraphicsProtocol.Kitty];
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();

        var pending = terminal.Graphics.RefreshCapabilitiesAsync();
        var id = ReadQueryId(output);
        ((VirtualTerminalBackend)terminal.Backend).FeedInput($"\x1b_Gi={id};OK\x1b\\\x1b[?64;3;4c");

        var capabilities = await pending;
        Assert.AreSame(capabilities, terminal.Graphics.Capabilities);
        Assert.AreSame(capabilities, terminal.Capabilities.Graphics);
        CollectionAssert.Contains(capabilities.SupportedProtocols.ToArray(), TerminalGraphicsProtocol.Kitty);
        CollectionAssert.Contains(capabilities.SupportedProtocols.ToArray(), TerminalGraphicsProtocol.Sixel);
        Assert.AreEqual(TerminalGraphicsProtocol.Sixel, capabilities.PreferredProtocol);
        Assert.AreEqual(TerminalGraphicsSupportState.Confirmed, capabilities.SupportState);
        Assert.IsTrue(capabilities.SupportsRegis);
        Assert.IsTrue(capabilities.SupportsStaticImages);
    }

    [TestMethod]
    public async Task RefreshCapabilitiesAsync_MergesPartialReplyAndPreservesSnapshotOnTimeout()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromMilliseconds(250);
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();

        var first = terminal.Graphics.RefreshCapabilitiesAsync();
        ((VirtualTerminalBackend)terminal.Backend).FeedInput("\x1b[?64;3;4c");
        var initial = await first;

        output.GetStringBuilder().Clear();
        var partial = terminal.Graphics.RefreshCapabilitiesAsync();
        var id = ReadQueryId(output);
        ((VirtualTerminalBackend)terminal.Backend).FeedInput($"\x1b_Gi={id};OK\x1b\\");
        var updated = await partial;
        Assert.IsTrue(updated.SupportsRegis);
        CollectionAssert.Contains(updated.SupportedProtocols.ToArray(), TerminalGraphicsProtocol.Sixel);
        CollectionAssert.Contains(updated.SupportedProtocols.ToArray(), TerminalGraphicsProtocol.Kitty);
        Assert.AreNotSame(initial, updated);

        Assert.AreSame(updated, await terminal.Graphics.RefreshCapabilitiesAsync());
        Assert.AreSame(updated, terminal.Capabilities.Graphics);
    }

    [TestMethod]
    public async Task RefreshCapabilitiesAsync_RespectsAnExplicitProtocolOverride()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.PreferredProtocol = TerminalGraphicsProtocol.ITerm2;
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();
        var initial = terminal.Graphics.Capabilities;

        var pending = terminal.Graphics.RefreshCapabilitiesAsync();
        var id = ReadQueryId(output);
        ((VirtualTerminalBackend)terminal.Backend).FeedInput($"\x1b_Gi={id};OK\x1b\\\x1b[?64;3;4c");

        Assert.AreSame(initial, await pending);
        Assert.AreEqual(TerminalGraphicsProtocol.ITerm2, terminal.Capabilities.Graphics.PreferredProtocol);
        Assert.AreEqual(TerminalGraphicsSupportState.Forced, terminal.Capabilities.Graphics.SupportState);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, true)]
    [DataRow(2, true)]
    [DataRow(3, false)]
    [DataRow(4, false)]
    public async Task RefreshCapabilitiesAsync_UsesSynchronizedOutputModeReport(int status, bool supported)
    {
        using var output = new StringWriter();
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null));
        terminal.StartInput();
        Assert.IsNull(terminal.Capabilities.SynchronizedOutputSupported);

        var pending = terminal.Graphics.RefreshCapabilitiesAsync();
        Assert.Contains("\x1b[?2026$p", output.ToString());
        var backend = (VirtualTerminalBackend)terminal.Backend;
        backend.FeedInput($"\x1b[?2026;{status}$", isFinalChunk: false);
        backend.FeedInput("y\x1b[?64c");
        await pending;

        Assert.AreEqual((bool?)supported, terminal.Capabilities.SynchronizedOutputSupported);
        Assert.AreEqual(supported, terminal.Capabilities.SupportsSynchronizedOutput);
        output.GetStringBuilder().Clear();
        terminal.PrivateMode(2026, enabled: true);
        terminal.PrivateMode(2026, enabled: false);
        Assert.AreEqual(supported ? "\x1b[?2026h\x1b[?2026l" : "", output.ToString());
    }

    [TestMethod]
    public async Task RefreshCapabilitiesAsync_MissingModeReplyKeepsPreviousSupport()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromMilliseconds(250);
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();
        var backend = (VirtualTerminalBackend)terminal.Backend;

        var first = terminal.Graphics.RefreshCapabilitiesAsync();
        backend.FeedInput("\x1b[?2026;0$y\x1b[?64c");
        await first;

        var next = terminal.Graphics.RefreshCapabilitiesAsync();
        backend.FeedInput("\x1b[?2027;1$y");
        await next;
        Assert.AreEqual((bool?)false, terminal.Capabilities.SynchronizedOutputSupported);
    }

    [TestMethod]
    public async Task QuerySynchronizedOutputAsync_OnlySendsModeQueryAndDoesNotWaitForDa1()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.DisableProbing = true;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();

        var pending = terminal.Graphics.QuerySynchronizedOutputAsync();
        Assert.AreEqual("\x1b[?2026$p", output.ToString());
        backend.FeedInput("\x1b[?64;4c");
        Assert.IsFalse(pending.IsCompleted);
        backend.FeedInput("\x1b[?2026;2$y");
        Assert.AreEqual((bool?)true, await pending);
        Assert.IsTrue(terminal.Capabilities.SupportsSynchronizedOutput);
    }

    [TestMethod]
    public async Task QuerySynchronizedOutputAsync_TimeoutDoesNotChangeExistingPolicy()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.Zero;
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();

        Assert.IsNull(await terminal.Graphics.QuerySynchronizedOutputAsync());
        Assert.IsNull(terminal.Capabilities.SynchronizedOutputSupported);
        Assert.IsTrue(terminal.Capabilities.SupportsSynchronizedOutput);
    }

    [TestMethod]
    public async Task QuerySupportAsync_WithoutRunningInput_DoesNotWrite()
    {
        using var output = new StringWriter();
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null));
        Assert.IsNull(await terminal.Graphics.QuerySupportAsync());
        Assert.AreEqual(string.Empty, output.ToString());
    }

    [TestMethod]
    public void ReplayStartupInput_ValidatesWholeBatchAndPreservesOrder()
    {
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(TextWriter.Null, TextWriter.Null));
        var up = new TerminalKeyEvent { Key = TerminalKey.Up };
        var down = new TerminalKeyEvent { Key = TerminalKey.Down };
        var rejected = new TerminalKeyEvent { Key = TerminalKey.Left };
        Assert.ThrowsExactly<ArgumentNullException>(() => terminal.ReplayStartupInput([rejected, null!]));

        terminal.ReplayStartupInput([up, down]);
        terminal.StartInput();
        ((VirtualTerminalBackend)terminal.Backend).FeedInput("\x1b[C");

        Assert.ThrowsExactly<InvalidOperationException>(() => terminal.ReplayStartupInput([up]));
        Assert.IsTrue(terminal.TryReadEvent(out var first));
        Assert.AreSame(up, first);
        Assert.IsTrue(terminal.TryReadEvent(out var second));
        Assert.AreSame(down, second);
        Assert.IsTrue(terminal.TryReadEvent(out var live));
        Assert.AreEqual(TerminalKey.Right, ((TerminalKeyEvent)live).Key);
        Assert.IsFalse(terminal.TryReadEvent(out _));
    }

    private static string ReadQueryId(StringWriter output)
    {
        var match = Regex.Match(output.ToString(), @"\x1b_Gi=(\d+),");
        Assert.IsTrue(match.Success);
        return match.Groups[1].Value;
    }
}
