using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using openai_loadbalancer.Routing;

namespace openai_loadbalancer.Pipeline;

// Request-local only. Never expose the digest through records, telemetry or backend headers.
public sealed class PrefixAffinity
{
    private readonly byte[] digest;

    private PrefixAffinity(byte[] digest) => this.digest = digest;

    internal static PrefixAffinity? Create(JsonElement body, string caller)
    {
        if (!body.TryGetProperty("prompt_cache_options", out var options) || !Only(options, "mode", "ttl") ||
            !Is(options, "mode", "explicit") || (options.TryGetProperty("ttl", out var ttl) &&
                ttl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) ||
            !body.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array || input.GetArrayLength() == 0 ||
            !Only(body, "model", "input", "prompt_cache_options", "text", "tools", "tool_choice", "parallel_tool_calls",
                "stream", "stream_options", "store", "reasoning", "temperature", "top_p", "max_output_tokens", "include",
                "metadata", "user", "safety_identifier", "prompt_cache_key", "prompt_cache_retention", "service_tier"))
            return null;

        // Only the leading system message can define a boundary. Check the suffix shape without reading its text.
        var system = input[0];
        if (!Message(system, "system", out var parts) || parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() == 0)
            return null;
        foreach (var message in input.EnumerateArray().Skip(1))
        {
            if (!Message(message, "user", out var content)) return null;
            if (content.ValueKind == JsonValueKind.String) continue;
            if (content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0 ||
                !content.EnumerateArray().All(part => Only(part, "type", "text") && Is(part, "type", "input_text") &&
                    part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String))
                return null;
        }

        JsonElement format = default;
        if (body.TryGetProperty("text", out var text) && (!Only(text, "format", "verbosity") ||
            (text.TryGetProperty("format", out format) && !SupportedFormat(format))))
            return null;
        if (body.TryGetProperty("tools", out var tools) &&
            (tools.ValueKind != JsonValueKind.Array || !tools.EnumerateArray().All(SupportedTool)))
            return null;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, Encoding.UTF8.GetBytes(caller));
        Append(hash, format.ValueKind == JsonValueKind.Undefined ? [] : JsonMarshal.GetRawUtf8Value(format));
        Append(hash, tools.ValueKind == JsonValueKind.Undefined ? [] : JsonMarshal.GetRawUtf8Value(tools));
        var remaining = parts.GetArrayLength();
        foreach (var part in parts.EnumerateArray())
        {
            if (!Only(part, "type", "text", "prompt_cache_breakpoint") || !Is(part, "type", "input_text") ||
                !NonemptyString(part, "text", out var value))
                return null;
            var marked = part.TryGetProperty("prompt_cache_breakpoint", out var marker);
            remaining--;
            if (marked != (remaining == 0) || (marked && (!Only(marker, "mode") || !Is(marker, "mode", "explicit"))))
                return null;
            Append(hash, JsonMarshal.GetRawUtf8Value(value));
        }
        return new(hash.GetHashAndReset());
    }

    private static bool Message(JsonElement message, string role, out JsonElement content)
    {
        content = default;
        return Only(message, "role", "content", "type") && Is(message, "role", role) &&
            (!message.TryGetProperty("type", out _) || Is(message, "type", "message")) &&
            message.TryGetProperty("content", out content);
    }

    private static bool SupportedFormat(JsonElement format) =>
        (Only(format, "type") && (Is(format, "type", "json_object") || Is(format, "type", "text"))) ||
        (Only(format, "type", "name", "schema", "description", "strict") && Is(format, "type", "json_schema") &&
            ValidDefinition(format) && format.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.Object);

    private static bool SupportedTool(JsonElement tool) =>
        Only(tool, "type", "name", "parameters", "description", "strict") && Is(tool, "type", "function") &&
        ValidDefinition(tool) && (!tool.TryGetProperty("parameters", out var parameters) ||
            parameters.ValueKind == JsonValueKind.Object);

    private static bool ValidDefinition(JsonElement definition) =>
        NonemptyString(definition, "name", out _) && (!definition.TryGetProperty("description", out var description) ||
            description.ValueKind is JsonValueKind.String or JsonValueKind.Null) &&
        (!definition.TryGetProperty("strict", out var strict) ||
            strict.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null);

    // Counting distinct known fields also rejects duplicate properties, including escaped spellings.
    private static bool Only(JsonElement value, params ReadOnlySpan<string> names)
    {
        if (value.ValueKind != JsonValueKind.Object || value.GetPropertyCount() > names.Length) return false;
        var count = 0;
        foreach (var name in names)
            if (value.TryGetProperty(name, out _)) count++;
        return count == value.GetPropertyCount();
    }

    private static bool Is(JsonElement element, string name, string expected) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private static bool NonemptyString(JsonElement element, string name, out JsonElement value) =>
        element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.String &&
        !JsonMarshal.GetRawUtf8Value(value)[1..^1].Trim((byte)' ').IsEmpty;

    private static void Append(IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    public Deployment[] Rank(Deployment[] deployments, RoutingPool pool, string zone)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(digest);
        Append(hash, Encoding.UTF8.GetBytes(zone));
        Append(hash, Encoding.UTF8.GetBytes(pool.KindName));
        Append(hash, Encoding.UTF8.GetBytes(pool.Kind == PoolKind.Deployment ? pool.Name.ToUpperInvariant() : pool.Name));
        var seed = hash.GetHashAndReset();
        return deployments.OrderBy(Score).ThenBy(deployment => deployment.Id, StringComparer.OrdinalIgnoreCase).ToArray();

        double Score(Deployment deployment)
        {
            hash.AppendData(seed);
            // A deployment-name pool can span versions. Only the changed peer should move on upgrade.
            Append(hash, Encoding.UTF8.GetBytes(deployment.Model.Name));
            Append(hash, Encoding.UTF8.GetBytes(deployment.Model.Version));
            Append(hash, Encoding.UTF8.GetBytes(deployment.Id.ToUpperInvariant()));
            Span<byte> bytes = stackalloc byte[32];
            hash.GetHashAndReset(bytes);
            // Weighted rendezvous: the smallest exponential sample wins. Use 52 bits strictly inside (0, 1).
            var uniform = ((BinaryPrimitives.ReadUInt64BigEndian(bytes) >> 12) + 0.5) / (1L << 52);
            return -Math.Log(uniform) / (double)deployment.Weight;
        }
    }
}
