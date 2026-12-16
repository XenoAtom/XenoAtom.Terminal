// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Ansi;

namespace XenoAtom.Terminal;

/// <summary>Reports the replies obtained from a terminal graphics support query.</summary>
/// <param name="DeviceAttributesReceived">Whether the terminal supplied primary device attributes.</param>
/// <param name="SupportsSixel">Whether primary device attributes advertised Sixel.</param>
/// <param name="SupportsRegis">Whether primary device attributes advertised ReGIS.</param>
/// <param name="KittyReply">The correlated Kitty graphics reply, if received.</param>
public readonly record struct TerminalGraphicsProbeResult(
    bool DeviceAttributesReceived, bool SupportsSixel, bool SupportsRegis, AnsiKittyGraphicsReply? KittyReply)
{
    /// <summary>
    /// Gets whether DEC private mode 2026 can be toggled, or null if the terminal did not report it.
    /// </summary>
    public bool? SynchronizedOutputSupported { get; init; }
}
