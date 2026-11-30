// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using System.Text.Json;
using SharpHarness.Abstractions;

namespace SharpHarness.Core;

internal sealed class ToolSchema
{
    private readonly Dictionary<string, string> _properties;
    private readonly HashSet<string> _required;

    internal ToolSchema(JsonElement schema)
    {
        _ = WireCodec.Canonical(schema);
        if (schema.ValueKind != JsonValueKind.Object ||
            schema.EnumerateObject().Any(p => p.Name is not ("type" or "properties" or "required" or "additionalProperties")) ||
            schema.GetProperty("type").GetString() != "object" ||
            schema.GetProperty("additionalProperties").ValueKind != JsonValueKind.False)
            throw new ArgumentException("Unsupported synthetic tool schema.");
        _properties = new(StringComparer.Ordinal);
        foreach (var property in schema.GetProperty("properties").EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object ||
                property.Value.EnumerateObject().Count() != 1 ||
                !property.Value.TryGetProperty("type", out var field))
                throw new ArgumentException("Unsupported property schema.");
            var type = field.GetString();
            if (type is not ("string" or "integer" or "number" or "boolean" or "null"))
                throw new ArgumentException("Unsupported scalar type.");
            _properties.Add(property.Name, type);
        }
        _required = new(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var item in required.EnumerateArray())
            {
                var name = item.GetString();
                if (name is null || !_properties.ContainsKey(name) || !_required.Add(name))
                    throw new ArgumentException("Invalid required property.");
            }
        }
    }

    internal bool Validate(JsonElement arguments, int limit)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(arguments.GetRawText()) > limit ||
            WireCodec.Canonical(arguments).Length > limit)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name) || !_properties.TryGetValue(property.Name, out var type))
                return false;
            var value = property.Value;
            if (!(type switch
            {
                "string" => value.ValueKind == JsonValueKind.String,
                "number" => value.ValueKind == JsonValueKind.Number,
                "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value.GetRawText()),
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "null" => value.ValueKind == JsonValueKind.Null,
                _ => false
            }))
                return false;
        }
        return _required.IsSubsetOf(seen);
    }

    // JSON Schema integer is mathematical, not a lexical Int64 restriction.
    private static bool IsInteger(string lexeme)
    {
        var exponentAt = lexeme.IndexOfAny(['e', 'E']);
        var mantissa = exponentAt < 0 ? lexeme : lexeme[..exponentAt];
        var exponent = exponentAt < 0 ? BigInteger.Zero : BigInteger.Parse(lexeme[(exponentAt + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var point = mantissa.IndexOf('.');
        var fractional = point < 0 ? 0 : mantissa.Length - point - 1;
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('-');
        if (digits.All(c => c == '0'))
            return true;
        var trailing = digits.Length - digits.TrimEnd('0').Length;
        return exponent + trailing >= fractional;
    }

    internal static bool ValidSet(ImmutableArray<string> values) =>
        !values.IsDefaultOrEmpty && values.All(v => !string.IsNullOrWhiteSpace(v)) &&
        values.SequenceEqual(values.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal));

    internal static bool ValidScope(ImmutableArray<ResourceScope> scopes) =>
        !scopes.IsDefaultOrEmpty &&
        scopes.All(s => s is not null && s.Kind == "synthetic" && !string.IsNullOrWhiteSpace(s.Resource)
            && s.Resource.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) &&
        scopes.Select(s => s.Resource).SequenceEqual(scopes.Select(s => s.Resource)
            .Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal));
}

internal sealed record RegisteredTool(ToolRegistration Registration, ToolDefinition Definition, ToolSchema Schema);
