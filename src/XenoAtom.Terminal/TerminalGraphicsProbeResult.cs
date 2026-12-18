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
    /// Gets whether DEC private mode 2026 can be toggled, or null if the probe timed out without a mode report or DA1.
    /// </summary>
    public bool? SynchronizedOutputSupported { get; init; }

    /// <summary>Gets the first parameter of the primary device attributes reply.</summary>
    public int? DeviceClass { get; init; }

    /// <summary>Gets all feature codes reported after the device class, including unrecognized codes.</summary>
    public IReadOnlyList<int>? DeviceFeatureCodes { get; init; }

    /// <summary>Gets the emulator identity reported by XTVERSION, when available.</summary>
    public string? TerminalIdentity { get; init; }

    /// <summary>Gets the terminal pixel geometry, when available.</summary>
    public TerminalPixelMetrics? PixelMetrics { get; init; }

    /// <summary>Gets the Kitty features for which support was determined.</summary>
    public TerminalKittyGraphicsFeatures KnownKittyFeatures { get; init; }

    /// <summary>Gets the Kitty features supported by a feature reply or a recognized legacy Kitty version.</summary>
    public TerminalKittyGraphicsFeatures SupportedKittyFeatures { get; init; }
}
