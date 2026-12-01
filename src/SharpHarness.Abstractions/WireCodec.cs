// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SharpHarness.Abstractions;

namespace SharpHarness.Abstractions;

internal static class WireCodec
{
    internal static readonly ProtocolVersion Protocol = new(1, 0);
    internal static readonly SchemaVersion Schema = new(1, 0);

    private static readonly Dictionary<Type, Type[]> Kinds = new()
    {
        [typeof(CommandPayload)] = [typeof(StartTurn), typeof(SteerTurn), typeof(InterruptTurn), typeof(ResolveApproval)],
        [typeof(ContentPart)] = [typeof(TextPart), typeof(ImagePart), typeof(ExtensionPart), typeof(ToolCallPart), typeof(ToolResultPart)],
        [typeof(ModelEvent)] = [typeof(ModelTextDelta), typeof(ModelToolCallDelta), typeof(ModelCompleted), typeof(ModelFailed)],
        [typeof(AgentEvent)] = [typeof(SessionCreated), typeof(TurnStarted), typeof(TurnSteered), typeof(TurnInterruptRequested),
            typeof(ModelRequestPrepared), typeof(ModelResponseRecorded), typeof(ToolCallRegistered),
            typeof(ToolInvocationValidated), typeof(ToolPolicyEvaluated), typeof(ApprovalRequested),
            typeof(ApprovalResolved), typeof(ApprovalInvalidated), typeof(ToolInvocationPrepared),
            typeof(ToolCompleted), typeof(TurnCompleted), typeof(SessionClosing), typeof(SessionClosed)],
        [typeof(NotificationPayload)] = [typeof(CommittedFact), typeof(TextDelta), typeof(EphemeralLoss)]
    };

    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (!Kinds.TryGetValue(info.Type, out var types))
                return;
            var polymorphism = new JsonPolymorphismOptions
            {
                TypeDiscriminatorPropertyName = "$kind",
                IgnoreUnrecognizedTypeDiscriminators = false,
                UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization
            };
            foreach (var type in types)
                polymorphism.DerivedTypes.Add(new JsonDerivedType(type, type.Name));
            info.PolymorphismOptions = polymorphism;
        });
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = resolver,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowOutOfOrderMetadataProperties = true,
            NumberHandling = JsonNumberHandling.Strict
        };
        options.Converters.Add(new ExactEnumFactory());
        options.Converters.Add(new GuidConverter());
        options.Converters.Add(new UtcConverter());
        options.Converters.Add(new DurationConverter());
        return options;
    }

    internal static byte[] Encode<T>(T value)
    {
        ValidateGraph(value);
        return JsonSerializer.SerializeToUtf8Bytes(value, Options);
    }

    // Validate source strings before STJ can substitute an invalid surrogate,
    // and opaque JSON before it can be copied into a different document.
    private static void ValidateGraph(object? value)
    {
        if (value is null)
            return;
        if (value is string text)
        {
            ValidateUnicode(text);
            return;
        }
        if (value is JsonElement json)
        {
            _ = Canonical(json);
            return;
        }
        if (value is IEnumerable items)
        {
            foreach (var item in items)
            {
                if (item is null)
                    throw new JsonException("Null collection element.");
                ValidateGraph(item);
            }
            return;
        }
        var info = Options.GetTypeInfo(value.GetType());
        if (info.Kind != JsonTypeInfoKind.Object)
            return;
        foreach (var property in info.Properties)
        {
            if (property.Get is null)
                continue;
            var item = property.Get(value);
            if (item is null && !property.IsGetNullable &&
                Nullable.GetUnderlyingType(property.PropertyType) is null)
                throw new JsonException("Null required property.");
            ValidateGraph(item);
        }
    }

    internal static T Decode<T>(ReadOnlySpan<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes.ToArray());
        _ = Canonical(document.RootElement);
        CheckShape(document.RootElement, typeof(T));
        return JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new JsonException("Null root.");
    }

    internal static T Snapshot<T>(T value) => Decode<T>(Encode(value));

    internal static string Fingerprint(AgentCommand command) =>
        Fingerprint(new { command.ProtocolVersion, command.Payload });

    internal static string Fingerprint<T>(T value)
    {
        using var document = JsonDocument.Parse(Encode(value));
        return Hash(document.RootElement);
    }

    internal static string Hash(JsonElement value) =>
        "sha256-v1:" + Convert.ToHexStringLower(SHA256.HashData(Canonical(value)));

    internal static byte[] Canonical(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteCanonical(writer, value);
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    ValidateUnicode(property.Name);
                    if (!names.Add(property.Name))
                        throw new JsonException("Duplicate property.");
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var text = value.GetString() ?? throw new JsonException();
                ValidateUnicode(text);
                writer.WriteStringValue(text);
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(value.GetRawText(), skipInputValidation: false);
                break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw new JsonException("Undefined JSON.");
        }
    }

    internal static void ValidateUnicode(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i]))
                continue;
            if (!char.IsHighSurrogate(value[i]) || i + 1 >= value.Length || !char.IsLowSurrogate(value[++i]))
                throw new JsonException("Malformed Unicode.");
        }
    }

    private static void CheckShape(JsonElement element, Type type, bool allowNull = false)
    {
        var nullable = Nullable.GetUnderlyingType(type);
        if (element.ValueKind == JsonValueKind.Null)
        {
            if (allowNull || nullable is not null || type == typeof(JsonElement))
                return;
            throw new JsonException("Null required field.");
        }
        if (nullable is not null)
            type = nullable;
        if (type == typeof(JsonElement))
            return;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
        {
            if (element.ValueKind != JsonValueKind.Array)
                throw new JsonException("Expected array.");
            foreach (var item in element.EnumerateArray())
                CheckShape(item, type.GetGenericArguments()[0]);
            return;
        }
        if (Kinds.TryGetValue(type, out var candidates))
        {
            if (!element.TryGetProperty("$kind", out var kind))
                throw new JsonException("Missing discriminator.");
            type = candidates.SingleOrDefault(t => t.Name == kind.GetString())
                ?? throw new JsonException("Unknown discriminator.");
        }
        var info = Options.GetTypeInfo(type);
        if (info.Kind != JsonTypeInfoKind.Object)
            return;
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException("Expected object.");
        foreach (var property in info.Properties)
        {
            if (!element.TryGetProperty(property.Name, out var field))
            {
                if (property.Name is "providerOptions" or "diagnostic")
                    continue;
                throw new JsonException("Missing typed field.");
            }
            CheckShape(field, property.PropertyType, property.IsSetNullable || property.IsGetNullable);
        }
        if (type == typeof(ProtocolVersion) &&
            (element.GetProperty("major").GetInt32() != Protocol.Major ||
             element.GetProperty("minor").GetInt32() != Protocol.Minor))
            throw new AgentRuntimeException(new(ErrorCode.IncompatibleProtocol, RecoveryGuidance.RequiresCompatibleVersion));
        if (type == typeof(SchemaVersion) &&
            (element.GetProperty("major").GetInt32() != Schema.Major ||
             element.GetProperty("minor").GetInt32() != Schema.Minor))
            throw new AgentRuntimeException(new(ErrorCode.IncompatibleSchema, RecoveryGuidance.RequiresCompatibleVersion));
    }

    private sealed class ExactEnumFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(ExactEnum<>).MakeGenericType(typeToConvert))!;
    }

    private sealed class ExactEnum<T> : JsonConverter<T> where T : struct, Enum
    {
        public ExactEnum() { }

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("Expected enum name.");
            var name = reader.GetString();
            if (name is null || !Enum.TryParse<T>(name, false, out var value) || Enum.GetName(value) != name)
                throw new JsonException("Unknown enum.");
            return value;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException("Unknown enum."));
    }

    private sealed class GuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var s = reader.GetString();
            if (!Guid.TryParseExact(s, "D", out var id) || id == Guid.Empty || id.ToString("D") != s)
                throw new JsonException("Invalid ID.");
            return id;
        }

        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options)
        {
            if (value == Guid.Empty)
                throw new JsonException("Invalid ID.");
            writer.WriteStringValue(value.ToString("D"));
        }
    }

    private sealed class UtcConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var s = reader.GetString();
            if (!DateTimeOffset.TryParseExact(s, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                || t.Offset != TimeSpan.Zero || t.ToString("O", CultureInfo.InvariantCulture) != s)
                throw new JsonException("Invalid UTC timestamp.");
            return t;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    private sealed class DurationConverter : JsonConverter<TimeSpan>
    {
        public override TimeSpan Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var s = reader.GetString();
            if (!TimeSpan.TryParseExact(s, "c", CultureInfo.InvariantCulture, out var t)
                || t.ToString("c", CultureInfo.InvariantCulture) != s)
                throw new JsonException("Invalid duration.");
            return t;
        }

        public override void Write(Utf8JsonWriter writer, TimeSpan value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("c", CultureInfo.InvariantCulture));
    }
}
