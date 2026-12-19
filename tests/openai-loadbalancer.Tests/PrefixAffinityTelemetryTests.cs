using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using openai_loadbalancer.Operations;
using openai_loadbalancer.Pipeline;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace openai_loadbalancer.Tests;

public partial class RequestPipelineTests
{
    [Fact]
    public void MissingCredentialForDedicatedExportDoesNotBlockStartupOrRegisterGlobalProviders()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RequestPipeline:PrefixAffinity:Mode"] = "observe",
            ["Operations:PrefixAffinityConnectionString"] = "invalid"
        }).Build();
        using var services = new ServiceCollection().AddRequestPipeline(config).BuildServiceProvider();
        Assert.NotNull(services.GetRequiredService<PrefixAffinityTelemetry>());
        Assert.Empty(services.GetServices<Microsoft.Extensions.Logging.ILoggerProvider>());
    }

    [Fact]
    public async Task IsolatedExportOnlyContainsConfigAndSafeFirstChoiceAtCompletion()
    {
        var exporter = new CaptureLogs();
        var count = 0;
        await using var server = await Server.StartAsync(async context =>
        {
            context.Response.Headers["apim-request-id"] = "private-backend-id";
            if (Interlocked.Increment(ref count) == 1)
            {
                context.Response.StatusCode = 429;
                context.Response.Headers.RetryAfter = "120";
            }
            await context.Response.WriteAsync("private-response");
        });
        var settings = new PrefixAffinityOptions { Mode = "observe", RolloutPercent = 0 };
        await using (var proxy = await Proxy.StartAsync([
            Source(server, "west", "ProvisionedManaged"), Source(server, "east", "ProvisionedManaged"),
            Source(server, "other-tier")], prefixAffinity: settings, affinityExporter: exporter))
        {
            using var activity = new Activity("private-activity").SetIdFormat(ActivityIdFormat.W3C)
                .AddBaggage("user.id", "private-user").Start();
            activity.TraceStateString = "tenant=private-state";
            using var request = Request("/openai/v1/responses", RequestInputTests.ResponsesBody);
            using var response = await proxy.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var record = await CompletedRequestAsync(proxy);
            Assert.Equal(2, server.RequestCount);
            Assert.Equal(2, record.Attempts.Count);
            Assert.Equal(0, proxy.Health.LimitedAttempts);
            proxy.Health.AssertReleased();
            Assert.DoesNotContain("affinity", JsonSerializer.Serialize(record), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(2, exporter.Events.Count);
        var config = exporter.Events[0];
        Assert.Equal("PrefixAffinityConfiguration", config["EventName"]);
        Assert.Equal("observe", config["Mode"]);
        Assert.Equal(0, config["RolloutPercent"]);
        Assert.Equal(8, config["TierConcurrency"]);
        Assert.Equal("azure_monitor", config["Export"]);
        var observed = exporter.Events[1];
        Assert.Equal("PrefixAffinityObservation", observed["EventName"]);
        Assert.Equal("eligible", observed["Coverage"]);
        Assert.Equal("explicit", observed["CacheMode"]);
        Assert.Equal("responses", observed["Api"]);
        Assert.Equal(Model, observed["Model"]);
        Assert.Equal("westeurope", observed["ActualRegion"]);
        Assert.Equal("westeurope", observed["PreferredRegion"]);
        Assert.Equal(0, observed["Tier"]);
        Assert.Contains(observed["Choice"], new object[] { "same", "different" });
        Assert.Equal(200, observed["Status"]);
        Assert.Equal("success", observed["Outcome"]);
        Assert.True((long)observed["LatencyMs"]! >= 0);
        Assert.Equal(2, observed["Attempts"]);
        Assert.Equal(true, observed["Had429"]);
        Assert.Equal(false, observed["Applied"]);
        Assert.Equal(new[] { "ActualRegion", "Api", "Applied", "Attempts", "CacheMode", "Choice", "Coverage",
            "EventName", "Had429", "LatencyMs", "Mode", "Model", "Outcome", "PreferredRegion", "RolloutPercent",
            "Status", "Tier", "{OriginalFormat}" }.Order(), observed.Keys.Order());
        Assert.False(exporter.HasContext);
        var serialized = JsonSerializer.Serialize(exporter.Events);
        foreach (var secret in new[] { "private-", "shared rules", "synthetic visit", "ignored", "lookup", "result",
            "integration-caller", Key, "accounts/", "sha256", "different each time", "managed-identity-token" })
            Assert.DoesNotContain(secret, serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("observe")]
    public async Task OnlyAuthorizedTargetPostsContributeCoverageAndUnresolvedModelsStayPrivate(string mode)
    {
        var exporter = new CaptureLogs();
        await using var server = await Server.StartAsync(context => context.Response.WriteAsync("ok"));
        await using (var proxy = await Proxy.StartAsync([Source(server)],
            prefixAffinity: new() { Mode = mode }, affinityExporter: exporter))
        {
            var completed = 0;
            await Send(Path, RequestInputTests.ChatBody, HttpStatusCode.OK);
            await Send("/v1/chat/completions", """{"model":"gpt-4o","messages":[]}""", HttpStatusCode.OK);
            await Send("/openai/v1/chat/completions", RequestInputTests.ChatBody.Replace("implicit", "malformed"), HttpStatusCode.OK);
            await Send("/v1/responses", RequestInputTests.ResponsesBody.Replace("metadata", "prompt_cache_breakpoint"), HttpStatusCode.OK);
            await Send("/v1/responses", """{"model":"private-record-123"}""", HttpStatusCode.BadRequest);
            await Send("/v1/responses", "malformed", HttpStatusCode.BadRequest);
            await Send("/v1/responses", RequestInputTests.ResponsesBody, HttpStatusCode.Unauthorized, "bad");
            await Send("/v1/embeddings", """{"model":"gpt-4o"}""", HttpStatusCode.OK);
            Assert.Equal(5, server.RequestCount);
            Assert.Equal(0, proxy.Health.LimitedAttempts);

            async Task Send(string path, string body, HttpStatusCode status, string key = Key)
            {
                using var request = Request(path, body, key);
                using var response = await proxy.Client.SendAsync(request);
                Assert.Equal(status, response.StatusCode);
                completed++;
                await WaitUntilAsync(() => proxy.History.GetRecent(completed).Count == completed);
            }
        }
        var events = exporter.Events.Skip(1).ToArray();
        if (mode == "off")
        {
            Assert.Empty(events);
            return;
        }
        Assert.Equal(new[] { "eligible", "unmarked", "unsupported", "ambiguous", "unmarked", "invalid" },
            events.Select(item => item["Coverage"]));
        Assert.Equal("chat.completions", events[0]["Api"]);
        Assert.Equal("implicit", events[0]["CacheMode"]);
        Assert.Equal("unknown", events[4]["Model"]);
        Assert.Equal(400, events[4]["Status"]);
        Assert.DoesNotContain("private-record-123", JsonSerializer.Serialize(events));
        Assert.All(events, item => Assert.Equal("unavailable", item["Choice"]));
    }

    private sealed class CaptureLogs : BaseExporter<LogRecord>
    {
        public List<Dictionary<string, object?>> Events { get; } = [];
        public bool HasContext { get; private set; }

        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var record in batch)
            {
                HasContext |= record.TraceId != default || record.SpanId != default || record.TraceFlags != default ||
                    record.TraceState != null || record.Exception != null;
                record.ForEachScope<object?>((_, _) => HasContext = true, null);
                Events.Add(record.Attributes!.ToDictionary(pair => pair.Key, pair => pair.Value));
            }
            return ExportResult.Success;
        }
    }
}
