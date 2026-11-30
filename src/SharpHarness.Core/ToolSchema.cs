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
    private readonly Dictionary<string, Func<JsonElement, bool>> _properties;
    private readonly HashSet<string> _required;

    internal ToolSchema(JsonElement schema, bool allowComposite = false)
    {
        _ = WireCodec.Canonical(schema);
        (_properties, _required) = ParseObject(schema, allowComposite);
    }

    private static (Dictionary<string, Func<JsonElement, bool>>, HashSet<string>) ParseObject(
        JsonElement schema, bool allowComposite)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            schema.EnumerateObject().Any(p => p.Name is not ("type" or "properties" or "required" or "additionalProperties")) ||
            schema.GetProperty("type").GetString() != "object" ||
            schema.GetProperty("additionalProperties").ValueKind != JsonValueKind.False)
            throw new ArgumentException("Unsupported object schema.");
        var properties = new Dictionary<string, Func<JsonElement, bool>>(StringComparer.Ordinal);
        foreach (var property in schema.GetProperty("properties").EnumerateObject())
            properties.Add(property.Name, ParseField(property.Value, allowComposite));
        var requiredNames = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var required))
            foreach (var item in required.EnumerateArray())
            {
                var name = item.GetString();
                if (name is null || !properties.ContainsKey(name) || !requiredNames.Add(name))
                    throw new ArgumentException("Invalid required property.");
            }
        return (properties, requiredNames);
    }

    private static Func<JsonElement, bool> ParseField(JsonElement field, bool allowComposite)
    {
        if (field.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Unsupported property schema.");
        var type = field.GetProperty("type").GetString();
        if (allowComposite && type == "array")
        {
            if (field.EnumerateObject().Count() != 2 || !field.TryGetProperty("items", out var items))
                throw new ArgumentException("Unsupported array schema.");
            var test = ParseField(items, false);
            return value => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(test);
        }
        if (allowComposite && type == "object")
        {
            var (properties, required) = ParseObject(field, false);
            return value => ValidateObject(value, properties, required);
        }
        if (field.EnumerateObject().Count() != 1 ||
            type is not ("string" or "integer" or "number" or "boolean" or "null"))
            throw new ArgumentException("Unsupported scalar type.");
        return value => type switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value.GetRawText()),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => false
        };
    }

    internal bool Validate(JsonElement arguments, int limit)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(arguments.GetRawText()) > limit ||
            WireCodec.Canonical(arguments).Length > limit)
            return false;
        return ValidateObject(arguments, _properties, _required);
    }

    private static bool ValidateObject(JsonElement arguments, Dictionary<string, Func<JsonElement, bool>> properties,
        HashSet<string> required)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
            if (!seen.Add(property.Name) || !properties.TryGetValue(property.Name, out var test) || !test(property.Value))
                return false;
        return required.IsSubsetOf(seen);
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

    internal static bool ValidScope(ImmutableArray<ResourceScope> scopes, bool external = false) =>
        !scopes.IsDefaultOrEmpty &&
        scopes.All(s => s is not null && !string.IsNullOrWhiteSpace(s.Resource) &&
            (external
                ? s.Kind == ResourceScopeKinds.Workspace && CanonicalPath(s.Resource)
                : s.Kind == ResourceScopeKinds.Synthetic &&
                    s.Resource.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))) &&
        scopes.Select(s => s.Resource).SequenceEqual(scopes.Select(s => s.Resource)
            .Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal));

    private static bool CanonicalPath(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                !path.StartsWith(@"\\.\", StringComparison.Ordinal) &&
                string.Equals(path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }
}

internal sealed record RegisteredTool(ToolRegistration Registration, ToolDefinition Definition, ToolSchema Schema);
