using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.AspNetCore.Http;
using openai_loadbalancer.Credentials;

namespace openai_loadbalancer.Tests;

public partial class RequestPipelineTests
{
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
            using var request = Request("/openai/v1/responses", RequestInputTests.ResponsesBody);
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
            var tags = json.RootElement.GetProperty("tags");
            Assert.Equal("shared", tags.GetProperty("ai.cloud.roleInstance").GetString());
            Assert.All(tags.EnumerateObject(), tag => Assert.Contains(tag.Name,
                new[] { "ai.cloud.role", "ai.cloud.roleInstance", "ai.application.ver", "ai.internal.sdkVersion" }));
            var data = json.RootElement.GetProperty("data");
            Assert.Equal("MessageData", data.GetProperty("baseType").GetString());
            var properties = data.GetProperty("baseData").GetProperty("properties");
            string[] fields = i == 0 ? ["EventName", "Mode", "RolloutPercent", "TierConcurrency", "Export"] : ObservationFields;
            Assert.Equal(fields.Append("CategoryName").Append("EventId").Order(), properties.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(names[i], properties.GetProperty("EventName").GetString());
            Assert.Equal("observe", properties.GetProperty("Mode").GetString());
            Assert.Equal("0", properties.GetProperty("RolloutPercent").GetString());
            if (i == 1) Assert.Equal("control", properties.GetProperty("Pilot10Group").GetString());
        }
        Assert.DoesNotContain("integration-caller", handler.Data);
        Assert.DoesNotContain("shared rules", handler.Data);
        Assert.DoesNotContain("synthetic visit", handler.Data);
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
