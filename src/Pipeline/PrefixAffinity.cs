using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using openai_loadbalancer.Operations;
using openai_loadbalancer.Routing;

namespace openai_loadbalancer.Pipeline;

// Request-local only. Never expose the digest through records, telemetry or backend headers.
public sealed class PrefixAffinity
{
    private readonly byte[] digest;

    private PrefixAffinity(byte[] digest) => this.digest = digest;

    public bool InRollout(int percent) =>
        BinaryPrimitives.ReadUInt32BigEndian(digest) % 100 < percent;

    internal static PrefixAffinity? Create(JsonElement body, PrefixAffinityObservation observation)
    {
        observation.Coverage = "unsupported";
        if (body.TryGetProperty("prompt_cache_options", out var options))
        {
            if (!Only(options, "mode", "ttl") || (options.TryGetProperty("mode", out _) &&
                !Is(options, "mode", "implicit") && !Is(options, "mode", "explicit")) ||
                (options.TryGetProperty("ttl", out var ttl) && ttl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                return null;
            observation.CacheMode = Is(options, "mode", "explicit") ? "explicit" : "implicit";
        }
        else observation.CacheMode = "implicit";

        // Check the whole shape, including tool definitions and suffixes, without decoding text values.
        var markers = CountMarkers(body);
        if (markers != 1)
        {
            observation.Coverage = markers == 0 ? "unmarked" : "ambiguous";
            return null;
        }

        var chat = observation.Api == "chat.completions";
        var partType = chat ? "text" : "input_text";
        if (!body.TryGetProperty(chat ? "messages" : "input", out var input) ||
            input.ValueKind != JsonValueKind.Array || input.GetArrayLength() == 0 ||
            !SupportedBody(body, chat))
            return null;

        var system = input[0];
        if (!Message(system, "system", out var parts) || parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() == 0)
            return null;
        var last = parts[parts.GetArrayLength() - 1];
        if (last.ValueKind != JsonValueKind.Object || !last.TryGetProperty("prompt_cache_breakpoint", out var marker) ||
            !Only(marker, "mode") || !Is(marker, "mode", "explicit"))
        {
            observation.Coverage = "ambiguous";
            return null;
        }
        foreach (var message in input.EnumerateArray().Skip(1))
        {
            if (!Message(message, "user", out var content)) return null;
            if (content.ValueKind == JsonValueKind.String) continue;
            if (content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0 ||
                !content.EnumerateArray().All(part => Only(part, "type", "text") && Is(part, "type", partType) &&
                    part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String))
                return null;
        }

        JsonElement format = default;
        if (chat)
            body.TryGetProperty("response_format", out format);
        else if (body.TryGetProperty("text", out var text))
        {
            if (!Only(text, "format", "verbosity")) return null;
            text.TryGetProperty("format", out format);
        }
        if (format.ValueKind != JsonValueKind.Undefined && !SupportedFormat(format, chat)) return null;
        body.TryGetProperty("tools", out var tools);
        if (!SupportedTools(body, tools, chat)) return null;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, format.ValueKind == JsonValueKind.Undefined ? [] : JsonMarshal.GetRawUtf8Value(format));
        Append(hash, tools.ValueKind == JsonValueKind.Undefined ? [] : JsonMarshal.GetRawUtf8Value(tools));
        foreach (var part in parts.EnumerateArray())
        {
            if (!Only(part, "type", "text", "prompt_cache_breakpoint") || !Is(part, "type", partType) ||
                !NonemptyString(part, "text", out var value))
                return null;
            Append(hash, JsonMarshal.GetRawUtf8Value(value));
        }
        var affinity = new PrefixAffinity(hash.GetHashAndReset());
        observation.Coverage = "eligible";
        observation.Pilot10Group = affinity.InRollout(10) ? "pilot" : "control";
        observation.Pilot25Group = affinity.InRollout(25) ? "pilot" : "control";
        return affinity;
    }

    private static int CountMarkers(JsonElement value)
    {
        var count = 0;
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (property.NameEquals("prompt_cache_breakpoint"u8)) count++;
                count += CountMarkers(property.Value);
                if (count > 1) break;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
            {
                count += CountMarkers(item);
                if (count > 1) break;
            }
        return count;
    }

    private static bool SupportedBody(JsonElement body, bool chat) => chat
        ? Only(body, "model", "messages", "prompt_cache_options", "response_format", "tools", "tool_choice",
            "parallel_tool_calls", "stream", "stream_options", "store", "reasoning_effort", "temperature", "top_p",
            "max_completion_tokens", "max_tokens", "metadata", "user", "safety_identifier", "prompt_cache_key",
            "prompt_cache_retention", "service_tier", "frequency_penalty", "presence_penalty", "n", "stop", "seed",
            "logprobs", "top_logprobs", "logit_bias", "verbosity")
        : Only(body, "model", "input", "prompt_cache_options", "text", "tools", "tool_choice", "parallel_tool_calls",
            "stream", "stream_options", "store", "reasoning", "temperature", "top_p", "max_output_tokens", "include",
            "metadata", "user", "safety_identifier", "prompt_cache_key", "prompt_cache_retention", "service_tier");

    private static bool Message(JsonElement message, string role, out JsonElement content)
    {
        content = default;
        return Only(message, "role", "content", "type") && Is(message, "role", role) &&
            (!message.TryGetProperty("type", out _) || Is(message, "type", "message")) &&
            message.TryGetProperty("content", out content);
    }

    private static bool SupportedFormat(JsonElement format, bool chat)
    {
        if (Only(format, "type") && (Is(format, "type", "json_object") || Is(format, "type", "text"))) return true;
        if (chat)
        {
            if (!Only(format, "type", "json_schema") || !Is(format, "type", "json_schema") ||
                !format.TryGetProperty("json_schema", out format) || !Only(format, "name", "schema", "description", "strict"))
                return false;
        }
        else if (!Only(format, "type", "name", "schema", "description", "strict") || !Is(format, "type", "json_schema"))
            return false;
        return ValidDefinition(format) && format.TryGetProperty("schema", out var schema) &&
            schema.ValueKind == JsonValueKind.Object && UniqueFields(schema);
    }

    private static bool UniqueFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(UniqueFields);
        if (value.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name) && UniqueFields(property.Value));
    }

    private static bool SupportedTools(JsonElement body, JsonElement tools, bool chat)
    {
        if (body.TryGetProperty("tool_choice", out var choice) &&
            (choice.ValueKind != JsonValueKind.String || !(choice.ValueEquals("auto") ||
                choice.ValueEquals("none") || choice.ValueEquals("required")))) return false;
        if (tools.ValueKind == JsonValueKind.Undefined) return true;
        if (tools.ValueKind != JsonValueKind.Array) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
        {
            var definition = tool;
            if (chat)
            {
                if (!Only(tool, "type", "function") || !tool.TryGetProperty("function", out definition) ||
                    !Only(definition, "name", "parameters", "description", "strict")) return false;
            }
            else if (!Only(tool, "type", "name", "parameters", "description", "strict")) return false;
            if (!Is(tool, "type", "function") || !ValidDefinition(definition) ||
                (definition.TryGetProperty("parameters", out var parameters) &&
                    (parameters.ValueKind != JsonValueKind.Object || !UniqueFields(parameters))) ||
                !names.Add(definition.GetProperty("name").GetString()!)) return false;
        }
        return true;
    }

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
