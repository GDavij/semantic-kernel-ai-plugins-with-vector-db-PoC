using Core.Rag.Domain;
using DotNet.Testcontainers.Builders;
using Infra.Stores;
using Npgsql;
using Pgvector.Npgsql;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Qdrant;
using Testcontainers.Redis;
using Testcontainers.Weaviate;

namespace Infra.Stores.IntegrationTests;


/// <summary>
/// Rootless container engines accept TCP connections on the published port before the service is listening,
/// and not every engine supports container exec, which the stock readiness checks rely on.
/// Each fixture therefore waits on the published port and then polls a real client call.
/// </summary>
internal static class Readiness
{
    public static async Task UntilAsync(Func<Task> probe, int seconds = 120)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            try
            {
                await probe();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(1000);
            }
        }
    }
}

// Images are pinned by tag here and in the benchmark compose, not by digest (see docs/benchmark/redis-licensing.md).
public sealed class PgVectorFixture : IAsyncLifetime, IStoreFixture
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:pg17")
        // The initdb phase starts a temporary server on a unix socket only; the final server opens TCP.
        // Waiting for the external TCP port avoids relying on container exec, which not every engine supports.
        .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(5432))
        .Build();
    private NpgsqlDataSource? _source;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        var builder = new NpgsqlDataSourceBuilder(_container.GetConnectionString());
        builder.UseVector();
        _source = builder.Build();
        await Readiness.UntilAsync(async () =>
        {
            await using var command = _source.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync();
        });
    }

    public async Task DisposeAsync()
    {
        if (_source is not null)
        {
            await _source.DisposeAsync();
        }

        await _container.DisposeAsync();
    }

    public async Task<IKnowledgeStore> CreateStoreAsync()
    {
        var store = new PgVectorKnowledgeStore(_source!);
        await store.InitializeAsync(CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-0", CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-1", CancellationToken.None);
        return store;
    }
}

public sealed class QdrantFixture : IAsyncLifetime, IStoreFixture
{
    private readonly QdrantContainer _container = new QdrantBuilder("qdrant/qdrant:v1.15.0").Build();
    private readonly HttpClient _http = new();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _http.BaseAddress = new Uri(_container.GetHttpConnectionString());
        await Readiness.UntilAsync(async () => (await _http.GetAsync("readyz")).EnsureSuccessStatusCode());
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _container.DisposeAsync();
    }

    public async Task<IKnowledgeStore> CreateStoreAsync()
    {
        var store = new QdrantKnowledgeStore(_http);
        await store.InitializeAsync(CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-0", CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-1", CancellationToken.None);
        return store;
    }
}

public sealed class WeaviateFixture : IAsyncLifetime, IStoreFixture
{
    private readonly WeaviateContainer _container = new WeaviateBuilder("semitechnologies/weaviate:1.31.1")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(8080))
        .Build();
    private readonly HttpClient _http = new();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _http.BaseAddress = new Uri(_container.GetBaseAddress());
        await Readiness.UntilAsync(async () => (await _http.GetAsync("v1/.well-known/ready")).EnsureSuccessStatusCode());
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _container.DisposeAsync();
    }

    public async Task<IKnowledgeStore> CreateStoreAsync()
    {
        var store = new WeaviateKnowledgeStore(_http);
        await store.InitializeAsync(CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-0", CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-1", CancellationToken.None);
        return store;
    }
}

/// <summary>Redis 8 official image: the Query Engine (vector search) is part of core, replacing redis-stack-server.</summary>
public sealed class RedisFixture : IAsyncLifetime, IStoreFixture
{
    private readonly RedisContainer _container = new RedisBuilder("redis:8.8.5@sha256:fa50141efeffa53830c4fa892dbc1569c1eab16810b1787b736daf7f65238440")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(6379))
        .Build();
    private ConnectionMultiplexer? _mux;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        var options = ConfigurationOptions.Parse(_container.GetConnectionString());
        options.Protocol = RedisProtocol.Resp2; // FT.SEARCH reply shape is array-based in RESP2
        options.AbortOnConnectFail = false;
        _mux = await ConnectionMultiplexer.ConnectAsync(options);
        await Readiness.UntilAsync(async () => await _mux.GetDatabase().PingAsync());
    }

    public async Task DisposeAsync()
    {
        if (_mux is not null)
        {
            await _mux.DisposeAsync();
        }

        await _container.DisposeAsync();
    }

    public async Task<IKnowledgeStore> CreateStoreAsync()
    {
        var store = new RedisKnowledgeStore(_mux!);
        await store.InitializeAsync(CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-0", CancellationToken.None);
        await store.DeleteByTenantAsync("tenant-1", CancellationToken.None);
        return store;
    }
}

[Trait("Category", "Integration")]
public sealed class PgVectorStoreTests(PgVectorFixture fixture) : StoreContractTests(fixture), IClassFixture<PgVectorFixture>;

[Trait("Category", "Integration")]
public sealed class QdrantStoreTests(QdrantFixture fixture) : StoreContractTests(fixture), IClassFixture<QdrantFixture>;

[Trait("Category", "Integration")]
public sealed class WeaviateStoreTests(WeaviateFixture fixture) : StoreContractTests(fixture), IClassFixture<WeaviateFixture>;

[Trait("Category", "Integration")]
public sealed class RedisStoreTests(RedisFixture fixture) : StoreContractTests(fixture), IClassFixture<RedisFixture>;
