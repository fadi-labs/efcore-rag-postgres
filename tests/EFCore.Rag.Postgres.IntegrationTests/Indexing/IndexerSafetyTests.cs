using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;

using Npgsql;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class IndexerSafetyTests(PostgresFixture postgres)
{
    private const string Chunks = """SELECT "SourceKey", "Position", "Text" FROM "NoteRagChunks" ORDER BY 1, 2""";
    private const string State = """SELECT "SourceKey", "ContentHash" FROM "NoteRagState" ORDER BY 1""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_save_keeps_the_old_chunks(bool retryOnFailure)
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var host = IndexHost.Create(
            database,
            new FakeEmbeddingGenerator(),
            new IndexSettings(ChunkSize: 8, ChunkOverlap: 0),
            retryOnFailure: retryOnFailure);
        await host.CreateTablesAsync();
        await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "Old boots." });
        await host.IndexAsync();
        var chunks = await Sql.QueryAsync(database, Chunks);
        var state = await Sql.QueryAsync(database, State);

        // The second chunk of the new text cannot be inserted, after the old chunk was already deleted.
        await FailInsertsAsync(database, """NEW."Position" = 1""", "check_violation");
        await Sql.ExecuteAsync(
            database,
            """UPDATE "Notes" SET "Text" = 'The new boots are very warm. They are also completely waterproof.'""");

        await Assert.ThrowsAsync<PostgresException>(() => host.IndexAsync());

        Assert.Equal(["1|0|Old boots."], chunks);
        Assert.Equal(chunks, await Sql.QueryAsync(database, Chunks));
        Assert.Equal(state, await Sql.QueryAsync(database, State));
    }

    [Fact]
    public async Task A_transient_error_is_retried_by_the_execution_strategy()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var host = IndexHost.Create(database, new FakeEmbeddingGenerator(), retryOnFailure: true);
        await host.CreateTablesAsync();
        await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });
        // A sequence does not roll back, so only the first attempt fails.
        await Sql.ExecuteAsync(database, "CREATE SEQUENCE attempts");
        await FailInsertsAsync(database, "nextval('attempts') = 1", "serialization_failure");

        var result = await host.IndexAsync();

        Assert.Equal(1, result.Indexed);
        Assert.Equal(["1|0|boots"], await Sql.QueryAsync(database, Chunks));
        Assert.Equal(["2"], await Sql.QueryAsync(database, "SELECT last_value FROM attempts"));
    }

    [Fact]
    public async Task Text_that_changes_during_embedding_is_not_marked_as_current()
    {
        var database = await postgres.CreateDatabaseAsync();
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(database, generator);
        await host.CreateTablesAsync();
        await host.AddAsync(
            new Note { Id = 1, TenantId = 1, Text = "boots" },
            new Note { Id = 2, TenantId = 1, Text = "tent" });
        await host.IndexAsync();
        var state = await Sql.QueryAsync(database, State);
        await Sql.ExecuteAsync(database, """UPDATE "Notes" SET "Text" = 'stove' WHERE "Id" = 1""");
        generator.OnDocuments =
            _ => Sql.ExecuteAsync(database, """UPDATE "Notes" SET "Text" = 'lamp' WHERE "Id" = 1""");

        var result = await host.IndexAsync();

        Assert.Equal((0, 1, 1), (result.Indexed, result.Unchanged, result.Skipped));
        Assert.Equal(["1|0|boots", "2|0|tent"], await Sql.QueryAsync(database, Chunks));
        Assert.Equal(state, await Sql.QueryAsync(database, State));

        generator.OnDocuments = null;
        var next = await host.IndexAsync();

        Assert.Equal((1, 1, 0), (next.Indexed, next.Unchanged, next.Skipped));
        Assert.Equal(["1|0|lamp", "2|0|tent"], await Sql.QueryAsync(database, Chunks));
    }

    [Fact]
    public async Task A_new_row_that_changes_during_embedding_gets_no_state()
    {
        var database = await postgres.CreateDatabaseAsync();
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(database, generator);
        await host.CreateTablesAsync();
        await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });
        generator.OnDocuments = _ => Sql.ExecuteAsync(database, """UPDATE "Notes" SET "Text" = 'lamp'""");

        var result = await host.IndexAsync();

        Assert.Equal((0, 0, 1), (result.Indexed, result.Unchanged, result.Skipped));
        Assert.Empty(await Sql.QueryAsync(database, Chunks));
        Assert.Empty(await Sql.QueryAsync(database, State));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_deleted_during_embedding_is_skipped(bool hadState)
    {
        var database = await postgres.CreateDatabaseAsync();
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(database, generator);
        await host.CreateTablesAsync();
        await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });
        if (hadState)
        {
            await host.IndexAsync();
            await Sql.ExecuteAsync(database, """UPDATE "Notes" SET "Text" = 'tent'""");
        }

        generator.OnDocuments = _ => Sql.ExecuteAsync(database, """DELETE FROM "Notes" """);

        var result = await host.IndexAsync();

        Assert.Equal((0, 0, 1), (result.Indexed, result.Unchanged, result.Skipped));
        Assert.Empty(await Sql.QueryAsync(database, Chunks));
        Assert.Empty(await Sql.QueryAsync(database, State));
    }

    // The save holds the state row and then writes chunks, whose foreign key needs the source row. A delete takes
    // the source row and then the state row. Without the lock that the save takes on the source row first, the two
    // wait for each other, and PostgreSQL aborts one of them.
    [Fact]
    public async Task A_delete_during_the_save_of_an_indexed_row_waits_for_it()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var host = IndexHost.Create(database, new FakeEmbeddingGenerator());
        await host.CreateTablesAsync();
        await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });
        await host.IndexAsync();
        await Sql.ExecuteAsync(database, """UPDATE "Notes" SET "Text" = 'tent'""");
        // Stops the save right after it updated the state row, for as long as the test holds the advisory lock.
        await Sql.ExecuteAsync(
            database,
            """
            CREATE FUNCTION pause_save() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(1);
                RETURN NEW;
            END
            $$;
            CREATE TRIGGER pause_save AFTER UPDATE ON "NoteRagState" FOR EACH ROW EXECUTE FUNCTION pause_save();
            """);
        await using var gate = new NpgsqlConnection(database);
        await gate.OpenAsync();
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(1)", gate))
        {
            await take.ExecuteNonQueryAsync();
        }

        var save = host.IndexAsync();
        await WaitUntilBlockedAsync(database, "INSERT INTO", save);
        var delete = Sql.ExecuteAsync(database, """DELETE FROM "Notes" """);
        await WaitUntilBlockedAsync(database, "DELETE FROM", delete);
        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(1)", gate))
        {
            await release.ExecuteNonQueryAsync();
        }

        await delete;
        var result = await save;

        Assert.Equal((1, 0, 0), (result.Indexed, result.Unchanged, result.Skipped));
        Assert.Empty(await Sql.QueryAsync(database, Chunks));
        Assert.Empty(await Sql.QueryAsync(database, State));
    }

    // Returns when PostgreSQL reports the statement as waiting for a lock.
    private static async Task WaitUntilBlockedAsync(string database, string statement, Task running)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var blocked =
            $"SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() "
            + $"AND wait_event_type = 'Lock' AND starts_with(query, '{statement}')";
        while ((await Sql.QueryAsync(database, blocked))[0] == "0")
        {
            Assert.False(running.IsCompleted, $"{statement} finished without waiting for a lock.");
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    [Fact]
    public async Task A_vector_of_the_wrong_size_during_indexing_writes_nothing()
    {
        var database = await postgres.CreateDatabaseAsync();
        var generator = new FakeEmbeddingGenerator { DocumentDimensions = 4 };
        await using var host = IndexHost.Create(database, generator);
        await host.CreateTablesAsync();
        await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "secret boots" });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.IndexAsync());

        Assert.Contains("4 dimensions", error.Message);
        Assert.Contains("Dimensions(3)", error.Message);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Empty(await Sql.QueryAsync(database, State));
    }

    private static Task FailInsertsAsync(string database, string condition, string errorCode)
        => Sql.ExecuteAsync(
            database,
            $$"""
            CREATE FUNCTION fail_insert() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF {{condition}} THEN
                    RAISE EXCEPTION USING ERRCODE = '{{errorCode}}';
                END IF;
                RETURN NEW;
            END
            $$;
            CREATE TRIGGER fail_insert BEFORE INSERT ON "NoteRagChunks" FOR EACH ROW EXECUTE FUNCTION fail_insert();
            """);
}