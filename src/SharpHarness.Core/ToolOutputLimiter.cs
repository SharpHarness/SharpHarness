// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using SharpHarness.Abstractions;

namespace SharpHarness.Core;

// The bound covers the serialized content/display projection, not identifiers,
// status or correlation fields. Preserve whole typed parts and Unicode boundaries.
internal static class ToolOutputLimiter
{
    internal static (ImmutableArray<ContentPart> Content, string? Display, bool Truncated)
        Limit(ToolExecutionResult result, int limit)
    {
        static int Size(ImmutableArray<ContentPart> content, string? display) =>
            WireCodec.Encode(new { Content = content, DisplayText = display }).Length;

        if (Size(result.Content, result.DisplayText) <= limit)
            return (result.Content, result.DisplayText, result.Truncated);
        ImmutableArray<ContentPart> output = [];
        if (Size(output, null) > limit)
            return (output, null, true);
        foreach (var part in result.Content)
        {
            var candidate = output.Add(part);
            if (Size(candidate, null) <= limit)
            {
                output = candidate;
                continue;
            }
            if (part is not TextPart text)
                continue;
            var prefix = Fit(text.Text, limit, value => Size(output.Add(new TextPart(value)), null) <= limit);
            if (prefix.Length > 0 || Size(output.Add(new TextPart("")), null) <= limit)
                output = output.Add(new TextPart(prefix));
        }
        string? display = null;
        if (result.DisplayText is { } original && Size(output, "") <= limit)
            display = Fit(original, limit, value => Size(output, value) <= limit);
        return (output, display, true);
    }

    private static string Fit(string text, int byteLimit, Func<string, bool> fits)
    {
        // A Unicode scalar requires at least one byte per UTF-16 code unit
        // here, so this bounds the candidate search even for very large text.
        var upper = Math.Min(text.Length, byteLimit);
        var boundaries = new List<int> { 0 };
        for (var i = 0; i < upper;)
        {
            var length = char.IsHighSurrogate(text[i]) ? 2 : 1;
            if (i + length > upper)
                break;
            i += length;
            boundaries.Add(i);
        }
        var lo = 0;
        var hi = boundaries.Count - 1;
        while (lo < hi)
        {
            var mid = lo + (hi - lo + 1) / 2;
            if (fits(text[..boundaries[mid]]))
                lo = mid;
            else
                hi = mid - 1;
        }
        return text[..boundaries[lo]];
    }
}
