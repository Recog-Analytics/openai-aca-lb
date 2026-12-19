using Microsoft.Extensions.Options;
using openai_loadbalancer.Configuration;
using openai_loadbalancer.Health;
using openai_loadbalancer.Pipeline;
using openai_loadbalancer.Routing;

namespace openai_loadbalancer.Tests;

public class SelectionTests
{
    private static readonly ModelKey Model = new("gpt-4o", "2024-11-20");

    [Fact]
    public void SelectsOnlyTheRequestedModelZoneAndUntriedEnabledPositiveWeightDeployment()
    {
        var fixture = new Fixture(
            Source("wrong-model") with { Model = new("gpt-4o", "other") },
            Source("us") with { Region = "eastus" }, Source("global", sku: "GlobalStandard"),
            Source("zero", weight: 0), Source("disabled"), Source("tried"), Source("eu"));
        fixture.Overrides.Deployments.Add(new() { Account = "disabled", Deployment = "disabled", Disabled = true });
        fixture.Refresh();
        var result = fixture.Select(tried: [fixture.Id("tried")]);
        using var attempt = result.Attempt;
        Assert.Equal("eu", result.Deployment?.DeploymentName);
        Assert.NotNull(attempt);
        Assert.Null(result.RetryAfter);
    }

    [Theory]
    [InlineData("Standard", "eu")]
    [InlineData("Standard", "us")]
    [InlineData("GlobalStandard", "global")]
    public void GlobalZoneAllowsEveryDeploymentZone(string sku, string expectedZone)
    {
        var fixture = new Fixture(Source("only", sku: sku) with { Region = expectedZone == "us" ? "eastus" : "westeurope" });
        var result = fixture.Select("global");
        using var attempt = result.Attempt;
        Assert.Equal(expectedZone, result.Deployment?.Zone);
    }

    [Fact]
    public void SelectsTheLowestHealthyTierBeforeHigherTiers()
    {
        var fixture = new Fixture(Source("tier2", sku: "GlobalStandard"), Source("tier1"),
            Source("tier0", sku: "ProvisionedManaged"));
        var first = fixture.Select("global");
        first.Attempt!.Dispose();
        Assert.Equal("tier0", first.Deployment?.DeploymentName);
        var second = fixture.Select("global", [fixture.Id("tier0")]);
        second.Attempt!.Dispose();
        Assert.Equal("tier1", second.Deployment?.DeploymentName);
        var third = fixture.Select("global", [fixture.Id("tier0"), fixture.Id("tier1")]);
        third.Attempt!.Dispose();
        Assert.Equal("tier2", third.Deployment?.DeploymentName);
    }

    [Theory]
    [InlineData(0, "small")]
    [InlineData(0.2499, "small")]
    [InlineData(0.25, "large")]
    [InlineData(0.9999, "large")]
    public void ChoosesWithinTheTierInProportionToWeight(double draw, string expected)
    {
        var fixture = new Fixture(Source("small", weight: 1), Source("large", weight: 3));
        fixture.Random.Draw = draw;
        var result = fixture.Select();
        using var attempt = result.Attempt;
        Assert.Equal(expected, result.Deployment?.DeploymentName);
    }

    [Fact]
    public async Task DeploymentPoolRankingIsStableAcrossReplicasOrderAndUnrelatedModelChanges()
    {
        var pool = new RoutingPool(PoolKind.Deployment, "shared");
        var sources = Enumerable.Range(0, 8).Select(i => Source(i.ToString()) with
        { DeploymentName = "shared", AccountId = $"/accounts/{i}" }).ToArray();

        static async Task<string> Rank(DiscoveredDeployment[] sources, RoutingPool pool)
        {
            var fixture = new Fixture(sources);
            var affinity = (await RequestInputTests.ReadPrefixAsync()).Affinity!;
            var peers = fixture.Table.GetDeployments(pool).ToArray();
            return string.Concat(affinity.Rank(peers, pool, "eu").Select(peer => peer.AccountName));
        }

        // Fixed vector computed independently from the framed SHA-256 inputs.
        Assert.Equal("45067231", await Rank(sources, pool));
        Assert.Equal("45067231", await Rank(sources.Reverse().ToArray(), pool with { Name = "SHARED" }));
        Assert.Equal("4567231", await Rank(sources[1..], pool));
        sources[0] = sources[0] with { Model = Model with { Version = "other" } };
        Assert.Equal("45670231", await Rank(sources, pool));
        sources[0] = sources[0] with { Model = Model with { Name = "other" } };
        Assert.Equal("04567231", await Rank(sources, pool));
    }

    [Fact]
    public async Task ManySyntheticPrefixesFollowEffectiveWeights()
    {
        var fixture = new Fixture(Source("small"), Source("large"));
        fixture.Overrides.Deployments.Add(new() { Account = "large", Deployment = "large", WeightMultiplier = 3 });
        fixture.Refresh();
        var peers = fixture.Table.Deployments.ToArray();
        var small = 0;
        for (var i = 0; i < 2000; i++)
        {
            var input = await RequestInputTests.ReadPrefixAsync(RequestInputTests.ResponsesBody.Replace("shared rules", $"rules-{i}"));
            if (input.Affinity!.Rank(peers, RoutingPool.For(Model), "eu")[0].DeploymentName == "small") small++;
        }
        Assert.InRange(small, 440, 560);
    }

    [Fact]
    public async Task HotPrefixFillsWeightedSharesAtomicallyThenUsesRandomInTheSameTier()
    {
        var fixture = new Fixture(Source("small", "ProvisionedManaged", 1), Source("large", "ProvisionedManaged", 3),
            Source("foreign", "ProvisionedManaged") with { Region = "eastus" }, Source("payg"));
        var affinity = (await RequestInputTests.ReadPrefixAsync()).Affinity!;
        var held = new SelectionResult[8];
        Parallel.For(0, held.Length, i => held[i] = fixture.Select(affinity: affinity));
        Assert.Equal(2, held.Count(result => result.Deployment!.DeploymentName == "small"));
        Assert.Equal(6, held.Count(result => result.Deployment!.DeploymentName == "large"));
        fixture.Refresh();
        foreach (var draw in new[] { 0.0, 0.99 })
        {
            fixture.Random.Draw = draw;
            var overflow = fixture.Select(affinity: affinity);
            using var attempt = overflow.Attempt;
            Assert.Equal(draw == 0 ? "small" : "large", overflow.Deployment!.DeploymentName);
        }
        foreach (var result in held) result.Attempt!.Dispose();
        var first = fixture.Select(affinity: affinity);
        using var released = first.Attempt;
        Assert.Equal(held[0].Deployment!.Tier, first.Deployment!.Tier);
        Assert.Equal(2, fixture.Random.Draws);
    }

    [Fact]
    public async Task AffinityPreservesDegradedAndHalfOpenProbesAndSkipsRetries()
    {
        var fixture = new Fixture(Source("slow"), Source("a"), Source("b"), Source("c"));
        var affinity = (await RequestInputTests.ReadPrefixAsync()).Affinity!;
        fixture.Sample("a", 1);
        fixture.Sample("slow", 4);
        var probe = fixture.Select(affinity: affinity);
        probe.Attempt!.Dispose();
        Assert.Equal("slow", probe.Deployment!.DeploymentName);
        fixture.Random.Draw = 0.99;
        var retry = fixture.Select(tried: [fixture.Id("a")], affinity: affinity);
        retry.Attempt!.Dispose();
        Assert.Equal("c", retry.Deployment!.DeploymentName);
        fixture.Trip("c");
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        var halfOpen = fixture.Select(affinity: affinity);
        halfOpen.Attempt!.Complete(HealthOutcome.Success);
        Assert.Equal("c", halfOpen.Deployment!.DeploymentName);
        Assert.Equal(5, fixture.Random.Draws);
    }

    [Theory]
    [InlineData(0, 0, false, false)]
    [InlineData(0.8, 0, false, false)]
    [InlineData(0.8, 1, false, false)]
    [InlineData(0.8, 3, false, false)]
    [InlineData(0, 0, true, false)]
    [InlineData(0.9, 0, true, false)]
    [InlineData(0.9, 0, false, true)]
    public async Task ObservationUsesExactlyTheOffLotterySnapshotsAndAcquisitions(
        double draw, int rejected, bool degraded, bool retry)
    {
        var fixture = new Fixture(Source("a", "ProvisionedManaged", 1), Source("b", "ProvisionedManaged", 3),
            Source("c", "ProvisionedManaged"), Source("foreign", "ProvisionedManaged") with { Region = "eastus" },
            Source("payg"));
        if (degraded)
        {
            fixture.Sample("a", 1);
            fixture.Sample("c", 4);
        }
        var snapshot = fixture.Health.GetSnapshot();
        var affinity = (await RequestInputTests.ReadPrefixAsync()).Affinity!;
        var tried = new HashSet<string>();
        if (retry) tried.Add(fixture.Id("a"));
        var pool = RoutingPool.For(Model);
        var off = Select("off");
        var observed = Select("observe");
        Assert.Equal(off.Result.Deployment, observed.Result.Deployment);
        Assert.Equal(off.Draws, observed.Draws);
        Assert.Equal(off.Health.Snapshots, observed.Health.Snapshots);
        Assert.Equal(off.Health.Claims, observed.Health.Claims);
        Assert.All(observed.Health.Claims, claim => Assert.Null(claim.Limit));
        Assert.False(observed.Result.Applied);
        Assert.Null(off.Result.Preferred);
        if (retry || rejected == 3 || (degraded && draw == 0))
            Assert.Null(observed.Result.Preferred);
        else
        {
            var peers = fixture.Table.Deployments.Where(peer => peer.Zone == "eu" && peer.Tier == 0 &&
                !(degraded && peer.DeploymentName == "c") && !observed.Health.Claims.Take(rejected).Any(c => c.Id == peer.Id));
            Assert.Equal(affinity.Rank(peers.ToArray(), pool, "eu")[0], observed.Result.Preferred);
        }

        (SelectionResult Result, SnapshotHealth Health, int Draws) Select(string mode)
        {
            var health = new SnapshotHealth(snapshot, fixture.Health) { RejectCount = rejected };
            var random = new FixedRandom { Draw = draw };
            var settings = Options.Create(new RequestPipelineOptions { PrefixAffinity = new() { Mode = mode, RolloutPercent = 0 } });
            var result = new DeploymentSelector(health, random, settings).Select(fixture.Table, pool, "eu", tried, affinity);
            result.Attempt?.Dispose();
            return (result, health, random.Draws);
        }
    }

    [Theory]
    [InlineData(0.0499, "slow")]
    [InlineData(0.05, "healthy")]
    [InlineData(0.9999, "healthy")]
    public void FivePercentOfDrawsProbeDegradedBeforeTheHealthyTier(double draw, string expected)
    {
        var fixture = new Fixture(Source("slow", sku: "ProvisionedManaged"), Source("healthy"));
        fixture.Sample("healthy", 1);
        fixture.Sample("slow", 4);
        fixture.Random.Draw = draw;
        var result = fixture.Select();
        using var attempt = result.Attempt;
        Assert.Equal(expected, result.Deployment?.DeploymentName);
    }

    [Fact]
    public void RetriesPreferHealthyDeploymentsInsteadOfTakingAnotherDegradedProbeLottery()
    {
        var fixture = new Fixture(Source("slow", sku: "ProvisionedManaged"), Source("healthy"), Source("tried"));
        fixture.Sample("healthy", 1);
        fixture.Sample("slow", 4);
        fixture.Random.Draw = 0;
        var result = fixture.Select(tried: [fixture.Id("tried")]);
        using var attempt = result.Attempt;
        Assert.Equal("healthy", result.Deployment?.DeploymentName);
    }

    [Fact]
    public void DegradedFallbackUsesTheLowestTierWhenNoHealthyDeploymentRemains()
    {
        var fixture = new Fixture(Source("slow1"), Source("slow0", sku: "ProvisionedManaged"),
            Source("peer1"), Source("peer2"), Source("peer3"));
        foreach (var name in new[] { "peer1", "peer2", "peer3" })
            fixture.Sample(name, 1);
        fixture.Sample("slow1", 4);
        fixture.Sample("slow0", 4);
        fixture.Random.Draw = 0.5;
        Assert.All(fixture.Health.GetSnapshot().Where(state => state.DeploymentId.Contains("-slow")),
            state => Assert.Equal(DeploymentHealth.Degraded, state.State));
        var result = fixture.Select(tried: [fixture.Id("peer1"), fixture.Id("peer2"), fixture.Id("peer3")]);
        using var attempt = result.Attempt;
        Assert.Equal("slow0", result.Deployment?.DeploymentName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkipsThrottledOpenAndMisconfiguredDeployments(bool marked)
    {
        var fixture = new Fixture(Source("throttled"), Source("open"), Source("misconfigured"), Source("healthy"));
        fixture.Finish("throttled", HealthOutcome.Throttled, "20");
        fixture.Trip("open");
        fixture.Finish("misconfigured", HealthOutcome.Misconfigured);
        var result = fixture.Select(affinity: marked ? (await RequestInputTests.ReadPrefixAsync()).Affinity : null);
        using var attempt = result.Attempt;
        Assert.Equal("healthy", result.Deployment?.DeploymentName);
    }

    [Fact]
    public void ReturnsTheShortestThrottleOfEligibleUntriedDeployments()
    {
        var fixture = new Fixture(Source("long"), Source("short"), Source("tried"),
            Source("foreign") with { Region = "eastus" });
        fixture.Finish("long", HealthOutcome.Throttled, "30");
        fixture.Finish("short", HealthOutcome.Throttled, "10");
        fixture.Finish("tried", HealthOutcome.Throttled, "1");
        fixture.Finish("foreign", HealthOutcome.Throttled, "1");
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        var result = fixture.Select(tried: [fixture.Id("tried")]);
        Assert.Null(result.Deployment);
        Assert.Null(result.Attempt);
        Assert.Equal(TimeSpan.FromSeconds(8), result.RetryAfter);
    }

    [Fact]
    public void ReturnsUnavailableWhenNoEligibleThrottleExistsIncludingAnOpenAccount()
    {
        var fixture = new Fixture(Source("only"));
        using var concurrent = fixture.Health.TryAcquire(fixture.Id("only"))!;
        fixture.Finish("only", HealthOutcome.Throttled, "60");
        concurrent.Complete(HealthOutcome.AccountFailure);
        var result = fixture.Select();
        Assert.Null(result.Deployment);
        Assert.Null(result.Attempt);
        Assert.Null(result.RetryAfter);
        var unknown = fixture.Select(model: new("unknown", "version"));
        Assert.Null(unknown.Deployment);
        Assert.Null(unknown.RetryAfter);
    }

    [Fact]
    public void HalfOpenProbeCanRecoverAnOpenDeploymentAndAccount()
    {
        var fixture = new Fixture(Source("only"));
        fixture.Trip("only");
        Assert.Null(fixture.Select().Deployment);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        var result = fixture.Select();
        Assert.Equal("only", result.Deployment?.DeploymentName);
        Assert.NotNull(result.Attempt);
        Assert.Null(fixture.Select().Deployment);
        result.Attempt.Complete(HealthOutcome.Success);
        Assert.Equal(DeploymentHealth.Healthy, Assert.Single(fixture.Health.GetSnapshot()).State);
    }

    [Fact]
    public void FailedAcquisitionTriesAnotherDeploymentAndTerminatesWhenAllClaimsFail()
    {
        var fixture = new Fixture(Source("a"), Source("b"));
        var racing = new SnapshotHealth(fixture.Health.GetSnapshot(), fixture.Health) { RejectCount = 1 };
        var selector = new DeploymentSelector(racing, fixture.Random);
        var result = selector.Select(fixture.Table, RoutingPool.For(Model), "eu", new HashSet<string>());
        using var attempt = result.Attempt;
        Assert.Equal("b", result.Deployment?.DeploymentName);
        Assert.Equal(2, racing.Acquisitions);
        racing.RejectCount = int.MaxValue;
        racing.Acquisitions = 0;
        var unavailable = selector.Select(fixture.Table, RoutingPool.For(Model), "eu", new HashSet<string>());
        Assert.Null(unavailable.Deployment);
        Assert.Equal(2, racing.Acquisitions);
    }

    private static DiscoveredDeployment Source(string name, string sku = "Standard", decimal weight = 100) =>
        DiscoveryRefreshTests.Deployment(name, weight) with
        { AccountId = DiscoveryRefreshTests.Account.Id + "-" + name, AccountName = name, Sku = sku };

    private sealed class Fixture
    {
        public TestClock Clock { get; } = new();
        public HealthState Health { get; }
        public RoutingOverrides Overrides { get; } = new();
        public FixedRandom Random { get; } = new();
        public RoutingTable Table { get; private set; } = null!;
        private readonly DiscoveredDeployment[] deployments;

        public Fixture(params DiscoveredDeployment[] deployments)
        {
            this.deployments = deployments;
            Health = new(Clock);
            Refresh();
        }

        public void Refresh()
        {
            Table = new RoutingTableBuilder().Build(deployments,
                new(new Dictionary<string, string> { ["westeurope"] = "Europe", ["eastus"] = "United States" }), Overrides);
            Health.Reconcile(Table, Overrides.ModelHealth);
        }

        public string Id(string name) => Table.Deployments.Single(deployment => deployment.DeploymentName == name).Id;
        public SelectionResult Select(string zone = "eu", string[]? tried = null, ModelKey? model = null, PrefixAffinity? affinity = null) =>
            new DeploymentSelector(Health, Random, Options.Create(new RequestPipelineOptions { PrefixAffinity = new() { Mode = "enabled" } }))
                .Select(Table, RoutingPool.For(model ?? Model), zone,
                (tried ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase), affinity);
        public void Finish(string name, HealthOutcome outcome, string? retryAfter = null) =>
            Health.TryAcquire(Id(name))!.Complete(outcome, retryAfter: retryAfter);
        public void Trip(string name)
        {
            for (var i = 0; i < 3; i++)
                Finish(name, HealthOutcome.Failure);
        }
        public void Sample(string name, double seconds)
        {
            for (var i = 0; i < 20; i++)
                Health.TryAcquire(Id(name))!.Complete(HealthOutcome.Success, ttfb: TimeSpan.FromSeconds(seconds));
        }
    }

    private sealed class FixedRandom : ISelectionRandom
    {
        public double Draw { get; set; }
        public int Draws { get; private set; }
        public double NextDouble()
        {
            Draws++;
            return Draw;
        }
    }

    private sealed class SnapshotHealth(IReadOnlyList<DeploymentHealthSnapshot> snapshots, IHealthState inner) : IHealthState
    {
        public int RejectCount { get; set; }
        public int Acquisitions { get; set; }
        public void Reconcile(RoutingTable table, IReadOnlyDictionary<string, ModelHealthOverride> modelOverrides) =>
            throw new NotSupportedException();
        public int Snapshots { get; private set; }
        public List<(string Id, int? Limit)> Claims { get; } = [];
        public IReadOnlyList<DeploymentHealthSnapshot> GetSnapshot()
        {
            Snapshots++;
            return snapshots;
        }
        public HealthAttempt? TryAcquire(string deploymentId, int? healthyInFlightLimit = null)
        {
            Claims.Add((deploymentId, healthyInFlightLimit));
            return ++Acquisitions <= RejectCount ? null : inner.TryAcquire(deploymentId, healthyInFlightLimit);
        }
    }
}
