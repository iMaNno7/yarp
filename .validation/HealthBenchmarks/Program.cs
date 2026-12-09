using System.Net;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;

namespace Yarp.ReverseProxy.Benchmarks;

internal static class Program
{
    public static void Main(string[] args) => BenchmarkSwitcher.FromAssembly(typeof(HealthBenchmarks).Assembly).Run(args);
}

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class HealthBenchmarks
{
    private const int BurstSize = 8;
    private const int TransitionBatchSize = 100;
    private static readonly TimeSpan ReactivationPeriod = TimeSpan.FromMinutes(1);
    private IHost _host = null!;
    private TestServer _server = null!;
    private HttpClient _client = null!;
    private DestinationHealthUpdater _updater = null!;
    private DestinationHealthUpdater _expirationUpdater = null!;
    private ManualTimeProvider _manualTimeProvider = null!;
    private ClusterState _cluster = null!;
    private DestinationState _sameStateDestination = null!;
    private DestinationState[] _transitionDestinations = null!;
    private DestinationState _expirationDestination = null!;
    private DestinationState _disposeDestination = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        var routes = new List<RouteConfig>
        {
            new() { RouteId = "single", ClusterId = "single", Match = new RouteMatch { Path = "/single/{**catchall}" } },
        };
        var clusters = new List<ClusterConfig> { CreateProxyCluster("single", 1) };
        for (var i = 0; i < BurstSize; i++)
        {
            routes.Add(new RouteConfig { RouteId = $"multi{i}", ClusterId = $"multi{i}", Match = new RouteMatch { Path = $"/multi/{i}/{{**catchall}}" } });
            clusters.Add(CreateProxyCluster($"multi{i}", 1));
        }
        _host = await new HostBuilder()
            .ConfigureWebHost(webHost => webHost
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddReverseProxy().LoadFromMemory(routes, clusters);
                    services.AddSingleton<IForwarderHttpClientFactory, SuccessfulForwarderHttpClientFactory>();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapReverseProxy());
                }))
            .StartAsync();
        _server = _host.GetTestServer();
        _client = _server.CreateClient();

        await SendRequestAsync("/single/probe");
        for (var i = 0; i < BurstSize * 2; i++)
        {
            await SendRequestAsync($"/multi/{i % BurstSize}/probe");
        }

        _cluster = new ClusterState("direct");
        _sameStateDestination = CreateDestination("same-state");
        _transitionDestinations = Enumerable.Range(0, TransitionBatchSize).Select(i => CreateDestination($"transition{i}")).ToArray();
        _expirationDestination = CreateDestination("expiration");
        _disposeDestination = CreateDestination("dispose");
        _updater = new DestinationHealthUpdater(TimeProvider.System, new NoOpClusterDestinationsUpdater(), NullLogger<DestinationHealthUpdater>.Instance);

        _manualTimeProvider = new ManualTimeProvider();
        _expirationUpdater = new DestinationHealthUpdater(_manualTimeProvider, new NoOpClusterDestinationsUpdater(), NullLogger<DestinationHealthUpdater>.Instance);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _updater.Dispose();
        _expirationUpdater.Dispose();
        _client.Dispose();
        _host.Dispose();
    }

    [Benchmark]
    public Task HealthyProxyRequest() => SendRequestAsync("/single/probe");

    [Benchmark]
    public Task ConcurrentSameDestination()
        => Task.WhenAll(Enumerable.Range(0, BurstSize).Select(_ => SendRequestAsync("/single/probe")));

    [Benchmark]
    public Task ConcurrentDifferentDestinations()
        => Task.WhenAll(Enumerable.Range(0, BurstSize).Select(i => SendRequestAsync($"/multi/{i}/probe")));

    [Benchmark]
    public Task SameHealthStateUpdaterCall()
        => _updater.SetPassiveAsync(_cluster, _sameStateDestination, DestinationHealth.Healthy, ReactivationPeriod);

    [Benchmark(OperationsPerInvoke = TransitionBatchSize)]
    public async Task UnhealthyToHealthySchedulerCycle()
    {
        using var updater = new DestinationHealthUpdater(TimeProvider.System, new NoOpClusterDestinationsUpdater(), NullLogger<DestinationHealthUpdater>.Instance);
        foreach (var destination in _transitionDestinations)
        {
            await updater.SetPassiveAsync(_cluster, destination, DestinationHealth.Unhealthy, ReactivationPeriod);
            await updater.SetPassiveAsync(_cluster, destination, DestinationHealth.Healthy, ReactivationPeriod);
        }
    }

    [Benchmark]
    public async Task TimerScheduleExpirationAndDisposal()
    {
        await _expirationUpdater.SetPassiveAsync(_cluster, _expirationDestination, DestinationHealth.Unhealthy, ReactivationPeriod);
        _manualTimeProvider.FireLatestTimer();
    }

    [Benchmark]
    public async Task TimerScheduleAndUpdaterDisposal()
    {
        _disposeDestination.Health.Passive = DestinationHealth.Healthy;
        using var updater = new DestinationHealthUpdater(TimeProvider.System, new NoOpClusterDestinationsUpdater(), NullLogger<DestinationHealthUpdater>.Instance);
        await updater.SetPassiveAsync(_cluster, _disposeDestination, DestinationHealth.Unhealthy, ReactivationPeriod);
    }

    private static DestinationState CreateDestination(string id)
    {
        var destination = new DestinationState(id);
        destination.Health.Passive = DestinationHealth.Healthy;
        return destination;
    }

    private async Task SendRequestAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"Expected 200, got {(int)response.StatusCode}.");
        }
    }

    private static ClusterConfig CreateProxyCluster(string id, int destinationCount)
    {
        var destinations = new Dictionary<string, DestinationConfig>();
        for (var i = 0; i < destinationCount; i++)
        {
            destinations[$"d{i}"] = new DestinationConfig { Address = $"http://destination{i}/" };
        }

        return new ClusterConfig
        {
            ClusterId = id,
            Destinations = destinations,
            HealthCheck = new HealthCheckConfig { Passive = new PassiveHealthCheckConfig { Enabled = true } },
        };
    }

    private sealed class SuccessfulForwarderHttpClientFactory : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context)
            => new(new SuccessfulHandler());

        private sealed class SuccessfulHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) });
        }
    }

    private sealed class NoOpClusterDestinationsUpdater : IClusterDestinationsUpdater
    {
        public void UpdateAvailableDestinations(ClusterState cluster) { }

        public void UpdateAllDestinations(ClusterState cluster) { }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private ManualTimer? _latestTimer;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            _latestTimer = timer;
            return timer;
        }

        public void FireLatestTimer() => _latestTimer!.Fire();

        private sealed class ManualTimer : ITimer
        {
            private readonly TimerCallback _callback;
            private readonly object? _state;

            public ManualTimer(TimerCallback callback, object? state)
            {
                _callback = callback;
                _state = state;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Fire() => _callback(_state);

            public void Dispose() { }

            public ValueTask DisposeAsync() => default;
        }
    }
}
