using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Picer.Core.Gateway;

public sealed record MetadataTransfer(Dictionary<string, string> Hashes, JsonObject Changes)
{
    public const string RequestHeader = "X-Picer-Metadata-Hashes";
    public const string ResponseHeader = "X-Picer-Metadata-Delta";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    public static MetadataTransfer Create(GatewayMetadata metadata, string suppliedHashes)
    {
        Dictionary<string,string> previous;
        try
        {
            previous = suppliedHashes.Length <= 16000
                ? JsonSerializer.Deserialize<Dictionary<string,string>>(Convert.FromBase64String(suppliedHashes)) ?? [] : [];
        }
        catch (Exception error) when (error is FormatException or JsonException) { previous = []; }
        var hashes = new Dictionary<string,string>(); var changes = new JsonObject();
        // Keep only changed sections. A full JsonObject would keep the entire
        // snapshot alive while also duplicating its changed collections.
        foreach (var field in Options.GetTypeInfo(typeof(GatewayMetadata)).Properties)
        {
            if (field.Get is null) continue;
            var value = field.Get(metadata);
            // The original protocol hashes JSON re-emitted by JsonNode. Base64
            // '+' characters in binary fields are escaped on that second write.
            var binary = field.PropertyType == typeof(IReadOnlyList<GatewayDetectedFace>)
                || field.PropertyType == typeof(IReadOnlyList<GatewayVideoFace>)
                || field.PropertyType == typeof(IReadOnlyList<GatewayFacePersonPrototype>)
                || field.PropertyType == typeof(IReadOnlyList<GatewayFacePersonPolicy>);
            var section = binary ? JsonSerializer.SerializeToNode(value, field.PropertyType, Options) : null;
            var hash = binary ? Hash(section) : HashValue(value, field.PropertyType);
            hashes[field.Name] = hash;
            if (!previous.TryGetValue(field.Name, out var old) || old != hash)
                changes[field.Name] = binary ? section : JsonSerializer.SerializeToNode(value, field.PropertyType, Options);
        }
        return new(hashes, changes);
    }

    public static string Hash(JsonNode? node) => HashValue(node, typeof(JsonNode));

    private static string HashValue(object? value, Type type)
    {
        using var sha = SHA256.Create();
        using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        JsonSerializer.Serialize(sink, value, type, Options);
        sink.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash!);
    }

    public GatewayMetadata Apply(JsonObject? baseline, out JsonObject snapshot)
    {
        var merged = baseline?.DeepClone().AsObject() ?? new JsonObject();
        foreach (var key in merged.Select(field => field.Key).Where(key => !Hashes.ContainsKey(key)).ToArray()) merged.Remove(key);
        foreach (var field in Changes) merged[field.Key] = field.Value?.DeepClone();
        foreach (var field in Hashes)
            if (!merged.ContainsKey(field.Key) || Hash(merged[field.Key]) != field.Value)
                throw new InvalidDataException("metadata_delta_baseline_mismatch");
        var result = merged.Deserialize<GatewayMetadata>(Options) ?? throw new InvalidDataException("metadata_delta_empty");
        snapshot = merged;
        return result;
    }
}
