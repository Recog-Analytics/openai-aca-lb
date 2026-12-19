using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using openai_loadbalancer.Operations;
using Yarp.ReverseProxy.Forwarder;

namespace openai_loadbalancer.Pipeline;

public sealed class RequestPipelineOptions
{
    public static readonly TimeSpan MaximumOverallTimeout = TimeSpan.FromSeconds(600);

    // Non-streaming headers arrive after the whole completion, so only the overall deadline applies by default.
    public TimeSpan? NonStreamingTtfbTimeout { get; set; }
    public const int MaximumBodyBytesLimit = 1024 * 1024 * 1024;

    // Covers 25 MB audio uploads with multipart overhead.
    public int MaximumBodyBytes { get; set; } = RequestInput.DefaultMaximumBodyBytes;
    public TimeSpan StreamingTtfbTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan OverallTimeout { get; set; } = TimeSpan.FromSeconds(120);
    public PrefixAffinityOptions PrefixAffinity { get; set; } = new();
}

public sealed class PrefixAffinityOptions
{
    public string Mode { get; set; } = "off";
    public int RolloutPercent { get; set; } = 100;
    public int TierConcurrency { get; set; } = 8;

    internal bool AppliesTo(PrefixAffinity affinity) => Mode == "enabled" && affinity.InRollout(RolloutPercent);
}

public static class RequestPipelineRegistration
{
    public static IServiceCollection AddRequestPipeline(this IServiceCollection services, IConfiguration configuration)
    {
        var affinity = configuration.GetSection("RequestPipeline:PrefixAffinity");
        services.AddOptions<RequestPipelineOptions>().Bind(configuration.GetSection("RequestPipeline"))
            .Validate(options => options.NonStreamingTtfbTimeout is null || options.NonStreamingTtfbTimeout > TimeSpan.Zero,
                "NonStreamingTtfbTimeout must be positive when set.")
            .Validate(options => options.StreamingTtfbTimeout > TimeSpan.Zero && options.OverallTimeout > TimeSpan.Zero &&
                options.OverallTimeout <= RequestPipelineOptions.MaximumOverallTimeout,
                "Timeouts must be positive; overall timeout cannot exceed 600 seconds.")
            .Validate(options => options.MaximumBodyBytes is > 0 and <= RequestPipelineOptions.MaximumBodyBytesLimit,
                "MaximumBodyBytes must be between 1 byte and 1 GiB.")
            .Validate(options => options.PrefixAffinity.Mode is "off" or "observe" or "enabled",
                "PrefixAffinity Mode must be off, observe or enabled.")
            .Validate(options => options.PrefixAffinity.RolloutPercent is >= 0 and <= 100,
                "PrefixAffinity RolloutPercent must be between 0 and 100.")
            // Legacy Enabled/Callers or misspelled rollout controls must not broaden an enabled rollout.
            .Validate(options => options.PrefixAffinity.Mode != "enabled" || affinity.GetChildren().All(child =>
                new[] { "Mode", "RolloutPercent", "TierConcurrency" }.Contains(child.Key, StringComparer.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(child.Value) && !child.GetChildren().Any()),
                "Remove unknown or legacy PrefixAffinity settings before enabling.")
            .Validate(options => options.PrefixAffinity.TierConcurrency > 0,
                "PrefixAffinity TierConcurrency must be positive.")
            .ValidateOnStart();
        services.TryAddSingleton(provider => PrefixAffinityTelemetry.Create(
            provider.GetRequiredService<IOptions<RequestPipelineOptions>>().Value.PrefixAffinity,
            configuration["Operations:PrefixAffinityConnectionString"], provider));
        services.TryAddSingleton<OperationsTelemetry>();
        services.TryAddSingleton<RequestHistory>();
        services.AddHttpForwarder();
        services.AddSingleton<IBackendTokenProvider, BackendTokenProvider>();
        services.AddSingleton<ISelectionRandom, SelectionRandom>();
        services.AddSingleton<IDeploymentSelector, DeploymentSelector>();
        services.AddSingleton(_ => new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = Timeout.InfiniteTimeSpan
        }));
        services.AddSingleton<RequestPipeline>();
        return services;
    }

    public static IEndpointConventionBuilder MapRequestPipeline(this IEndpointRouteBuilder endpoints)
    {
        endpoints.ServiceProvider.GetRequiredService<PrefixAffinityTelemetry>().LogConfiguration();
        return endpoints.Map("/{**path}", (HttpContext context, RequestPipeline pipeline) => pipeline.InvokeAsync(context));
    }
}
