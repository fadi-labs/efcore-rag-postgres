using System.Data.Common;

using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore.Diagnostics;

using Npgsql;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class SearchPlanTests(PostgresFixture postgres)
{
    private const string Question = "question";
    private const int Rows = 10_000;
    private const int Count = 10;

    // pgvector 0.8.0 on the minimum server does not scan iteratively by default.
    [Theory]
    [InlineData(PostgresFixture.Current, 3, "vector")]
    [InlineData(PostgresFixture.Minimum, 3, "vector")]
    [InlineData(PostgresFixture.Current, 2001, "halfvec")]
    [InlineData(PostgresFixture.Minimum, 2001, "halfvec")]
    public async Task A_selective_filter_still_gives_the_full_count_through_the_HNSW_index(
        int port,
        int dimensions,
        string type)
    {
        var database = await postgres.CreateSchemaAsync(port, $"plan_{type}_{port}");
        var generator = new FakeEmbeddingGenerator(dimensions);
        generator.Known[Question] = [1];
        var explain = new ExplainSearch();
        await using var host = IndexHost.Create(
            database, generator, new IndexSettings(dimensions), interceptor: explain);
        await host.CreateTablesAsync();
        await FillAsync(database, dimensions, type);

        var hits = await host.SearchAsync(Question, new RagSearchOptions<Note> { Count = Count });

        Assert.Equal(Count, hits.Count);
        Assert.All(hits, hit => Assert.True((int)hit.SourceKey > Rows * 4 / 5));
        Assert.Contains(explain.Plan, line => line.Contains("Index Scan using \"IX_NoteRagChunks_Embedding\""));
        // Without iterative scans, the same query on the same data gives too few rows.
        Assert.True(await explain.CountWithoutIterativeScanAsync(database) < Count);
    }

    // Fills the tables of an IndexContext so that a search as tenant 1 is selective.
    internal static async Task FillAsync(string database, int dimensions, string type)
    {
        // The 8,000 rows closest to the question belong to tenant 2, so tenant 1 sees only 20% of the table and none
        // of its rows are among the first ones that the index returns. The points are spread over a disc, in order of
        // their distance to the question, because points on one line give a poorly connected HNSW graph. A filter
        // that keeps far fewer rows makes PostgreSQL sort the rows of the tenant instead at 2,001 dimensions.
        // Building the index takes longer than the default command timeout of 30 seconds.
        await Sql.ExecuteAsync(database + ";Command Timeout=300", $"""
            INSERT INTO "Notes" ("Id", "TenantId", "Text", "Deleted")
            SELECT i, CASE WHEN i <= {Rows * 4 / 5} THEN 2 ELSE 1 END, 'row ' || i, false
            FROM generate_series(1, {Rows}) AS i;
            INSERT INTO "NoteRagChunks" ("SourceKey", "Model", "Position", "Text", "Embedding")
            SELECT i, 'fake-model', 0, 'row ' || i,
                (ARRAY[1, 2.0 * i / {Rows} * cos(2.4 * i), 2.0 * i / {Rows} * sin(2.4 * i)]::real[]
                    || array_fill(0::real, ARRAY[{dimensions - 3}]))::{type}({dimensions})
            FROM generate_series(1, {Rows}) AS i;
            ANALYZE "Notes", "NoteRagChunks";
            """);
    }

    // Explains the search command in its own transaction, so with the settings that it runs with.
    private sealed class ExplainSearch : DbCommandInterceptor
    {
        private string _sql = "";
        private NpgsqlParameter[] _parameters = [];

        public List<string> Plan { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("<=>"))
            {
                _sql = command.CommandText;
                _parameters = Clone(command.Parameters.Cast<NpgsqlParameter>());

                await using var explain = new NpgsqlCommand(
                    "EXPLAIN " + _sql, (NpgsqlConnection)command.Connection!, (NpgsqlTransaction?)command.Transaction);
                explain.Parameters.AddRange(Clone(_parameters));
                await using var reader = await explain.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    Plan.Add(reader.GetString(0));
                }
            }

            return result;
        }

        public async Task<int> CountWithoutIterativeScanAsync(string database)
        {
            var builder = new NpgsqlDataSourceBuilder(database);
            builder.UseVector();
            await using var dataSource = builder.Build();
            await using var connection = await dataSource.OpenConnectionAsync();
            await using (var set = new NpgsqlCommand("SET hnsw.iterative_scan = off", connection))
            {
                await set.ExecuteNonQueryAsync();
            }

            await using var command = new NpgsqlCommand(_sql, connection);
            command.Parameters.AddRange(Clone(_parameters));
            await using var reader = await command.ExecuteReaderAsync();

            var rows = 0;
            while (await reader.ReadAsync())
            {
                rows++;
            }

            return rows;
        }

        private static NpgsqlParameter[] Clone(IEnumerable<NpgsqlParameter> parameters)
            => [.. parameters.Select(parameter => parameter.Clone())];
    }
}