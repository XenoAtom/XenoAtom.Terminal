// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.RegularExpressions;
using XenoAtom.Terminal.Backends;
using XenoAtom.Terminal.Internal;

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
    [DataRow(3)]
    [DataRow(4)]
    public async Task QuerySupportAsync_DoesNotInterpretVt100OptionMaskAsGraphics(int mask)
    {
        var backend = new VirtualTerminalBackend(TextWriter.Null, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var pending = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput($"\x1b[?1;{mask}c");
        var result = await pending;
        Assert.AreEqual(1, result?.DeviceClass);
        Assert.IsFalse(result?.SupportsSixel);
        Assert.IsFalse(result?.SupportsRegis);
    }

    [TestMethod]
    public async Task QuerySupportAsync_IgnoresMalformedAndUnsolicitedReports()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        backend.FeedInput("\x1b[?64;4c\x1b[?2026;1$y\x1bP>|Late\x1b\\\x1b[?1u");
        Assert.IsNull(terminal.Capabilities.VtProbe);

        var pending = terminal.Graphics.QuerySupportAsync();
        var id = ReadQueryId(output);
        backend.FeedInput($"\x1b_Gi={id},i=1;OK\x1b\\\x1b[4;480;800;1t\x1b[6;20;10t");
        backend.FeedInput($"\x1b_Gi={id},p=42;OK\x1b\\\x1b_Gi={id},I=2;OK\x1b\\");
        backend.FeedInput("\x1b[?2026;2$y\x1b[?2026;$y\x1b[?64:4c\x1b[?65;3c");

        var result = await pending;
        Assert.AreEqual(65, result?.DeviceClass);
        Assert.IsTrue(result?.SynchronizedOutputSupported);
        Assert.IsNull(result?.KittyReply);
        Assert.IsNull(result?.PixelMetrics);
        Assert.IsNull(result?.TerminalIdentity);
        Assert.IsFalse(terminal.TryReadEvent(out _));
    }

    [TestMethod]
    public async Task QuerySupportAsync_IgnoresQueryEchoAndControlCharactersInIdentity()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var pending = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput(output.ToString());
        backend.FeedInput("\x1bP>|Host\rUnexpected\x1b\\\x1b[?64c");
        var result = await pending;
        Assert.IsNull(result?.KittyReply);
        Assert.IsNull(result?.TerminalIdentity);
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
    public async Task QuerySupportAsync_CancelingFirstCallerDoesNotCancelSharedBatch()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        using var cancellation = new CancellationTokenSource();
        var canceled = terminal.Graphics.QuerySupportAsync(cancellation.Token).AsTask();
        var shared = terminal.Graphics.QuerySupportAsync().AsTask();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await canceled);
        Assert.IsFalse(shared.IsCompleted);
        backend.FeedInput("\x1b[?2026;2$y\x1b[?65;4c");
        var result = await shared.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(result?.DeviceAttributesReceived);
        Assert.IsTrue(result?.SupportsSixel);
        Assert.IsTrue(terminal.Capabilities.SynchronizedOutputSupported);
        Assert.HasCount(1, Regex.Matches(output.ToString(), @"\x1b\[c"));
    }

    [TestMethod]
    public async Task QuerySupportAsync_DrainsLateDa1BeforeAllowingRetry()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.Zero;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();

        var expired = await terminal.Graphics.QuerySupportAsync();
        Assert.AreEqual(false, expired?.DeviceAttributesReceived);
        var length = output.GetStringBuilder().Length;
        Assert.IsNull(await terminal.Graphics.QuerySupportAsync());
        Assert.AreEqual(length, output.GetStringBuilder().Length);
        backend.FeedInput("\x1b[?64;4c");
        Assert.IsNull(terminal.Capabilities.VtProbe);

        options.Graphics.ProbeTimeout = TimeSpan.FromSeconds(3);
        var retry = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[?65;3c");
        var result = await retry;
        Assert.AreEqual(65, result?.DeviceClass);
        Assert.AreEqual(false, result?.SupportsSixel);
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
    public async Task PrivateMode_ClosesSynchronizedOutputWhenPolicyChangesMidFrame()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var pending = terminal.Graphics.QuerySynchronizedOutputAsync();
        output.GetStringBuilder().Clear();
        terminal.PrivateMode(2026, true);
        backend.FeedInput("\x1b[?64c");
        Assert.IsFalse(await pending);

        terminal.PrivateMode(2026, false);
        terminal.PrivateMode(2026, true);
        terminal.PrivateMode(2026, false);
        Assert.AreEqual("\x1b[?2026h\x1b[?2026l", output.ToString());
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
    public async Task QuerySynchronizedOutputAsync_FencesModeQueryWithDa1()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.DisableProbing = true;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();

        var pending = terminal.Graphics.QuerySynchronizedOutputAsync();
        Assert.AreEqual("\x1b[?2026$p\x1b[c", output.ToString());
        backend.FeedInput("\x1b[?2026;2$y");
        Assert.IsFalse(pending.IsCompleted);
        backend.FeedInput("\x1b[?64;4c");
        Assert.AreEqual((bool?)true, await pending);
        Assert.IsTrue(terminal.Capabilities.SupportsSynchronizedOutput);
    }

    [TestMethod]
    public async Task QuerySupportAsync_TimeoutDoesNotReportConfiguredPolicyAsObserved()
    {
        var backend = new VirtualTerminalBackend(TextWriter.Null, TextWriter.Null, capabilities: new TerminalCapabilities
        {
            AnsiEnabled = true,
            ColorLevel = TerminalColorLevel.TrueColor,
            IsInputRedirected = false,
            IsOutputRedirected = false,
            SupportsPrivateModes = true,
            SynchronizedOutputSupported = false,
        });
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.Zero;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        Assert.IsNull((await terminal.Graphics.QuerySupportAsync())?.SynchronizedOutputSupported);
        Assert.IsFalse(terminal.Capabilities.SynchronizedOutputSupported);
        Assert.IsNull(terminal.Capabilities.VtProbe);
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
    public async Task RefreshCapabilitiesAsync_PublishesFullVtProbeSnapshot()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var pending = terminal.Graphics.RefreshCapabilitiesAsync();
        var id = int.Parse(ReadQueryId(output), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains($"\x1b_Ga=q,i={id + 1},e=p", output.ToString());
        Assert.Contains("\x1b[>q", output.ToString());

        backend.FeedInput($"\x1b_Gi={id};OK\x1b\\\x1b_Gi={id + 1},e=p,C=1,U=1;OK\x1b\\");
        backend.FeedInput($"\x1b_Gi={id + 2};OK\x1b\\\x1b_Gi={id + 3},e=T,f=100;OK\x1b\\");
        backend.FeedInput("\x1bP>|Example(1.", isFinalChunk: false);
        backend.FeedInput("2)\x1b\\\x1b[6;20;10t\x1b[4;480;800t\x1b[8;24;80t\x1b[?65;3;4;314c");

        var graphics = await pending;
        var probe = terminal.Capabilities.VtProbe;
        Assert.IsNotNull(probe);
        Assert.AreEqual(65, probe.Value.DeviceClass);
        CollectionAssert.AreEqual(new[] { 3, 4, 314 }, probe.Value.DeviceFeatureCodes!.ToArray());
        Assert.AreEqual("Example(1.2)", probe.Value.TerminalIdentity);
        Assert.AreEqual(new TerminalPixelMetrics(800, 480, 10, 20, 80, 24), graphics.PixelMetrics);
        Assert.AreEqual(graphics.PixelMetrics, probe.Value.PixelMetrics);
        Assert.AreEqual(
            TerminalKittyGraphicsFeatures.CursorMovementPolicy | TerminalKittyGraphicsFeatures.UnicodePlaceholders |
            TerminalKittyGraphicsFeatures.Png, probe.Value.SupportedKittyFeatures);
        Assert.AreEqual(TerminalKittyGraphicsFeatures.None, probe.Value.KnownKittyFeatures & TerminalKittyGraphicsFeatures.RelativePlacements);
        Assert.AreNotEqual(TerminalKittyGraphicsFeatures.None, probe.Value.KnownKittyFeatures & TerminalKittyGraphicsFeatures.Deflate);
    }

    [TestMethod]
    public async Task RefreshCapabilitiesAsync_PartialProbePreservesGeometryOverrideAndEarlierIdentity()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromMilliseconds(250);
        var forced = new TerminalPixelMetrics(800, 480, 10, 20, 80, 24);
        options.Graphics.ForcedPixelMetrics = forced;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();

        var initial = terminal.Graphics.RefreshCapabilitiesAsync();
        backend.FeedInput("\x1bP>|Initial\x1b\\\x1b[?65;4;314c");
        await initial;

        var partial = terminal.Graphics.RefreshCapabilitiesAsync();
        backend.FeedInput("\x1b[6;18;9t\x1b[8;24;80t");
        Assert.AreEqual(forced, (await partial).PixelMetrics);
        var snapshot = terminal.Capabilities.VtProbe;
        Assert.IsNotNull(snapshot);
        Assert.AreEqual("Initial", snapshot.Value.TerminalIdentity);
        Assert.AreEqual(65, snapshot.Value.DeviceClass);
        Assert.AreEqual(new TerminalPixelMetrics(720, 432, 9, 18, 80, 24), snapshot.Value.PixelMetrics);
    }

    [TestMethod]
    public async Task QuerySupportAsync_LegacyKittyIdentityDoesNotOverrideExplicitFeatureReply()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var pending = terminal.Graphics.QuerySupportAsync();
        var id = int.Parse(ReadQueryId(output), System.Globalization.CultureInfo.InvariantCulture);
        backend.FeedInput($"\x1b_Gi={id};OK\x1b\\\x1b_Gi={id + 3},e=T,f=100;OK\x1b\\" +
            "\x1bP>|kitty(0.31.0)\x1b\\\x1b[?64c");

        var result = await pending;
        Assert.IsNotNull(result);
        var supported = result.Value.SupportedKittyFeatures;
        Assert.AreNotEqual(TerminalKittyGraphicsFeatures.None, supported & TerminalKittyGraphicsFeatures.RelativePlacements);
        Assert.AreNotEqual(TerminalKittyGraphicsFeatures.None, supported & TerminalKittyGraphicsFeatures.Png);
        Assert.AreEqual(TerminalKittyGraphicsFeatures.None,
            supported & (TerminalKittyGraphicsFeatures.Deflate | TerminalKittyGraphicsFeatures.UnicodePlaceholders));
    }

    [TestMethod]
    public async Task AutomaticDiscovery_DoesNotWaitForReplyAndPublishesOneSnapshot()
    {
        using var backend = new InMemoryTerminalBackend();
        var options = new TerminalOptions();
        options.Graphics.DiscoverOnInputStart = true;
        options.Graphics.ProbeTimeout = TimeSpan.FromSeconds(5);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        terminal.StartInput();

        await WaitForOutputAsync(terminal, () => backend.GetOutText().Contains("\x1b[?2026$p", StringComparison.Ordinal));
        Assert.IsNull(terminal.Capabilities.VtProbe);
        Assert.HasCount(1, Regex.Matches(backend.GetOutText(), @"\x1b\[\?2026\$p"));
        backend.FeedInput("\x1b[?2026;2$y\x1b[?65;3;4c");
        await WaitUntilAsync(() => terminal.Capabilities.VtProbe is not null);
        Assert.IsTrue(terminal.Capabilities.SynchronizedOutputSupported);
        Assert.IsTrue(terminal.Graphics.Capabilities.SupportsRegis);
        Assert.Contains(TerminalGraphicsProtocol.Sixel, terminal.Graphics.Capabilities.SupportedProtocols);
    }

    [TestMethod]
    public async Task RefreshCapabilitiesAsync_ExplicitKittyRejectionRemovesDetectedKitty()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        var options = new TerminalOptions();
        options.Graphics.AllowHeuristicEnablement = false;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var first = terminal.Graphics.RefreshCapabilitiesAsync();
        backend.FeedInput($"\x1b_Gi={ReadQueryId(output)};OK\x1b\\\x1b[?64c");
        Assert.Contains(TerminalGraphicsProtocol.Kitty, (await first).SupportedProtocols);

        output.GetStringBuilder().Clear();
        var second = terminal.Graphics.RefreshCapabilitiesAsync();
        backend.FeedInput($"\x1b_Gi={ReadQueryId(output)};ENOTSUP\x1b\\\x1b[?64c");
        var capabilities = await second;
        Assert.DoesNotContain(TerminalGraphicsProtocol.Kitty, capabilities.SupportedProtocols);
        Assert.AreEqual(TerminalGraphicsProtocol.None, capabilities.PreferredProtocol);
    }

    [TestMethod]
    public async Task AutomaticDiscovery_StopCancelsPendingQuery()
    {
        using var backend = new InMemoryTerminalBackend();
        var options = new TerminalOptions();
        options.Graphics.DiscoverOnInputStart = true;
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        await WaitForOutputAsync(terminal, () => backend.GetOutText().Contains("\x1b[?2026$p", StringComparison.Ordinal));

        await terminal.StopInputAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsNull(terminal.Capabilities.VtProbe);
    }

    private static Task WaitForOutputAsync(TerminalInstance terminal, Func<bool> condition) =>
        WaitUntilAsync(() =>
        {
            // StringWriter and InMemoryTerminalBackend read a mutable StringBuilder.
            var matched = false;
            terminal.WriteAtomic((TextWriter _) => matched = condition());
            return matched;
        });

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    [TestMethod]
    public async Task PixelQueries_WaitForUsableGeometryAndShareTheRequest()
    {
        using var output = new StringWriter();
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null));
        terminal.StartInput();
        var backend = (VirtualTerminalBackend)terminal.Backend;
        var first = terminal.Graphics.QueryPixelMetricsAsync();
        var second = terminal.Graphics.QueryPixelMetricsAsync();
        Assert.AreEqual("\x1b[14t\x1b[16t\x1b[18t\x1b[c", output.ToString());

        backend.FeedInput("\x1b[6;20;10t");
        Assert.IsFalse(first.IsCompleted);
        backend.FeedInput("\x1b[4;480;800t\x1b[8;24;80t\x1b[?64c");
        var expected = new TerminalPixelMetrics(800, 480, 10, 20, 80, 24);
        Assert.AreEqual(expected, await first);
        Assert.AreEqual(expected, await second);
    }

    [TestMethod]
    public async Task QuerySupportAsync_InfersGeometryAndReusesEquivalentSnapshot()
    {
        using var output = new StringWriter();
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null));
        terminal.StartInput();
        var backend = (VirtualTerminalBackend)terminal.Backend;

        for (var index = 0; index < 2; index++)
        {
            output.GetStringBuilder().Clear();
            var before = terminal.Capabilities;
            var pending = terminal.Graphics.QuerySupportAsync();
            backend.FeedInput($"\x1b_Gi={ReadQueryId(output)};OK\x1b\\\x1b[4;480;800t\x1b[8;24;80t\x1b[?65;4;314c");
            Assert.AreEqual(new TerminalPixelMetrics(800, 480, 10, 20, 80, 24), (await pending)?.PixelMetrics);
            if (index == 1)
            {
                Assert.AreSame(before, terminal.Capabilities);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ProbeEnvironmentOverride_DisablesAllActiveQueries()
    {
        const string key = "XENOATOM_TERMINAL_GRAPHICS_PROBING";
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "0");
            using var output = new StringWriter();
            var options = new TerminalOptions();
            options.Graphics.DiscoverOnInputStart = true;
            using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
            terminal.StartInput();
            Assert.IsNull(await terminal.Graphics.QuerySupportAsync());
            Assert.IsNull(await terminal.Graphics.QuerySynchronizedOutputAsync());
            Assert.IsNull(await terminal.Graphics.QueryPixelMetricsAsync());
            await terminal.StopInputAsync();
            Assert.AreEqual("", output.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    [TestMethod]
    public async Task StopInputFromAtomicWrite_CancelsDiscoveryWaitingForOutputLock()
    {
        using var backend = new InMemoryTerminalBackend();
        var options = new TerminalOptions();
        options.Graphics.DiscoverOnInputStart = true;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.Graphics.ProbeTimeout = TimeSpan.FromMilliseconds(-2));
        using var terminal = new TerminalInstance(backend, options);
        await Task.Run(() => terminal.WriteAtomic((TextWriter _) =>
        {
            terminal.StartInput();
            terminal.StopInputAsync().GetAwaiter().GetResult();
        })).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsFalse(terminal.IsInputRunning);
    }

    [TestMethod]
    public async Task Queries_WithoutVtDecoder_DoNotWriteOrStartInput()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.DiscoverOnInputStart = true;
        using var terminal = new TerminalInstance(new NonVtBackend(output), options);
        Assert.IsNull(await terminal.Graphics.QueryPixelMetricsAsync());
        Assert.IsFalse(terminal.IsInputRunning);
        terminal.StartInput();
        Assert.IsNull(await terminal.Graphics.QuerySupportAsync());
        Assert.IsNull(await terminal.Graphics.QuerySynchronizedOutputAsync());
        Assert.IsNull(await terminal.Graphics.QueryPixelMetricsAsync());
        await terminal.StopInputAsync();
        Assert.AreEqual(string.Empty, output.ToString());
    }

    private sealed class NonVtBackend(TextWriter output) : VirtualTerminalBackend(output, TextWriter.Null), ITerminalGraphicsProbeBackend
    {
        bool ITerminalGraphicsProbeBackend.SupportsVtGraphicsReplies => false;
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

    [TestMethod]
    public async Task Discovery_ExplicitQueriesShareFullBatch()
    {
        using var backend = new InMemoryTerminalBackend();
        var options = new TerminalOptions();
        options.Graphics.DiscoverOnInputStart = true;
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        await WaitForOutputAsync(terminal, () => backend.GetOutText().Contains("\x1b[?2026$p", StringComparison.Ordinal));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var full = terminal.Graphics.QuerySupportAsync(timeout.Token);
        var mode = terminal.Graphics.QuerySynchronizedOutputAsync(timeout.Token);
        var pixels = terminal.Graphics.QueryPixelMetricsAsync(timeout.Token);
        backend.FeedInput("\x1b[?2026;2$y\x1b[4;480;800t\x1b[8;24;80t\x1b[?64c");
        Assert.IsTrue((await full)?.DeviceAttributesReceived);
        Assert.IsTrue(await mode);
        Assert.AreEqual(new TerminalPixelMetrics(800, 480, 10, 20, 80, 24), await pixels);
        Assert.HasCount(1, Regex.Matches(backend.GetOutText(), @"\x1b\[c"));
    }

    [TestMethod]
    public async Task PixelQuery_UsesVteGeometryWithoutCellReport()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var pending = terminal.Graphics.QueryPixelMetricsAsync().AsTask();
        backend.FeedInput("\x1b[4;480;800t\x1b[8;24;80t\x1b[?61;1;21;22;28c");
        Assert.AreEqual(new TerminalPixelMetrics(800, 480, 10, 20, 80, 24),
            await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.IsNull(terminal.Capabilities.SynchronizedOutputSupported);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MissingModeReplyAtDa1_IsUnsupported(bool full)
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var pending = full
            ? ReadFullModeAsync()
            : terminal.Graphics.QuerySynchronizedOutputAsync().AsTask();
        backend.FeedInput("\x1b[?6c");
        Assert.AreEqual(false, await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.IsFalse(terminal.Capabilities.SupportsSynchronizedOutput);

        async Task<bool?> ReadFullModeAsync() => (await terminal.Graphics.QuerySupportAsync())?.SynchronizedOutputSupported;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StandaloneTimeout_BlocksNextBatchUntilDa1Drained(bool pixelOnly)
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.Zero;
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        if (pixelOnly)
        {
            Assert.IsNull(await terminal.Graphics.QueryPixelMetricsAsync());
        }
        else
        {
            Assert.IsNull(await terminal.Graphics.QuerySynchronizedOutputAsync());
        }
        Assert.IsNull(await terminal.Graphics.QuerySupportAsync());
        backend.FeedInput("\x1b[?64c");
        options.Graphics.ProbeTimeout = TimeSpan.FromSeconds(3);
        var retry = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[?64c");
        Assert.IsTrue((await retry)?.DeviceAttributesReceived);
    }

    [TestMethod]
    public async Task Discovery_StandaloneQueryFirstSerializesFullProbe()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromSeconds(5);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var mode = terminal.Graphics.QuerySynchronizedOutputAsync();
        var full = terminal.Graphics.QuerySupportAsync();
        Assert.AreEqual("\x1b[?2026$p\x1b[c", output.ToString());
        backend.FeedInput("\x1b[?2026;2$y\x1b[?64c");
        Assert.IsTrue(await mode);
        await WaitForOutputAsync(terminal, () => output.ToString().Contains("\x1b[>q", StringComparison.Ordinal));
        backend.FeedInput("\x1b[?2026;2$y\x1b[?64;4c");
        Assert.IsTrue((await full)?.SupportsSixel);
    }

    [TestMethod]
    public async Task QuerySupportAsync_CanceledReadinessDoesNotWrite()
    {
        using var output = new StringWriter();
        var backend = new DelayedInputBackend(output);
        var options = new TerminalOptions();
        options.Graphics.DiscoverOnInputStart = true;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var query = terminal.Graphics.QuerySupportAsync().AsTask();
        Assert.IsFalse(query.IsCompleted);
        backend.Ready.TrySetCanceled();
        Assert.IsNull(await query.WaitAsync(TimeSpan.FromSeconds(3)));
        await terminal.StopInputAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(string.Empty, output.ToString());
    }

    private sealed class DelayedInputBackend(TextWriter output) : VirtualTerminalBackend(output, TextWriter.Null), ITerminalGraphicsProbeBackend
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ITerminalGraphicsProbeBackend.VtInputReady => Ready.Task;
    }

    [TestMethod]
    public async Task StopInput_ReleasesExplicitInfiniteProbe()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();
        var pending = terminal.Graphics.QuerySupportAsync().AsTask();
        var shared = terminal.Graphics.QuerySynchronizedOutputAsync().AsTask();
        await terminal.StopInputAsync();
        Assert.IsNull(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.IsNull(await shared.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [TestMethod]
    public async Task QuerySupportAsync_CancelingSharedWaitDoesNotCancelOwner()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var owner = terminal.Graphics.QuerySupportAsync().AsTask();
        using var cancellation = new CancellationTokenSource();
        var shared = terminal.Graphics.QuerySynchronizedOutputAsync(cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await shared);
        backend.FeedInput("\x1b[?2026;2$y\x1b[?64;4c");
        Assert.IsTrue((await owner)?.SynchronizedOutputSupported);
    }

    [TestMethod]
    public async Task QuerySupportAsync_OutputContentionRespectsTimeout()
    {
        using var output = new StringWriter();
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromMilliseconds(50);
        using var terminal = new TerminalInstance(new VirtualTerminalBackend(output, TextWriter.Null), options);
        terminal.StartInput();
        await Task.Run(() => terminal.WriteAtomic((TextWriter _) =>
        {
            var pending = Task.Run(async () => await terminal.Graphics.QuerySupportAsync());
            Assert.IsNull(pending.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult());
        })).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(string.Empty, output.ToString());
    }

    [TestMethod]
    public async Task QuerySupportAsync_ReadinessConsumesTimeoutBudget()
    {
        using var output = new StringWriter();
        var backend = new DelayedInputBackend(output);
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromMilliseconds(50);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        Assert.IsNull(await terminal.Graphics.QuerySupportAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.AreEqual(string.Empty, output.ToString());
        backend.Ready.TrySetResult();
    }

    [TestMethod]
    public async Task QuerySupportAsync_CanceledSoleCallerStillPublishesBatch()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        using var cancellation = new CancellationTokenSource();
        var pending = terminal.Graphics.QuerySupportAsync(cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
        backend.FeedInput("\x1b[?2026;2$y\x1b[?65;4c");
        await WaitUntilAsync(() => terminal.Capabilities.VtProbe is not null);
        Assert.IsTrue(terminal.Capabilities.VtProbe?.SupportsSixel);
        Assert.IsTrue(terminal.Capabilities.SynchronizedOutputSupported);
    }

    [TestMethod]
    public async Task ProbePublication_PrecedesReleaseAndWaiterCompletion()
    {
        using var output = new StringWriter();
        using var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var probeBackend = (ITerminalGraphicsProbeBackend)backend;
        using var publicationEntered = new ManualResetEventSlim();
        using var releasePublication = new ManualResetEventSlim();
        var first = probeBackend.GraphicsProbeCoordinator.QuerySupportAsync(
            probeBackend, Timeout.InfiniteTimeSpan, CancellationToken.None, TerminalProbeKind.SynchronizedOutput,
            result =>
            {
                publicationEntered.Set();
                Assert.IsTrue(releasePublication.Wait(TimeSpan.FromSeconds(3)));
                return terminal.UpdateGraphicsCapabilities(result);
            }).AsTask();
        backend.FeedInput("\x1b[?2026;2$y\x1b[?64c");
        try
        {
            Assert.IsTrue(publicationEntered.Wait(TimeSpan.FromSeconds(3)));
            var next = terminal.Graphics.QuerySupportAsync().AsTask();
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(next.IsCompleted);
            Assert.AreEqual("\x1b[?2026$p\x1b[c", output.ToString());
            releasePublication.Set();
            Assert.IsTrue((await first)?.SynchronizedOutputSupported);
            await WaitForOutputAsync(terminal, () => output.ToString().Contains("\x1b[>q", StringComparison.Ordinal));
            backend.FeedInput("\x1b[?2026;0$y\x1b[?64c");
            Assert.IsFalse((await next)?.SynchronizedOutputSupported);
            Assert.IsFalse(terminal.Capabilities.SynchronizedOutputSupported);
        }
        finally
        {
            releasePublication.Set();
        }
    }

    [TestMethod]
    public async Task ReplayStartupInput_SerializesWithInputStart()
    {
        var backend = new BlockingStartBackend();
        using var terminal = new TerminalInstance(backend);
        var start = Task.Run(() => terminal.StartInput());
        try
        {
            Assert.IsTrue(backend.StartEntered.Wait(TimeSpan.FromSeconds(3)));
            using var replayEntered = new ManualResetEventSlim();
            var replay = Task.Run(() =>
            {
                replayEntered.Set();
                terminal.ReplayStartupInput([new TerminalKeyEvent { Key = TerminalKey.Up }]);
            });
            Assert.IsTrue(replayEntered.Wait(TimeSpan.FromSeconds(3)));
            backend.ReleaseStart.Set();
            await start.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await replay);
        }
        finally
        {
            backend.ReleaseStart.Set();
        }
    }

    private sealed class BlockingStartBackend() : VirtualTerminalBackend(TextWriter.Null, TextWriter.Null), ITerminalBackend
    {
        public ManualResetEventSlim StartEntered { get; } = new();
        public ManualResetEventSlim ReleaseStart { get; } = new();

        void ITerminalBackend.StartInput(TerminalInputOptions options)
        {
            StartEntered.Set();
            Assert.IsTrue(ReleaseStart.Wait(TimeSpan.FromSeconds(3)));
            base.StartInput(options);
        }

        public override void Dispose()
        {
            StartEntered.Dispose();
            ReleaseStart.Dispose();
            base.Dispose();
        }
    }

    [TestMethod]
    public async Task StopInput_WaitsForInFlightProbeWrite()
    {
        using var output = new BlockingProbeWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        output.Reply = () => backend.FeedInput("\x1b[?64;4c");
        var pending = Task.Run(async () => await terminal.Graphics.QuerySupportAsync());
        Task? stopping = null;
        try
        {
            Assert.IsTrue(output.Entered.Wait(TimeSpan.FromSeconds(3)));
            stopping = terminal.StopInputAsync();
            Assert.AreNotSame(stopping, await Task.WhenAny(stopping, Task.Delay(100)));
            Assert.IsTrue(terminal.IsInputRunning);
        }
        finally
        {
            output.Release.Set();
        }

        await stopping!.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue((await pending)?.DeviceAttributesReceived);
        Assert.IsFalse(terminal.IsInputRunning);
        terminal.StartInput();
        var retry = await terminal.Graphics.QuerySupportAsync();
        Assert.IsTrue(retry?.DeviceAttributesReceived);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueryWaitingForOutput_DoesNotMigrateToRestartedInput(bool waitBeforeRestart)
    {
        using var output = new StringWriter();
        var backend = new ReadinessObservedBackend(output);
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = Timeout.InfiniteTimeSpan;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        Task<TerminalGraphicsProbeResult?>? previous = null;
        await Task.Run(() => terminal.WriteAtomic((TextWriter _) =>
        {
            previous = Task.Run(async () => await terminal.Graphics.QuerySupportAsync());
            Assert.IsTrue(backend.ReadinessObserved.Wait(TimeSpan.FromSeconds(3)));
            terminal.StopInputAsync().GetAwaiter().GetResult();
            if (waitBeforeRestart)
            {
                // The old wait must end even if the caller still owns the output lock.
                Assert.IsNull(previous.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult());
            }
            terminal.StartInput();
        })).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsNull(await previous!.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.AreEqual(string.Empty, output.ToString());
        var next = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[?64;4c");
        Assert.IsTrue((await next)?.DeviceAttributesReceived);
    }

    private sealed class ReadinessObservedBackend(TextWriter output) :
        VirtualTerminalBackend(output, TextWriter.Null), ITerminalGraphicsProbeBackend
    {
        public ManualResetEventSlim ReadinessObserved { get; } = new();
        Task ITerminalGraphicsProbeBackend.VtInputReady
        {
            get
            {
                ReadinessObserved.Set();
                return Task.CompletedTask;
            }
        }

        public override void Dispose()
        {
            ReadinessObserved.Dispose();
            base.Dispose();
        }
    }

    private sealed class BlockingProbeWriter : StringWriter
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public Action? Reply { get; set; }

        public override void Write(string? value)
        {
            if (value?.Contains("\x1b[c", StringComparison.Ordinal) == true)
            {
                Entered.Set();
                Assert.IsTrue(Release.Wait(TimeSpan.FromSeconds(3)));
                base.Write(value);
                Reply?.Invoke();
                return;
            }
            base.Write(value);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Entered.Dispose();
                Release.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    [TestMethod]
    public async Task QuerySupportAsync_FailedFlushStillRequiresDa1ToDrain()
    {
        using var output = new FailFlushWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        output.FailNextFlush = true;
        Assert.IsNull(await terminal.Graphics.QuerySupportAsync());
        var length = output.GetStringBuilder().Length;
        Assert.IsTrue(length > 0);
        Assert.IsNull(await terminal.Graphics.QuerySupportAsync());
        Assert.AreEqual(length, output.GetStringBuilder().Length);
        backend.FeedInput("\x1b[?65;3c");
        var retry = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[?64;4c");
        var result = await retry;
        Assert.AreEqual(64, result?.DeviceClass);
        Assert.IsTrue(result?.SupportsSixel);
        Assert.IsFalse(result?.SupportsRegis);
    }

    [TestMethod]
    public async Task QueryPixelMetricsAsync_ResizeInvalidatesProbedGeometry()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null, new TerminalSize(80, 24));
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var initial = terminal.Graphics.QueryPixelMetricsAsync();
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        Assert.AreEqual(new TerminalPixelMetrics(800, 480, 10, 20, 80, 24), await initial);
        backend.SetSize(new TerminalSize(120, 30));
        Assert.IsNull(terminal.Graphics.Capabilities.PixelMetrics);
        Assert.IsNull(terminal.Capabilities.VtProbe?.PixelMetrics);
        var length = output.GetStringBuilder().Length;
        var next = terminal.Graphics.QueryPixelMetricsAsync();
        Assert.IsTrue(output.GetStringBuilder().Length > length);
        // The input loop may publish the same resize after the query observes the grid.
        ((ITerminalGraphicsProbeBackend)backend).GraphicsProbeCoordinator.ObservePixelGeometrySize(new TerminalSize(120, 30));
        backend.FeedInput("\x1b[4;600;1200t\x1b[6;20;10t\x1b[8;30;120t\x1b[?64c");
        var expected = new TerminalPixelMetrics(1200, 600, 10, 20, 120, 30);
        Assert.AreEqual(expected, await next);
        Assert.AreEqual(expected, terminal.Graphics.Capabilities.PixelMetrics);
    }

    [TestMethod]
    public async Task Size_ObservesResizeBeforeInputNotification()
    {
        using var output = new StringWriter();
        var backend = new PolledSizeBackend(output);
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var pending = terminal.Graphics.QueryPixelMetricsAsync();
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        Assert.IsNotNull(await pending);

        backend.PolledSize = new TerminalSize(120, 30);
        Assert.AreEqual(backend.PolledSize, terminal.Size);
        Assert.IsNull(terminal.Capabilities.VtProbe?.PixelMetrics);
        Assert.IsNull(terminal.Graphics.Capabilities.PixelMetrics);
    }

    private sealed class PolledSizeBackend(TextWriter output) :
        VirtualTerminalBackend(output, TextWriter.Null, new TerminalSize(80, 24)), ITerminalBackend
    {
        public TerminalSize PolledSize { get; set; } = new(80, 24);

        TerminalSize ITerminalBackend.GetSize() => PolledSize;
    }

    [TestMethod]
    public async Task QueryPixelMetricsAsync_ResizeDuringProbeDoesNotPublishOldGeometry()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null, new TerminalSize(80, 24));
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var pending = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t");
        backend.SetSize(new TerminalSize(120, 30));
        backend.FeedInput("\x1b[?64;4c");
        var result = await pending;
        Assert.IsTrue(result?.SupportsSixel);
        Assert.IsNull(result?.PixelMetrics);
        Assert.IsNull(terminal.Graphics.Capabilities.PixelMetrics);
    }

    [TestMethod]
    public async Task QuerySupportAsync_LateReportsCannotDefeatResizeValidation()
    {
        var backend = new VirtualTerminalBackend(TextWriter.Null, TextWriter.Null, new TerminalSize(80, 24));
        using var terminal = new TerminalInstance(backend);
        terminal.StartInput();
        var initial = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        Assert.IsNotNull((await initial)?.PixelMetrics);

        backend.FeedInput("\x1b[8;25;80t");
        backend.SetSize(new TerminalSize(120, 30));
        var resized = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        Assert.IsNull((await resized)?.PixelMetrics);
        Assert.IsNull(terminal.Graphics.Capabilities.PixelMetrics);
    }

    [TestMethod]
    public async Task QueryPixelMetricsAsync_ResizePreservesForcedGeometry()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null, new TerminalSize(80, 24));
        var options = new TerminalOptions();
        var forced = new TerminalPixelMetrics(800, 480, 10, 20, 80, 24);
        options.Graphics.ForcedPixelMetrics = forced;
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var full = terminal.Graphics.QuerySupportAsync();
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        await full;
        backend.SetSize(new TerminalSize(120, 30));
        output.GetStringBuilder().Clear();
        Assert.AreEqual(forced, terminal.Graphics.Capabilities.PixelMetrics);
        Assert.IsNull(terminal.Capabilities.VtProbe?.PixelMetrics);
        Assert.AreEqual(forced, await terminal.Graphics.QueryPixelMetricsAsync());
        Assert.AreEqual(string.Empty, output.ToString());
    }

    [TestMethod]
    public async Task QueryPixelMetricsAsync_RejectsPreviousGridWhenFirstProbeWasInvalidated()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null, new TerminalSize(80, 24));
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromSeconds(3);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();

        var initial = terminal.Graphics.QuerySupportAsync();
        backend.SetSize(new TerminalSize(120, 30));
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        Assert.IsNull((await initial)?.PixelMetrics);

        var pending = terminal.Graphics.QueryPixelMetricsAsync().AsTask();
        var firstLength = output.GetStringBuilder().Length;
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        await WaitForOutputAsync(terminal, () => pending.IsCompleted || output.GetStringBuilder().Length > firstLength);
        Assert.IsFalse(pending.IsCompleted, "The old grid must not complete the refresh.");
        Assert.IsNull(terminal.Graphics.Capabilities.PixelMetrics);
        backend.FeedInput("\x1b[4;600;1200t\x1b[6;20;10t\x1b[8;30;120t\x1b[?64c");
        Assert.AreEqual(new TerminalPixelMetrics(1200, 600, 10, 20, 120, 30), await pending);
    }

    [TestMethod]
    public async Task QueryPixelMetricsAsync_RetriesOldGeometryReportedDuringResize()
    {
        using var output = new StringWriter();
        var backend = new VirtualTerminalBackend(output, TextWriter.Null, new TerminalSize(80, 24));
        var options = new TerminalOptions();
        options.Graphics.ProbeTimeout = TimeSpan.FromSeconds(3);
        using var terminal = new TerminalInstance(backend, options);
        terminal.StartInput();
        var initial = terminal.Graphics.QueryPixelMetricsAsync();
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        await initial;

        backend.SetSize(new TerminalSize(120, 30));
        var pending = terminal.Graphics.QueryPixelMetricsAsync().AsTask();
        var firstLength = output.GetStringBuilder().Length;
        // ConPTY can announce the new grid before the emulator reports it.
        backend.FeedInput("\x1b[4;480;800t\x1b[6;20;10t\x1b[8;24;80t\x1b[?64c");
        await WaitForOutputAsync(terminal, () => output.GetStringBuilder().Length > firstLength);
        Assert.IsNull(terminal.Graphics.Capabilities.PixelMetrics);
        backend.FeedInput("\x1b[4;600;1200t\x1b[6;20;10t\x1b[8;30;120t\x1b[?64c");
        var expected = new TerminalPixelMetrics(1200, 600, 10, 20, 120, 30);
        Assert.AreEqual(expected, await pending);
        Assert.AreEqual(expected, terminal.Graphics.Capabilities.PixelMetrics);
    }

    private sealed class FailFlushWriter : StringWriter
    {
        public bool FailNextFlush { get; set; }

        public override void Flush()
        {
            if (FailNextFlush)
            {
                FailNextFlush = false;
                throw new IOException("Flush failed after output was written.");
            }
            base.Flush();
        }
    }

    private static string ReadQueryId(StringWriter output)
    {
        var match = Regex.Match(output.ToString(), @"\x1b_Gi=(\d+),");
        Assert.IsTrue(match.Success);
        return match.Groups[1].Value;
    }
}
