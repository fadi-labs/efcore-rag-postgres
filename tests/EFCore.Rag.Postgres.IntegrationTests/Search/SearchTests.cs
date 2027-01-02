using System.Data.Common;
using System.Transactions;

using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class SearchTests(PostgresFixture postgres)
{
    private const string Question = "question";

    // The cosine similarity of these vectors to the question's [1, 0, 0] is 1, 1/sqrt(2), 0 and -1.
    private static FakeEmbeddingGenerator Generator(string? modelId = "fake-model")
    {
        var generator = new FakeEmbeddingGenerator(modelId: modelId);
        generator.Known[Question] = [1, 0, 0];
        generator.Known["exact"] = [1, 0, 0];
        generator.Known["near"] = [1, 1, 0];
        generator.Known["unrelated"] = [0, 1, 0];
        generator.Known["opposite"] = [-1, 0, 0];
        return generator;
    }

    private static Note Note(int id, string text) => new() { Id = id, TenantId = 1, Text = text };

    [Theory]
    [InlineData(3)]
    [InlineData(2001)]
    public async Task Hits_have_text_source_key_score_and_citation_details_best_first(int dimensions)
    {
        var generator = new FakeEmbeddingGenerator(dimensions);
        foreach (var (text, vector) in Generator().Known)
        {
            generator.Known[text] = vector;
        }

        await using var host = await IndexedAsync(
            await postgres.CreateDatabaseAsync(), generator, new IndexSettings(dimensions),
            Note(1, "unrelated"), Note(2, "exact"), Note(3, "opposite"), Note(4, "near"));

        var hits = await host.SearchAsync<Note>(Question);

        Assert.Equal(["exact", "near", "unrelated", "opposite"], hits.Select(h => h.Text));
        Assert.Equal([2, 4, 1, 3], hits.Select(h => Assert.IsType<int>(h.SourceKey)));
        double[] scores = [1, 1 / Math.Sqrt(2), 0, -1];
        Assert.All(hits.Zip(scores), pair => Assert.Equal(pair.Second, pair.First.Score, 0.001));
        Assert.All(hits, hit => Assert.Equal(("Note", "Text", 0), (hit.EntityName, hit.Column, hit.Position)));
    }

    [Fact]
    public async Task The_count_defaults_to_5_and_can_be_set()
    {
        await using var host = await IndexedAsync(
            await postgres.CreateDatabaseAsync(), Generator(), null,
            [.. Enumerable.Range(1, 60).Select(id => Note(id, $"row {id}"))]);

        Assert.Equal(5, (await host.SearchAsync<Note>(Question)).Count);
        Assert.Single(await host.SearchAsync(Question, new RagSearchOptions<Note> { Count = 1 }));
        // More than hnsw.ef_search, which is 40 by default.
        Assert.Equal(50, (await host.SearchAsync(Question, new RagSearchOptions<Note> { Count = 50 })).Count);
    }

    [Theory]
    [InlineData(0.5, "exact,near")]
    [InlineData(0.0, "exact,near,unrelated")]
    [InlineData(1.1, "")]
    public async Task Hits_below_the_minimum_score_are_left_out(double minimum, string expected)
    {
        await using var host = await IndexedAsync(
            await postgres.CreateDatabaseAsync(), Generator(), null,
            Note(1, "exact"), Note(2, "near"), Note(3, "unrelated"), Note(4, "opposite"));

        var hits = await host.SearchAsync(Question, new RagSearchOptions<Note> { MinimumScore = minimum });

        Assert.Equal(expected, string.Join(',', hits.Select(h => h.Text)));
    }

    [Fact]
    public async Task One_row_can_give_several_hits_with_their_positions()
    {
        await using var host = await IndexedAsync(
            await postgres.CreateDatabaseAsync(), Generator(), new IndexSettings(ChunkSize: 8, ChunkOverlap: 0),
            Note(7, "The tent keeps out heavy rain.\n\nPitch it on flat ground.\n\nDry it well before you pack it."));

        var hits = await host.SearchAsync(Question, new RagSearchOptions<Note> { Count = 20 });

        Assert.Equal(3, hits.Count);
        Assert.All(hits, hit => Assert.Equal(7, hit.SourceKey));
        Assert.Equal(
            ["The tent keeps out heavy rain.", "Pitch it on flat ground.", "Dry it well before you pack it."],
            hits.OrderBy(h => h.Position).Select(h => h.Text.Trim()));
        Assert.Equal([0, 1, 2], hits.Select(h => h.Position).Order());
    }

    [Fact]
    public async Task Every_kind_of_key_and_mapping_can_be_searched()
    {
        var page = Guid.NewGuid();
        await using var host = await IndexedAsync(
            await postgres.CreateDatabaseAsync(), Generator(), null,
            new Page { Id = page, Text = "exact" },
            new Code { Id = "A-1", Text = "exact" },
            new Ticket { Id = new TicketId(42), Text = "exact" },
            new Blob { Id = [1, 2], Text = "exact" },
            new Gadget { Id = 9, Text = "exact" });

        Assert.Equal(page, Assert.Single(await host.SearchAsync<Page>(Question)).SourceKey);
        Assert.Equal("A-1", Assert.Single(await host.SearchAsync<Code>(Question)).SourceKey);
        Assert.Equal(new TicketId(42), Assert.Single(await host.SearchAsync<Ticket>(Question)).SourceKey);
        Assert.Equal(new byte[] { 1, 2 }, Assert.Single(await host.SearchAsync<Blob>(Question)).SourceKey);
        var gadget = Assert.Single(await host.SearchAsync<Gadget>(Question));
        Assert.Equal((9, "Gadget"), ((int)gadget.SourceKey, gadget.EntityName));
    }

    [Fact]
    public async Task Chunks_of_another_model_are_never_compared()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var host = await IndexedAsync(database, Generator(), null, Note(1, "near"), Note(2, "unrelated"));
        // Closer to the question than every chunk of the current model.
        await Sql.ExecuteAsync(database, """
            INSERT INTO "NoteRagChunks" ("SourceKey", "Model", "Position", "Text", "Embedding")
            VALUES (2, 'other-model', 0, 'of another model', '[1,0,0]')
            """);

        var hits = await host.SearchAsync<Note>(Question);

        Assert.Equal(["near", "unrelated"], hits.Select(h => h.Text));
    }

    [Fact]
    public async Task After_a_model_change_rows_are_found_again_when_they_are_indexed_again()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var before = await IndexedAsync(database, Generator(), null, Note(1, "exact"));
        await using var after = IndexHost.Create(database, Generator("new-model"));

        Assert.Empty(await after.SearchAsync<Note>(Question));
        await after.IndexAsync();

        Assert.Single(await after.SearchAsync<Note>(Question));
    }

    [Fact]
    public async Task A_search_with_retries_on_repeats_after_a_transient_error()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var indexed = await IndexedAsync(database, Generator(), null, Note(1, "exact"));
        var failure = new FailFirstSearch();
        await using var host = IndexHost.Create(database, Generator(), retryOnFailure: true, interceptor: failure);

        Assert.Single(await host.SearchAsync<Note>(Question));

        Assert.Equal(2, failure.Searches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_search_leaves_the_setting_of_the_connection_as_it_was(bool retryOnFailure)
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var indexed = await IndexedAsync(database, Generator(), null, Note(1, "exact"));
        await using var host = IndexHost.Create(database, Generator(), retryOnFailure: retryOnFailure);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET hnsw.iterative_scan = relaxed_order");

        Assert.Single(await scope.ServiceProvider.GetRequiredService<IRagRetriever>().SearchAsync<Note>(Question));

        Assert.Equal("relaxed_order", await SettingAsync(context));
        Assert.Null(context.Database.CurrentTransaction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_search_in_the_callers_transaction_uses_it_and_restores_the_setting(bool retryOnFailure)
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var indexed = await IndexedAsync(database, Generator(), null, Note(1, "exact"), Note(2, "near"));
        await using var host = IndexHost.Create(database, Generator(), retryOnFailure: retryOnFailure);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();

        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            await context.Database.ExecuteSqlRawAsync("SET LOCAL hnsw.iterative_scan = relaxed_order");
            // Not committed, so only this transaction sees it.
            await context.Database.ExecuteSqlRawAsync("""DELETE FROM "Notes" WHERE "Id" = 1""");

            var hits = await retriever.SearchAsync<Note>(Question);

            Assert.Equal(["near"], hits.Select(h => h.Text));
            Assert.Same(transaction, context.Database.CurrentTransaction);
            Assert.Equal("relaxed_order", await SettingAsync(context));
            await transaction.RollbackAsync();
        });
    }

    [Fact]
    public async Task A_search_in_a_TransactionScope_uses_it_and_restores_the_setting()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var host = await IndexedAsync(database, Generator(), null, Note(1, "exact"));
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();

        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCAL hnsw.iterative_scan = relaxed_order");

        Assert.Single(await scope.ServiceProvider.GetRequiredService<IRagRetriever>().SearchAsync<Note>(Question));

        Assert.Equal("relaxed_order", await SettingAsync(context));
    }

    // The search fails before it reaches the server, so the caller's transaction stays usable.
    [Fact]
    public async Task A_failed_search_in_the_callers_transaction_restores_the_setting()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var indexed = await IndexedAsync(database, Generator(), null, Note(1, "exact"));
        await using var host = IndexHost.Create(database, Generator(), interceptor: new FailFirstSearch());
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCAL hnsw.iterative_scan = relaxed_order");

        await Assert.ThrowsAnyAsync<Exception>(() => retriever.SearchAsync<Note>(Question));

        Assert.Equal("relaxed_order", await SettingAsync(context));
    }

    private static async Task<string> SettingAsync(DbContext context)
        => (await context.Database
            .SqlQueryRaw<string>(
                "SELECT current_setting('hnsw.iterative_scan') AS \"Value\" FROM (SELECT '[1]'::vector) AS loaded")
            .ToListAsync())[0];

    private static async Task<ServiceProvider> IndexedAsync(
        string database,
        FakeEmbeddingGenerator generator,
        IndexSettings? settings,
        params object[] rows)
    {
        var host = IndexHost.Create(database, generator, settings);
        await host.CreateTablesAsync();
        await host.AddAsync(rows);
        await host.IndexAsync();
        return host;
    }

    private sealed class FailFirstSearch : DbCommandInterceptor
    {
        public int Searches { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("<=>") && ++Searches == 1)
            {
                // Npgsql reports a broken connection as transient.
                throw new NpgsqlException("The connection broke.", new IOException());
            }

            return ValueTask.FromResult(result);
        }
    }
}