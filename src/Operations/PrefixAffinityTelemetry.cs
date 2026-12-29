using Azure.Core;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.Logging.Console;
using openai_loadbalancer.Pipeline;
using openai_loadbalancer.Routing;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;

namespace openai_loadbalancer.Operations;

public sealed class PrefixAffinityObservation
{
    internal PrefixAffinityObservation(string api) => Api = api;

    public string Api { get; }
    public string CacheMode { get; internal set; } = "unknown";
    public string Coverage { get; internal set; } = "invalid";
    public string Pilot10Group { get; internal set; } = "ineligible";
    public string Pilot25Group { get; internal set; } = "ineligible";
    internal ModelKey? Model { get; private set; }
    internal string? ActualRegion { get; private set; }
    internal string? PreferredRegion { get; private set; }
    internal int Tier { get; private set; } = -1;
    internal string Choice { get; private set; } = "unavailable";
    internal bool Applied { get; private set; }

    internal void FirstChoice(Deployment actual, Deployment? preferred, bool applied)
    {
        Model = actual.Model;
        ActualRegion = actual.Region;
        PreferredRegion = preferred?.Region;
        Tier = actual.Tier;
        Choice = preferred == null ? "unavailable" : preferred == actual ? "same" : "different";
        Applied = applied;
    }
}

// The private factory sees only these two events. Never attach the dedicated exporter to the host's log providers.
public sealed class PrefixAffinityTelemetry : IDisposable
{
    private readonly ILoggerFactory factory;
    private readonly ILogger logger;
    private readonly PrefixAffinityOptions settings;
    private readonly string export;

    internal static PrefixAffinityTelemetry Create(PrefixAffinityOptions settings, string? connection, IServiceProvider services)
    {
        if (settings.Mode == "off" || string.IsNullOrWhiteSpace(connection)) return new(settings);
        try
        {
            var exporter = new AzureMonitorLogExporter(new AzureMonitorExporterOptions
            {
                ConnectionString = connection,
                Credential = services.GetRequiredService<TokenCredential>(),
                DisableOfflineStorage = true,
                EnableLiveMetrics = false,
                EnableTraceBasedLogsSampler = false
            });
            return new(settings, exporter);
        }
        catch (Exception)
        {
            // Invalid destinations and credential setup must neither block startup nor expose exception details.
            return new(settings, unavailable: true);
        }
    }

    public PrefixAffinityTelemetry(PrefixAffinityOptions settings, BaseExporter<LogRecord>? exporter = null, bool unavailable = false)
    {
        this.settings = settings;
        export = exporter != null ? "azure_monitor" : unavailable ? "unavailable" : "console";
        factory = LoggerFactory.Create(builder =>
        {
            builder.AddJsonConsole().AddConsole(options => options.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite);
            if (exporter == null) return;
            builder.AddOpenTelemetry(options =>
            {
                options.IncludeScopes = false;
                options.IncludeFormattedMessage = true;
                // Without a constant instance name the exporter falls back to the replica hostname.
                options.SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService("openai-loadbalancer", serviceInstanceId: "shared"));
                options.AddProcessor(new AffinityBatchProcessor(exporter));
            });
        });
        logger = factory.CreateLogger<PrefixAffinityTelemetry>();
    }

    internal void LogConfiguration() =>
        Write(new EventId(6914, "PrefixAffinityConfiguration"),
            "{EventName} {Mode} {RolloutPercent} {TierConcurrency} {Export}",
            "PrefixAffinityConfiguration", settings.Mode, settings.RolloutPercent, settings.TierConcurrency, export);

    internal void Record(PrefixAffinityObservation observation, ModelKey? model, int status, string outcome,
        double latencyMs, int attempts, bool had429)
    {
        Write(new EventId(6915, "PrefixAffinityObservation"),
            "{EventName} {Mode} {RolloutPercent} {Api} {CacheMode} {Coverage} {Model} {ActualRegion} {PreferredRegion} " +
            "{Tier} {Choice} {Status} {Outcome} {LatencyMs} {Attempts} {Had429} {Applied} {Pilot10Group} {Pilot25Group}",
            "PrefixAffinityObservation", settings.Mode, settings.RolloutPercent, observation.Api, observation.CacheMode,
            observation.Coverage, Label((observation.Model ?? model)?.ToString()), Label(observation.ActualRegion),
            Label(observation.PreferredRegion), observation.Tier, observation.Choice, status, outcome, (long)latencyMs,
            attempts, had429, observation.Applied, observation.Pilot10Group, observation.Pilot25Group);
    }

    private void Write(EventId id, string template, params object?[] fields)
    {
        try
        {
            logger.LogInformation(id, template, fields);
        }
        catch (AggregateException)
        {
            // LoggerFactory aggregates provider failures. Losing an observation must never fail a request.
        }
    }

    private static string Label(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '-' or '_' or '.')
            ? value : "unknown";

    private sealed class AffinityBatchProcessor(BaseExporter<LogRecord> exporter) : BatchLogRecordExportProcessor(exporter)
    {
        public override void OnEnd(LogRecord record)
        {
            if (record.EventId.Name is not ("PrefixAffinityConfiguration" or "PrefixAffinityObservation")) return;
            record.TraceId = default;
            record.SpanId = default;
            record.TraceFlags = default;
            record.TraceState = null;
            base.OnEnd(record);
        }
    }

    public void Dispose() => factory.Dispose();
}
