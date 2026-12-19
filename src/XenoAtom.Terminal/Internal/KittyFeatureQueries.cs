// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Ansi;
using Features = XenoAtom.Terminal.TerminalKittyGraphicsFeatures;

namespace XenoAtom.Terminal.Internal;

internal static class KittyFeatureQueries
{
    internal const int Count = 6;
    private static readonly Query[] Queries =
    [
        new('p', "x=1,y=1,w=1,h=1,C=1,U=1",
            [(Features.SourceRectangle, "x=1,y=1,w=1,h=1"), (Features.CursorMovementPolicy, "C=1"), (Features.UnicodePlaceholders, "U=1")]),
        new('p', "P=1,Q=1,H=1,V=1", [(Features.RelativePlacements, "P=1,Q=1,H=1,V=1")]),
        new('T', "f=100,o=z,U=1", [(Features.Png, "f=100"), (Features.Deflate, "o=z"), (Features.UnicodePlaceholders, "U=1")]),
        new('a', "", [(Features.AnimationControl, "")]),
        new('f', "", [(Features.AnimationFrames, "")]),
        new('c', "", [(Features.FrameComposition, "")]),
    ];

    private sealed record Query(char Action, string Keys, (Features Feature, string RequiredKeys)[] Features);

    internal static string Build(int imageId)
    {
        var builder = new StringBuilder(240);
        for (var index = 0; index < Queries.Length; index++)
        {
            var query = Queries[index];
            builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"\x1b_Ga=q,i={imageId + index + 1},e={query.Action}");
            if (query.Keys.Length != 0)
            {
                builder.Append(',').Append(query.Keys);
            }
            builder.Append("\x1b\\");
        }
        return builder.ToString();
    }

    // Reject echoed commands, placement/image-number acknowledgments and duplicate IDs.
    // The ANSI parser otherwise accepts any of these with a matching first i= field.
    internal static bool IsProbeReply(AnsiKittyGraphicsReply reply)
    {
        var parameters = reply.Parameters.AsSpan();
        var hasId = false;
        foreach (var range in parameters.Split(','))
        {
            var field = parameters[range];
            if (field is ['a' or 'p' or 'I', '=', ..])
            {
                return false;
            }
            if (field is ['i', '=', ..])
            {
                if (hasId)
                {
                    return false;
                }
                hasId = true;
            }
        }
        return hasId;
    }

    internal static TerminalGraphicsProbeResult Apply(
        TerminalGraphicsProbeResult result, int offset, AnsiKittyGraphicsReply reply)
    {
        var query = Queries[offset - 1];
        var parameters = reply.Parameters.AsSpan();
        var action = Value(parameters, 'e');
        // An older terminal can return plain OK without understanding the feature query.
        if (reply.Status != "OK" || action.Length != 1 || action[0] != query.Action)
        {
            return result;
        }

        var known = result.KnownKittyFeatures;
        var supported = result.SupportedKittyFeatures;
        foreach (var (feature, requiredKeys) in query.Features)
        {
            known |= feature;
            if (ContainsKeys(parameters, requiredKeys))
            {
                supported |= feature;
            }
        }

        // Two separate actions can confirm Unicode placeholders. A positive reply wins within the batch.
        return result with { KnownKittyFeatures = known, SupportedKittyFeatures = supported };
    }

    internal static TerminalGraphicsProbeResult ApplyLegacyIdentity(TerminalGraphicsProbeResult result)
    {
        if (result.KittyReply?.Status != "OK" || result.TerminalIdentity is not { } identity ||
            (!identity.StartsWith("kitty(", StringComparison.OrdinalIgnoreCase) &&
             !identity.StartsWith("kitty ", StringComparison.OrdinalIgnoreCase)))
        {
            return result;
        }

        var text = identity.AsSpan(6);
        var end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.'))
        {
            end++;
        }

        if (!Version.TryParse(text[..end], out var version) || version.Major != 0 || version.Minor >= 50)
        {
            return result;
        }

        var supported = Features.SourceRectangle | Features.Png | Features.Deflate;
        if (version.Minor >= 20)
        {
            supported |= Features.CursorMovementPolicy | Features.AnimationControl | Features.AnimationFrames;
        }
        if (version.Minor >= 22)
        {
            supported |= Features.FrameComposition;
        }
        if (version.Minor >= 28)
        {
            supported |= Features.UnicodePlaceholders;
        }
        if (version.Minor >= 31)
        {
            supported |= Features.RelativePlacements;
        }

        const Features all = Features.SourceRectangle | Features.Png | Features.Deflate |
            Features.CursorMovementPolicy | Features.AnimationControl | Features.AnimationFrames |
            Features.FrameComposition | Features.UnicodePlaceholders | Features.RelativePlacements;
        return result with
        {
            SupportedKittyFeatures = result.SupportedKittyFeatures | (supported & ~result.KnownKittyFeatures),
            KnownKittyFeatures = result.KnownKittyFeatures | all,
        };
    }

    private static bool ContainsKeys(ReadOnlySpan<char> parameters, ReadOnlySpan<char> expected)
    {
        if (expected.IsEmpty)
        {
            return true;
        }

        foreach (var range in expected.Split(','))
        {
            var field = expected[range];
            if (!Value(parameters, field[0]).SequenceEqual(field[2..]))
            {
                return false;
            }
        }
        return true;
    }

    private static ReadOnlySpan<char> Value(ReadOnlySpan<char> parameters, char key)
    {
        ReadOnlySpan<char> value = default;
        foreach (var range in parameters.Split(','))
        {
            var field = parameters[range];
            if (field.Length >= 2 && field[0] == key && field[1] == '=')
            {
                if (field.Length == 2 || !value.IsEmpty)
                {
                    return default;
                }
                value = field[2..];
            }
        }
        return value;
    }
}
