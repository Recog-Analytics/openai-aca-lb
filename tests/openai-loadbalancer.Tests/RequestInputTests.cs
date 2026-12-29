using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using openai_loadbalancer.Discovery;
using openai_loadbalancer.Pipeline;
using openai_loadbalancer.Routing;
using Yarp.ReverseProxy.Forwarder;

namespace openai_loadbalancer.Tests;

public sealed class RequestInputTests
{
    private static readonly string Key = "lbk_" + Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray())
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static readonly DiscoveredCaller Caller = new("orchestrator", ["eu", "global"],
        ["sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key))).ToLowerInvariant()]);

    [Theory]
    [InlineData("api-key")]
    [InlineData("Authorization")]
    public void AuthenticatingValidKeyAcceptsBothSdkHeaderFormats(string header)
    {
        var headers = new HeaderDictionary { [header] = header == "api-key" ? Key : "Bearer " + Key };
        Assert.Same(Caller, RequestInput.Authenticate(headers, [Caller]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AzureKey")]
    [InlineData("lbk_not-a-valid-key")]
    [InlineData("lbk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("lbk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB")]
    public void AuthenticatingMalformedKeyRejectsItEvenWithMatchingHash(string key)
    {
        var caller = Caller with { KeyHashes = ["sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))] };
        Assert.Null(RequestInput.Authenticate(new HeaderDictionary { ["api-key"] = key }, [caller]));
    }

    [Fact]
    public void AuthenticatingMissingUnknownAndAmbiguousKeysRejectsThem()
    {
        Assert.Null(RequestInput.Authenticate(new HeaderDictionary(), [Caller]));
        Assert.Null(RequestInput.Authenticate(new HeaderDictionary { ["api-key"] = Key }, []));
        var otherKey = "lbk_" + Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Null(RequestInput.Authenticate(new HeaderDictionary { ["api-key"] = Key, ["Authorization"] = "Bearer " + otherKey }, [Caller]));
        Assert.Null(RequestInput.Authenticate(new HeaderDictionary { ["api-key"] = new StringValues([Key, Key]) }, [Caller]));
        Assert.Null(RequestInput.Authenticate(new HeaderDictionary { ["api-key"] = Key, ["Authorization"] = "Basic " + Key }, [Caller]));
    }

    [Fact]
    public void AuthenticationAcceptsRotationAndIdenticalDualHeaders()
    {
        var caller = Caller with { KeyHashes = ["invalid", "sha256:" + new string('x', 64), Caller.KeyHashes[0]] };
        Assert.Same(caller, RequestInput.Authenticate(new HeaderDictionary { ["api-key"] = Key, ["Authorization"] = "bearer " + Key }, [caller]));
    }

    [Fact]
    public void ZoneDefaultsToFirstAllowedAndRejectsUnauthorizedOrMultipleValues()
    {
        Assert.Equal("eu", RequestInput.ResolveZone(new HeaderDictionary(), Caller));
        Assert.Equal("global", RequestInput.ResolveZone(new HeaderDictionary { ["x-lb-data-zone"] = "global" }, Caller));
        Assert.Null(RequestInput.ResolveZone(new HeaderDictionary { ["x-lb-data-zone"] = "us" }, Caller));
        Assert.Null(RequestInput.ResolveZone(new HeaderDictionary { ["x-lb-data-zone"] = new StringValues(["eu", "global"]) }, Caller));
        Assert.Null(RequestInput.ResolveZone(new HeaderDictionary(), Caller with { Zones = [] }));
    }

    internal const string ResponsesBody = """
        {"model":"gpt-4o","prompt_cache_options":{"mode":"explicit","ttl":"30m"},
         "input":[{"role":"system","content":[{"type":"input_text","text":"shared rules","prompt_cache_breakpoint":{"mode":"explicit"}}]},
                  {"role":"user","content":"synthetic visit"}],
         "text":{"format":{"type":"json_schema","name":"result","schema":{"type":"object","properties":{"answer":{"type":"string"}}},"strict":true}},
         "tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}}],
         "stream":false,"metadata":{"run":"different each time"},"prompt_cache_key":"ignored"}
        """;

    // Fixed synthetic prefixes immediately inside and outside each rollout.
    internal static string BoundaryBody(int bucket, bool chat = false)
    {
        var suffix = bucket switch
        {
            9 => chat ? 26 : 140,
            10 => chat ? 81 : 110,
            24 => chat ? 75 : 35,
            25 => chat ? 83 : 163,
            _ => throw new ArgumentOutOfRangeException(nameof(bucket))
        };
        return (chat ? ChatBody : ResponsesBody).Replace("shared rules", $"shared rules {suffix}");
    }

    internal static async Task<RequestInput> ReadPrefixAsync(string body = ResponsesBody, string path = "/v1/responses",
        bool inspect = true, string method = "POST")
    {
        var context = Context(path, body);
        context.Request.Method = method;
        return Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None,
            observation: inspect ? RequestInput.ObservePrefix(context.Request) : null));
    }

    internal const string ChatBody = """
        {"model":"gpt-4o","prompt_cache_options":{"mode":"implicit"},
         "messages":[{"role":"system","content":[{"type":"text","text":"shared rules"},
                      {"type":"text","text":"second part","prompt_cache_breakpoint":{"mode":"explicit"}}]},
                     {"role":"user","content":[{"type":"text","text":"synthetic visit"}]}],
         "response_format":{"type":"json_schema","json_schema":{"name":"result","schema":{"type":"object"}}},
         "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
        """;

    [Theory]
    [InlineData("/v1/responses")]
    [InlineData("/openai/v1/responses")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/openai/v1/chat/completions")]
    [InlineData("/openai/deployments/gpt-4o/chat/completions")]
    public async Task PilotGroupsMatchBothRolloutBoundariesAcrossCacheModesAndUserText(string path)
    {
        const string implicitOptions = ""","prompt_cache_options":{"mode":"implicit"}""";
        const string explicitOptions = ""","prompt_cache_options":{"mode":"explicit","ttl":"30m"}""";
        var chat = path.EndsWith("/chat/completions", StringComparison.Ordinal);
        var options = chat ? implicitOptions : explicitOptions;
        foreach (var bucket in new[] { 9, 10, 24, 25 })
        {
            var body = BoundaryBody(bucket, chat);
            var changedMode = body.Replace(options, chat ? explicitOptions : implicitOptions);
            foreach (var variant in new[] { body, body.Replace(options, ""), changedMode, body.Replace("synthetic visit", "other") })
            {
                var context = Context(path, variant);
                context.Request.Method = "POST";
                var observation = RequestInput.ObservePrefix(context.Request);
                Assert.NotNull(observation);
                var input = Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None,
                    observation: observation));
                Assert.False(input.Affinity!.InRollout(bucket));
                Assert.True(input.Affinity.InRollout(bucket + 1));
                Assert.Equal(bucket < 10 ? "pilot" : "control", observation.Pilot10Group);
                Assert.Equal(bucket < 25 ? "pilot" : "control", observation.Pilot25Group);
            }
        }
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/openai/v1/chat/completions")]
    [InlineData("/openai/deployments/gpt-4o/chat/completions")]
    public async Task ChatRanksSystemSchemaAndToolsAndPreservesWireShape(string path)
    {
        var body = path.Contains("/deployments/") ? ChatBody.Replace("\"model\":\"gpt-4o\",", "") : ChatBody;
        var input = await ReadPrefixAsync(body, path);
        var rank = Rank(input);
        Assert.Equal(rank, Rank(await ReadPrefixAsync(body.Replace("synthetic visit", "other").Replace("implicit", "explicit"), path)));
        Assert.Equal(rank, Rank(await ReadPrefixAsync(body.Replace("\"prompt_cache_options\":{\"mode\":\"implicit\"},", ""), path)));
        foreach (var field in new[] { "shared rules", "second part", "result", "lookup" })
            Assert.NotEqual(rank, Rank(await ReadPrefixAsync(body.Replace(field, "different"), path)));
        if (path.Contains("/deployments/")) Assert.Same(input.Body, input.BodyFor(Backend()));
        using var expected = JsonDocument.Parse(body.Replace("gpt-4o", "physical-model"));
        using var actual = JsonDocument.Parse(input.BodyFor(Backend()));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
    }

    [Theory]
    [InlineData("/v1/responses")]
    [InlineData("/openai/v1/responses")]
    public async Task CacheModeDoesNotChangeRankOrRolloutForAnExplicitBoundary(string path)
    {
        var rank = Rank(await ReadPrefixAsync());
        foreach (var options in new[] { "", """{"mode":"implicit"}""", """{"ttl":"30m"}""", """{"mode":"explicit"}""" })
        {
            var body = ResponsesBody.Replace("\"prompt_cache_options\":{\"mode\":\"explicit\",\"ttl\":\"30m\"},",
                options == "" ? "" : $"\"prompt_cache_options\":{options},");
            var input = await ReadPrefixAsync(body, path);
            Assert.Equal(rank, Rank(input));
            Assert.False(input.Affinity!.InRollout(65));
            Assert.True(input.Affinity.InRollout(66));
        }
    }

    [Theory]
    [InlineData("implicit", "other")]
    [InlineData("second part", " ")]
    [InlineData("lookup", "\\uD800")]
    [InlineData("\"function\":{", "\"function\":{},\"function\":{")]
    [InlineData("\"tools\":[", "\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"lookup\"}},")]
    [InlineData("\"parameters\":{", "\"parameters\":{\"prompt_cache_breakpoint\":{},")]
    [InlineData("\"parameters\":{", "\"parameters\":{\"type\":\"string\",")]
    [InlineData("\"tools\":", "\"tool_choice\":{},\"tools\":")]
    [InlineData("\"tools\":", "\"tools2\":")]
    [InlineData("\"text\":\"shared rules\"", "\"text\":\"shared rules\",\"prompt_cache_breakpoint\":{\"mode\":\"explicit\"}")]
    [InlineData("\"text\":\"synthetic visit\"", "\"text\":\"synthetic visit\",\"prompt_cache_breakpoint\":{\"mode\":\"explicit\"}")]
    public async Task AmbiguousChatSkipsAffinityWithoutChangingDeploymentRequests(string before, string after)
    {
        var body = ChatBody.Replace(before, after);
        Assert.NotEqual(ChatBody, body);
        var input = await ReadPrefixAsync(body, "/openai/deployments/gpt-4o/chat/completions");
        Assert.Null(input.Affinity);
        Assert.Equal(body, Encoding.UTF8.GetString(input.BodyFor(Backend())));
    }

    [Fact]
    public async Task ExplicitSystemPrefixIgnoresUserTextAndDynamicFieldsAndPreservesBody()
    {
        var original = await ReadPrefixAsync();
        var changed = await ReadPrefixAsync(ResponsesBody.Replace("synthetic visit", "longer synthetic transcript")
            .Replace("different each time", "other").Replace("ignored", "other-key").Replace("30m", "5m")
            .Replace("false", "true").Replace("gpt-4o", "alias"), "/openai/v1/responses");
        Assert.Equal(Rank(original), Rank(changed));
        var parts = await ReadPrefixAsync(ResponsesBody.Replace("\"synthetic visit\"", """[{"type":"input_text","text":"other"}]"""));
        Assert.Equal(Rank(original), Rank(parts));
        using var expected = JsonDocument.Parse(ResponsesBody.Replace("gpt-4o", "physical-model"));
        using var actual = JsonDocument.Parse(original.BodyFor(Backend()));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
        Assert.Equal(ResponsesBody, Encoding.UTF8.GetString(original.Body));
    }

    [Fact]
    public async Task PlainUserStringAndSchemaWithoutToolsPreferTheSamePeerAcrossSyntheticVisits()
    {
        const string body = """
            {"model":"shared","prompt_cache_options":{"mode":"explicit","ttl":"30m"},
             "input":[{"role":"system","content":[{"type":"input_text","text":"shared rules",
                       "prompt_cache_breakpoint":{"mode":"explicit"}}]},{"role":"user","content":"visit one"}],
             "text":{"format":{"type":"json_schema","name":"result","schema":{"type":"object","properties":{}},"strict":true}}}
            """;
        var first = Rank(await ReadPrefixAsync(body));
        Assert.Equal(first, Rank(await ReadPrefixAsync(body.Replace("visit one", "visit two"))));
        Assert.NotEqual(first, Rank(await ReadPrefixAsync(body.Replace("result", "other_result"))));
    }

    [Fact]
    public async Task SystemSchemaFunctionZoneAndResolvedPoolAffectRanking()
    {
        var input = await ReadPrefixAsync();
        var rank = Rank(input);
        foreach (var field in new[] { "shared rules", "answer", "lookup" })
            Assert.NotEqual(rank, Rank(await ReadPrefixAsync(ResponsesBody.Replace(field, "different"))));
        Assert.NotEqual(rank, Rank(input, zone: "global"));
        Assert.NotEqual(rank, Rank(input, new(PoolKind.Deployment, "other")));
        Assert.NotEqual(rank, Rank(input, new(PoolKind.Model, "physical-model")));
    }

    private static string[] Rank(RequestInput input, RoutingPool? pool = null, string zone = "eu")
    {
        var peers = Enumerable.Range(0, 12).Select(i => Backend() with { AccountId = $"/accounts/{i}" }).ToArray();
        return Assert.IsType<PrefixAffinity>(input.Affinity).Rank(peers, pool ?? new(PoolKind.Deployment, "physical-model"), zone)
            .Select(peer => peer.Id).ToArray();
    }

    [Fact]
    public async Task OnlySupportedPostsCanUseAffinity()
    {
        Assert.Null((await ReadPrefixAsync(inspect: false)).Affinity);
        Assert.Null((await ReadPrefixAsync(method: "GET")).Affinity);
        Assert.Null((await ReadPrefixAsync(path: "/openai/v1/chat/completions")).Affinity);
        Assert.Null((await ReadPrefixAsync(path: "/v1/responses/other")).Affinity);
        Assert.Null((await ReadPrefixAsync(path: "/openai/deployments/gpt-4o/responses")).Affinity);
        Assert.Null((await ReadPrefixAsync(ChatBody, "/v1/chat/completions/other")).Affinity);
        Assert.Null((await ReadPrefixAsync(ChatBody, "/openai/deployments/a/b/chat/completions")).Affinity);
        Assert.Null((await ReadPrefixAsync(ChatBody, "/openai/deployments/a/chat/completions", method: "PUT")).Affinity);
    }

    [Theory]
    [InlineData("prompt_cache_options", "other")]
    [InlineData("prompt_cache_breakpoint", "other")]
    [InlineData(",\"prompt_cache_breakpoint\":{\"mode\":\"explicit\"}", "")]
    [InlineData("\"mode\":\"explicit\"}", "\"mode\":\"implicit\"}")]
    [InlineData("\"mode\":\"explicit\"}", "\"mode\":null}")]
    [InlineData("\"mode\":\"explicit\"}", "\"mode\":\"implicit\",\"mode\":\"explicit\"}")]
    [InlineData("\"role\":\"system\"", "\"role\":\"user\",\"role\":\"system\"")]
    [InlineData("\"system\"", "\"user\"")]
    [InlineData("input_text", "input_image")]
    [InlineData("shared rules", "")]
    [InlineData("}}]}", "}},{\"type\":\"input_text\",\"text\":\"after\"}]}")]
    [InlineData("\"user\"", "\"system\"")]
    [InlineData("\"synthetic visit\"", "[{\"type\":\"input_text\",\"text\":\"other\",\"prompt_cache_breakpoint\":{\"mode\":\"explicit\"}}]")]
    [InlineData("\"metadata\"", "\"instructions\"")]
    [InlineData("\"function\"", "\"web_search\"")]
    [InlineData("\"json_schema\"", "\"unknown\"")]
    public async Task UnsafeOrAmbiguousPrefixFallsBackWithoutRejectingRequest(string before, string after)
    {
        var body = ResponsesBody.Replace(before, after);
        Assert.NotEqual(ResponsesBody, body);
        Assert.Null((await ReadPrefixAsync(body)).Affinity);
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/openai/v1/responses")]
    public async Task V1ExtractsModelAndStreamingAndRewritesOnlyTopLevelModel(string path)
    {
        var context = Context(path, """{"model":"gpt-4o@2024-11-20","stream":true,"messages":[{"model":"retain-me","content":"hello"}],"temperature":0.25}""");
        var input = Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal("gpt-4o@2024-11-20", input.RequestedModel);
        Assert.True(input.Streaming);
        Assert.Equal(path.StartsWith("/v1/", StringComparison.Ordinal) ? "/openai" + path : path, input.PathFor(Backend()).Value);
        using var rewritten = JsonDocument.Parse(input.BodyFor(Backend()));
        Assert.Equal("physical-model", rewritten.RootElement.GetProperty("model").GetString());
        Assert.True(rewritten.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("retain-me", rewritten.RootElement.GetProperty("messages")[0].GetProperty("model").GetString());
        Assert.Equal(0.25, rewritten.RootElement.GetProperty("temperature").GetDouble());
        using var original = JsonDocument.Parse(input.Body);
        Assert.Equal("gpt-4o@2024-11-20", original.RootElement.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid JSON")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"model\":123}")]
    [InlineData("{\"model\":\" \"}")]
    [InlineData("{\"model\":\"gpt-4o\",\"model\":\"gpt-4o\"}")]
    public async Task V1RequiresJsonObjectWithNonemptyStringModel(string body)
    {
        var context = Context("/v1/chat/completions", body);
        Assert.Null(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal(400, context.Response.StatusCode);
    }

    [Fact]
    public async Task AzureRewritesOnlyTheDeploymentSegmentAndKeepsBodyBytes()
    {
        var context = Context("/openai/deployments/gpt-4o@2024-11-20/chat/gpt-4o@2024-11-20", "{ \"stream\":true, \"model\":\"keep\" }");
        var input = Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal("gpt-4o@2024-11-20", input.RequestedModel);
        Assert.True(input.Streaming);
        Assert.Equal("/openai/deployments/physical-model/chat/gpt-4o@2024-11-20", input.PathFor(Backend()).Value);
        Assert.Same(input.Body, input.BodyFor(Backend()));
    }

    [Fact]
    public async Task DeploymentNamesUseSegmentEscaping()
    {
        var context = Context("/openai/deployments/gpt-4o%402024-11-20/chat/completions", "{}");
        var input = Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal("gpt-4o@2024-11-20", input.RequestedModel);
        Assert.Equal("/openai/deployments/physical%20model%2Fpart/chat/completions",
            input.PathFor(Backend() with { DeploymentName = "physical model/part" }).ToUriComponent());
    }

    [Fact]
    public async Task AzureSuffixIsNotDecodedAgainWhenBuildingYarpDestination()
    {
        // ASP.NET has decoded the original %252E, %252F and %255C URI components once.
        var context = Context("/openai/deployments/gpt-4o/chat/%2E%2E/%2F/%5C", "{}");
        var input = Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None));
        var destination = RequestUtilities.MakeDestinationAddress("https://backend.example", input.PathFor(Backend()), QueryString.Empty);
        Assert.Equal("/openai/deployments/physical-model/chat/%252E%252E/%252F/%255C", destination.AbsolutePath);
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/openai/v1/chat/completions")]
    public async Task V1UsesAzureBackendPrefixAndPreservesQuery(string path)
    {
        var context = Context(path, "{\"model\":\"gpt-4o\"}");
        var input = Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None));
        var destination = RequestUtilities.MakeDestinationAddress("https://backend.example", input.PathFor(Backend()),
            new QueryString("?api-version=2024-06-01&tag=a%2Fb"));
        Assert.Equal("https://backend.example/openai/v1/chat/completions?api-version=2024-06-01&tag=a%2Fb", destination.AbsoluteUri);
    }

    [Theory]
    [InlineData("/openai/deployments/./chat/completions")]
    [InlineData("/openai/deployments/../chat/completions")]
    [InlineData("/openai/deployments/gpt-4o/chat/../completions")]
    [InlineData("/openai/deployments/gpt-4o/chat/./completions")]
    [InlineData("/openai/deployments/gpt-4o/chat\\completions")]
    [InlineData("/v1/../chat/completions")]
    [InlineData("/v1/./chat/completions")]
    [InlineData("/v1/chat\\completions")]
    [InlineData("/openai/v1/../chat/completions")]
    [InlineData("/openai/v1/./chat/completions")]
    [InlineData("/openai/v1/chat\\completions")]
    public async Task PathsWithDecodedDotSegmentsOrBackslashesAreRejected(string path)
    {
        var context = Context(path, "{\"model\":\"gpt-4o\"}");
        Assert.Null(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal(400, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/unknown")]
    [InlineData("/openai/deployments//chat/completions")]
    [InlineData("/v1")]
    public async Task InvalidRoutingPathReturnsBadRequest(string path)
    {
        var context = Context(path, "{}");
        Assert.Null(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal(400, context.Response.StatusCode);
    }

    [Fact]
    public async Task DeclaredOversizedBodyIsRejectedBeforeReading()
    {
        var context = Context("/openai/deployments/gpt-4o/chat/completions", "{}");
        context.Request.ContentLength = RequestInput.DefaultMaximumBodyBytes + 1;
        Assert.Null(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal(413, context.Response.StatusCode);
        Assert.Equal(0, context.Request.Body.Position);
    }

    [Fact]
    public async Task ChunkedBodyLimitRejectsExtraByteWithoutTrustingContentLength()
    {
        var context = Context("/openai/deployments/gpt-4o/audio/transcriptions", "");
        context.Request.Body = new MemoryStream(new byte[RequestInput.DefaultMaximumBodyBytes + 100]);
        Assert.Null(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal(413, context.Response.StatusCode);
        Assert.Equal(RequestInput.DefaultMaximumBodyBytes + 1, context.Request.Body.Position);
    }

    [Fact]
    public async Task MaximumSizeAzureBodyIsAllowedWithoutJsonParsingRequirement()
    {
        var context = Context("/openai/deployments/gpt-4o/audio/transcriptions", "");
        context.Request.Body = new MemoryStream(new byte[RequestInput.DefaultMaximumBodyBytes]);
        var input = Assert.IsType<RequestInput>(await RequestInput.ReadAsync(context, CancellationToken.None));
        Assert.Equal(RequestInput.DefaultMaximumBodyBytes, input.Body.Length);
        Assert.False(input.Streaming);
    }

    [Fact]
    public async Task ClientCancellationIsNotConvertedToValidationError()
    {
        var context = Context("/v1/chat/completions", "{\"model\":\"gpt-4o\"}");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RequestInput.ReadAsync(context, new CancellationToken(true)));
    }

    private static DefaultHttpContext Context(string path, string body)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = new PathString(path);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return context;
    }

    private static Deployment Backend() => new("account", "account", new Uri("https://backend.example"), "westeurope",
        "physical-model", new ModelKey("gpt-4o", "2024-11-20"), "Standard", 1, "eu", 1, false);
}
