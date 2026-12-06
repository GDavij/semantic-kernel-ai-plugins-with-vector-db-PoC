using Npgsql;
using Testcontainers.PostgreSql;

namespace Infra.Canonical.PostgreSql.Tests;

/// <summary>
/// Real PostgreSQL. Uses <c>CANONICAL_TEST_ADMIN_CONNECTION</c> when set (an existing server, a scratch database is created);
/// otherwise starts a Testcontainers instance. The code under test connects as a non-superuser role so RLS applies.
/// </summary>
public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private const string AppLogin = "rag_app_login";
    private const string AppPassword = "app-local-only";

    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _admin;

    public NpgsqlDataSource AppDataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("CANONICAL_TEST_ADMIN_CONNECTION");
        string adminConnection;
        if (external is null)
        {
            _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await _container.StartAsync();
            adminConnection = _container.GetConnectionString();
        }
        else
        {
            adminConnection = external;
        }

        var database = $"canonical_{Guid.NewGuid():N}";
        await using (var server = NpgsqlDataSource.Create(adminConnection))
        {
            await Exec(server, $"CREATE DATABASE {database}");
        }

        var builder = new NpgsqlConnectionStringBuilder(adminConnection) { Database = database };
        _admin = NpgsqlDataSource.Create(builder.ConnectionString);
        await Exec(_admin, CanonicalSchema.Sql);
        await Exec(_admin, $"""
            DO $$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{AppLogin}') THEN
                    CREATE ROLE {AppLogin} LOGIN PASSWORD '{AppPassword}' NOSUPERUSER NOBYPASSRLS;
                END IF;
            END $$;
            GRANT {CanonicalSchema.AppRole} TO {AppLogin};
            """);

        var appBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString) { Username = AppLogin, Password = AppPassword };
        AppDataSource = NpgsqlDataSource.Create(appBuilder.ConnectionString);
    }

    public async Task DisposeAsync()
    {
        if (AppDataSource is not null)
        {
            await AppDataSource.DisposeAsync();
        }

        if (_admin is not null)
        {
            await _admin.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private static async Task Exec(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
