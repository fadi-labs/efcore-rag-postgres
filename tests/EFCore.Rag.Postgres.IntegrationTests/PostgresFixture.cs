using System.Runtime.CompilerServices;

using Npgsql;

namespace EFCore.Rag.Postgres.IntegrationTests;

// Uses the servers in compose.yaml. Each framework has one database per server, with one schema per test. A test that
// scaffolds or applies migrations gets the temporary database instead, which is empty and has no extension.
// The schemas stay after the run. The next run on the same framework replaces them on each server that its tests use.
public sealed class PostgresFixture : IAsyncLifetime
{
    public const int Current = 54320;
    public const int Minimum = 54321;
    public const int TooOld = 54322;

    // PostgreSQL cuts longer names.
    private const int MaxNameLength = 63;

    // Runs on two frameworks can overlap, so each has its own databases.
    private static readonly string Database = $"rag_tests_net{Environment.Version.Major}";
    private static readonly string TemporaryDatabase = $"{Database}_temp";

    private static readonly int[] Ports = [Current, Minimum, TooOld];

    private readonly HashSet<int> _created = [];
    private readonly HashSet<string> _schemas = [];

    public async Task InitializeAsync()
    {
        foreach (var port in Ports)
        {
            try
            {
                // Left over if an earlier run was stopped.
                await DropAsync(port, TemporaryDatabase);
            }
            catch (NpgsqlException e)
            {
                throw new InvalidOperationException(
                    $"Cannot use the test database server on port {port}. Start it with: docker compose up -d --wait", e);
            }
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var port in Ports)
        {
            await DropAsync(port, TemporaryDatabase);
        }
    }

    // A new schema for one test, as the first one in the search path. The extension stays in public.
    public async Task<string> CreateSchemaAsync(int port = Current, [CallerMemberName] string test = "")
    {
        // The first schema of a run on a server replaces the results of the previous run.
        if (!_created.Contains(port))
        {
            await DropAsync(port, Database);
            await Sql.ExecuteAsync(Server(port), $"CREATE DATABASE \"{Database}\"");
            await Sql.ExecuteAsync(Server(port, Database), "CREATE EXTENSION vector WITH SCHEMA public");
            _created.Add(port);
        }

        var schema = UniqueName(SchemaName(test));
        await Sql.ExecuteAsync(Server(port, Database), $"CREATE SCHEMA {schema}");
        return Server(port, Database, $"{schema},public");
    }

    // Replaces the temporary database of the previous test.
    public async Task<string> CreateTemporaryDatabaseAsync(int port = Current)
    {
        await DropAsync(port, TemporaryDatabase);
        await Sql.ExecuteAsync(Server(port), $"CREATE DATABASE \"{TemporaryDatabase}\"");
        return Server(port, TemporaryDatabase);
    }

    private static Task DropAsync(int port, string database)
        => Sql.ExecuteAsync(Server(port), $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");

    // Only characters that need no quotes in SQL or in the search path.
    private static string SchemaName(string test)
        => string.Concat(test.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));

    // A theory calls this once per case, so later cases get a number: name, name_2, name_3.
    private string UniqueName(string name)
    {
        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? "" : $"_{number}";
            var candidate = name[..Math.Min(name.Length, MaxNameLength - suffix.Length)] + suffix;
            if (_schemas.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Server(int port, string database = "postgres", string? searchPath = null)
        => new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Username = "postgres",
            Password = "postgres",
            Database = database,
            SearchPath = searchPath,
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
            "SELECT tablename FROM pg_tables WHERE schemaname = current_schema() ORDER BY tablename COLLATE \"C\"");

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
        => QueryAsync(
            connectionString,
            $"SELECT indexdef FROM pg_indexes WHERE schemaname = current_schema() AND tablename = '{table}'");
}