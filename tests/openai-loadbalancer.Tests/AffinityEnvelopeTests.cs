using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.AspNetCore.Http;
using openai_loadbalancer.Credentials;

namespace openai_loadbalancer.Tests;

[CollectionDefinition("Console capture", DisableParallelization = true)]
public sealed class ConsoleCaptureCollection;

public partial class RequestPipelineTests
{
    private static readonly string[] ConfigurationFields = ["EventName", "Mode", "RolloutPercent", "TierConcurrency", "Export"];

    private static void AssertFields(JsonElement element, params string[] fields) =>
        Assert.Equal(fields.Order(), element.EnumerateObject().Select(p => p.Name).Order());

    [Collection("Console capture")]
    public sealed class ConsoleEnvelopeTests
    {
        [Fact]
        public async Task JsonConsoleOnlyContainsConfigurationAndSafeObservationFields()
        {
            await using var server = await Server.StartAsync(context => context.Response.WriteAsync("ok"));
            using var output = new StringWriter();
            var original = Console.Out;
            try
            {
                Console.SetOut(output);
                await using var proxy = await Proxy.StartAsync([Source(server)],
                    prefixAffinity: new() { Mode = "enabled", RolloutPercent = 25 });
                using var request = Request("/v1/responses", RequestInputTests.BoundaryBody(24));
                using var response = await proxy.Client.SendAsync(request);
                await CompletedRequestAsync(proxy);
            }
            finally
            {
                Console.SetOut(original);
            }

            var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, lines.Length);
            for (var i = 0; i < lines.Length; i++)
            {
                using var json = JsonDocument.Parse(lines[i]);
                AssertFields(json.RootElement, "Category", "EventId", "LogLevel", "Message", "State");
                var state = json.RootElement.GetProperty("State");
                var fields = i == 0 ? ConfigurationFields : ObservationFields;
                AssertFields(state, [.. fields, "{OriginalFormat}"]);
                if (i == 0) continue;
                Assert.Equal("control", state.GetProperty("Pilot10Group").GetString());
                Assert.Equal("pilot", state.GetProperty("Pilot25Group").GetString());
                Assert.False(state.GetProperty("Applied").GetBoolean());
            }
            AssertNoPrivateData(output.ToString());
        }
    }

    [Fact]
    public async Task AzureMonitorSendsOnlyUncorrelatedMessageEnvelopesToTheDedicatedTransport()
    {
        using var handler = new CaptureEnvelope();
        using var transport = new HttpClientTransport(new HttpClient(handler));
        var exporter = new AzureMonitorLogExporter(new AzureMonitorExporterOptions
        {
            ConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000001;IngestionEndpoint=https://ingestion.example/",
            Credential = new FakeTokenCredential(),
            DisableOfflineStorage = true,
            EnableLiveMetrics = false,
            EnableTraceBasedLogsSampler = false,
            Transport = transport
        });
        await using var server = await Server.StartAsync(context => context.Response.WriteAsync("ok"));
        await using (var proxy = await Proxy.StartAsync([Source(server)],
            prefixAffinity: new() { Mode = "observe", RolloutPercent = 0 }, affinityExporter: exporter))
        {
            using var request = Request("/openai/v1/responses", RequestInputTests.BoundaryBody(24));
            using var response = await proxy.Client.SendAsync(request);
            await CompletedRequestAsync(proxy);
        }
        Assert.Equal("Bearer devkit-token", handler.Authorization);
        var lines = handler.Data.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var names = new[] { "PrefixAffinityConfiguration", "PrefixAffinityObservation" };
        for (var i = 0; i < lines.Length; i++)
        {
            using var json = JsonDocument.Parse(lines[i]);
            AssertFields(json.RootElement, "data", "iKey", "name", "tags", "time");
            var tags = json.RootElement.GetProperty("tags");
            Assert.Equal("shared", tags.GetProperty("ai.cloud.roleInstance").GetString());
            AssertFields(tags, "ai.cloud.role", "ai.cloud.roleInstance", "ai.application.ver", "ai.internal.sdkVersion");
            var data = json.RootElement.GetProperty("data");
            AssertFields(data, "baseData", "baseType");
            Assert.Equal("MessageData", data.GetProperty("baseType").GetString());
            AssertFields(data.GetProperty("baseData"), "message", "properties", "severityLevel", "ver");
            var properties = data.GetProperty("baseData").GetProperty("properties");
            var fields = i == 0 ? ConfigurationFields : ObservationFields;
            AssertFields(properties, [.. fields, "CategoryName", "EventId"]);
            Assert.Equal(names[i], properties.GetProperty("EventName").GetString());
            Assert.Equal("observe", properties.GetProperty("Mode").GetString());
            Assert.Equal("0", properties.GetProperty("RolloutPercent").GetString());
            if (i == 0) continue;
            Assert.Equal("control", properties.GetProperty("Pilot10Group").GetString());
            Assert.Equal("pilot", properties.GetProperty("Pilot25Group").GetString());
        }
        AssertNoPrivateData(handler.Data);
    }

    private sealed class CaptureEnvelope : HttpMessageHandler
    {
        public string Data { get; private set; } = "";
        public string? Authorization { get; private set; }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token) =>
            SendAsync(request, token).GetAwaiter().GetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Authorization = request.Headers.Authorization?.ToString();
            var bytes = await request.Content!.ReadAsByteArrayAsync(token);
            using var stream = new MemoryStream(bytes);
            using var reader = new StreamReader(bytes[0] == 31 ? new GZipStream(stream, CompressionMode.Decompress) : stream);
            Data += await reader.ReadToEndAsync(token) + "\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"itemsReceived":2,"itemsAccepted":2,"errors":[]}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
