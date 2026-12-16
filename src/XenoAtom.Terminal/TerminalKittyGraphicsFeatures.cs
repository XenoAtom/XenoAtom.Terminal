// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Terminal;

/// <summary>Optional features of the Kitty graphics protocol.</summary>
[Flags]
public enum TerminalKittyGraphicsFeatures
{
    /// <summary>No features.</summary>
    None = 0,
    /// <summary>Unicode image placeholders.</summary>
    UnicodePlaceholders = 1,
    /// <summary>Control over cursor movement after placement.</summary>
    CursorMovementPolicy = 2,
    /// <summary>Placement of a source rectangle.</summary>
    SourceRectangle = 4,
    /// <summary>Placements relative to another image.</summary>
    RelativePlacements = 8,
    /// <summary>PNG transmission.</summary>
    Png = 16,
    /// <summary>Deflate compression.</summary>
    Deflate = 32,
    /// <summary>Setting animation playback state.</summary>
    AnimationControl = 64,
    /// <summary>Transmission of animation frames.</summary>
    AnimationFrames = 128,
    /// <summary>Composing animation frames.</summary>
    FrameComposition = 256,
}
