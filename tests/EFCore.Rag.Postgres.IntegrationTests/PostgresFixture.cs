using System.Runtime.CompilerServices;

using Npgsql;

namespace EFCore.Rag.Postgres.IntegrationTests;

// Uses the servers in compose.yaml. Each test gets its own empty database, named after the framework and the test.
// The databases stay after the run, and the next run on the same framework replaces them.
public sealed class PostgresFixture : IAsyncLifetime
{
    public const int Current = 54320;
    public const int Minimum = 54321;
    public const int TooOld = 54322;

    // PostgreSQL cuts longer names.
    private const int MaxNameLength = 63;

    private static readonly string Prefix = $"net{Environment.Version.Major}_";

    private readonly HashSet<string> _names = [];

    public async Task InitializeAsync()
    {
        foreach (var port in new[] { Current, Minimum, TooOld })
        {
            List<string> old;
            try
            {
                old = await Sql.QueryAsync(
                    Server(port), $"SELECT datname FROM pg_database WHERE starts_with(datname, '{Prefix}')");
            }
            catch (NpgsqlException e)
            {
                throw new InvalidOperationException(
                    $"Cannot use the test database server on port {port}. Start it with: docker compose up -d --wait", e);
            }

            foreach (var name in old)
            {
                await Sql.ExecuteAsync(Server(port), $"DROP DATABASE \"{name}\" WITH (FORCE)");
            }
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public async Task<string> CreateDatabaseAsync(int port = Current, [CallerMemberName] string test = "")
    {
        var name = UniqueName(Prefix + test.ToLowerInvariant());
        await Sql.ExecuteAsync(Server(port), $"CREATE DATABASE \"{name}\"");
        return Server(port, name);
    }

    // A theory calls this once per case, so later cases get a number: name, name_2, name_3.
    private string UniqueName(string name)
    {
        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? "" : $"_{number}";
            var candidate = name[..Math.Min(name.Length, MaxNameLength - suffix.Length)] + suffix;
            if (_names.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Server(int port, string database = "postgres")
        => new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Username = "postgres",
            Password = "postgres",
            Database = database,
            Pooling = false,
        }.ConnectionString;
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

internal static class Sql
{
    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    // Returns each row as its values joined with '|'.
    public static async Task<List<string>> QueryAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();

        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join('|', values));
        }

        return rows;
    }

    public static Task<List<string>> TablesAsync(string connectionString)
        => QueryAsync(
            connectionString,
            "SELECT tablename FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename COLLATE \"C\"");

    public static Task<List<string>> ColumnsAsync(string connectionString, string table)
        => QueryAsync(
            connectionString,
            $"""
            SELECT attname || ' ' || format_type(atttypid, atttypmod) || CASE WHEN attnotnull THEN ' not null' ELSE ' null' END
            FROM pg_attribute
            WHERE attrelid = '"{table}"'::regclass AND attnum > 0 AND NOT attisdropped
            ORDER BY attname COLLATE "C"
            """);

    public static Task<List<string>> IndexesAsync(string connectionString, string table)
        => QueryAsync(connectionString, $"SELECT indexdef FROM pg_indexes WHERE tablename = '{table}'");
}