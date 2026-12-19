using Microsoft.Extensions.Options;
using openai_loadbalancer.Health;
using openai_loadbalancer.Routing;

namespace openai_loadbalancer.Pipeline;

public sealed record SelectionResult(Deployment? Deployment, HealthAttempt? Attempt, TimeSpan? RetryAfter,
    Deployment? Preferred = null, bool Applied = false);

public interface IDeploymentSelector
{
    SelectionResult Select(RoutingTable table, RoutingPool pool, string zone, IReadOnlySet<string> tried,
        PrefixAffinity? affinity = null);
}

public interface ISelectionRandom
{
    double NextDouble();
}

public sealed class SelectionRandom : ISelectionRandom
{
    public double NextDouble() => Random.Shared.NextDouble();
}

public sealed class DeploymentSelector(IHealthState health, ISelectionRandom? random = null,
    IOptions<RequestPipelineOptions>? options = null) : IDeploymentSelector
{
    private readonly ISelectionRandom random = random ?? new SelectionRandom();
    private readonly PrefixAffinityOptions settings = options?.Value.PrefixAffinity ?? new();

    public SelectionResult Select(RoutingTable table, RoutingPool pool, string zone, IReadOnlySet<string> tried,
        PrefixAffinity? affinity = null)
    {
        var triedIds = new HashSet<string>(tried, StringComparer.OrdinalIgnoreCase);
        var candidates = table.GetDeployments(pool).Where(deployment =>
            !deployment.Disabled && deployment.Weight > 0 && !triedIds.Contains(deployment.Id) &&
            (zone == "global" || deployment.Zone == zone)).ToArray();
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool? probeDegraded = triedIds.Count == 0 ? null : false;
        while (true)
        {
            var states = health.GetSnapshot().ToDictionary(state => state.DeploymentId, StringComparer.OrdinalIgnoreCase);
            var available = candidates.Where(deployment => !rejected.Contains(deployment.Id) &&
                states.TryGetValue(deployment.Id, out var state) && state.CanAttempt).ToArray();
            var degraded = available.Where(deployment => states[deployment.Id].State == DeploymentHealth.Degraded).ToArray();
            var healthy = available.Where(deployment => states[deployment.Id].State != DeploymentHealth.Degraded).ToArray();
            if (degraded.Length > 0)
                probeDegraded ??= random.NextDouble() < 0.05;
            var group = degraded.Length > 0 && (probeDegraded == true || healthy.Length == 0) ? degraded : healthy;
            if (group.Length == 0)
            {
                var throttles = candidates.Where(deployment => states.TryGetValue(deployment.Id, out var state) &&
                    state.State == DeploymentHealth.Throttled && !state.AccountOpen && state.RetryAfter > TimeSpan.Zero)
                    .Select(deployment => states[deployment.Id].RetryAfter).ToArray();
                return new(null, null, throttles.Length == 0 ? null : throttles.Min());
            }

            var tier = group.Min(deployment => deployment.Tier);
            var peers = group.Where(deployment => deployment.Tier == tier).ToArray();
            // Preserve the usual lottery for degraded and half-open probes and all retries.
            var preference = affinity != null && settings.Mode != "off" && triedIds.Count == 0 && peers.Length > 1 &&
                peers.All(peer => states[peer.Id].State == DeploymentHealth.Healthy) ? affinity : null;
            Deployment? preferred = null;
            if (preference != null && settings.AppliesTo(preference))
            {
                var ranked = preference.Rank(peers, pool, zone);
                preferred = ranked[0];
                var weight = peers.Sum(peer => (double)peer.Weight);
                foreach (var peer in ranked)
                {
                    var limit = Math.Max(1, (int)Math.Ceiling(settings.TierConcurrency * (double)peer.Weight / weight));
                    if (health.TryAcquire(peer.Id, limit) is { } reserved)
                        return new(peer, reserved, null, preferred, Applied: true);
                }
                // The limit is soft. Saturation alone must never spill traffic into a higher tier.
            }
            var deployment = Pick(peers);
            var attempt = health.TryAcquire(deployment.Id);
            if (attempt != null)
            {
                // In observe, inspect the exact peers only after the normal lottery and successful acquisition.
                preferred ??= preference?.Rank(peers, pool, zone)[0];
                return new(deployment, attempt, null, preferred);
            }
            // Another request can claim a half-open probe after the snapshot. Try each remaining ID at most once.
            rejected.Add(deployment.Id);
        }
    }

    private Deployment Pick(Deployment[] deployments)
    {
        var target = random.NextDouble() * deployments.Sum(deployment => (double)deployment.Weight);
        foreach (var deployment in deployments)
        {
            target -= (double)deployment.Weight;
            if (target < 0)
                return deployment;
        }
        return deployments[^1];
    }
}
