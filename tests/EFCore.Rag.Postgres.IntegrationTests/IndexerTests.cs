using System.Globalization;

using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.Tokenizers;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class IndexerTests(PostgresFixture postgres)
{
    // Three sentences in two paragraphs, long enough to need several chunks of 16 tokens.
    private const string LongText =
        "The tent keeps out heavy rain and strong wind. It weighs less than two kilos.\n\n"
        + "Pitch it on flat ground, away from the river. Dry it well before you pack it for the winter.";

    [Fact]
    public async Task Indexing_stores_position_text_vector_and_model_for_every_row_of_every_tenant()
    {
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(
            await postgres.CreateDatabaseAsync(), generator, new IndexSettings(ChunkSize: 16, ChunkOverlap: 4));
        await host.CreateTablesAsync();
        // The context's query filter shows only tenant 1 and hides deleted rows.
        await host.AddAsync(
            new Note { Id = 1, TenantId = 1, Text = "Waterproof hiking boots" },
            new Note { Id = 2, TenantId = 2, Text = LongText },
            new Note { Id = 3, TenantId = 2, Text = "A discontinued stove", Deleted = true });

        var result = await host.GetRequiredService<IRagIndexer>().IndexAsync<Note>();

        Assert.Equal((3, 0, 0), (result.Indexed, result.Unchanged, result.Skipped));
        var chunks = await ChunksAsync(host, "NoteRagChunk");
        Assert.All(chunks, chunk =>
        {
            Assert.Equal("fake-model", chunk.Model);
            Assert.Equal(FakeEmbeddingGenerator.Vector(chunk.Text, 3), chunk.Vector);
        });
        Assert.Equal(["Waterproof hiking boots"], chunks.Where(c => c.Key == "1").Select(c => c.Text));
        Assert.Equal(["A discontinued stove"], chunks.Where(c => c.Key == "3").Select(c => c.Text));

        var tokenizer = TiktokenTokenizer.CreateForEncoding("cl100k_base");
        var parts = chunks.Where(c => c.Key == "2").ToList();
        Assert.True(parts.Count > 1);
        Assert.Equal(Enumerable.Range(0, parts.Count), parts.Select(c => c.Position));
        Assert.All(parts, c => Assert.InRange(tokenizer.CountTokens(c.Text), 1, 16));
        Assert.All(parts, c => Assert.Contains(c.Text, LongText));
        Assert.StartsWith("The tent", parts[0].Text);
        Assert.EndsWith("for the winter.", parts[^1].Text);

        await host.InContextAsync(async context =>
        {
            var states = await context.Set<Dictionary<string, object>>("NoteRagState").ToListAsync();
            Assert.Equal(3, states.Count);
            // 2 is "done" in ADR 0002.
            Assert.All(states, state => Assert.Equal(
                (2, "fake-model", 0),
                ((int)state["Status"], (string)state["Model"], (int)state["Attempts"])));
            Assert.All(states, state => Assert.Equal(64, ((string)state["ContentHash"]).Length));
        });
    }

    // More rows than one page holds, so that every key type is paged.
    [Fact]
    public async Task Every_row_is_indexed_once_for_int_guid_string_and_converted_keys()
    {
        const int Rows = 250;
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(await postgres.CreateDatabaseAsync(), generator);
        await host.CreateTablesAsync();
        var numbers = Enumerable.Range(1, Rows).ToList();
        await host.AddAsync([
            .. numbers.Select(n => new Note { Id = n, TenantId = n % 3, Text = $"note {n}" }),
            .. numbers.Select(n => new Page { Id = Guid.NewGuid(), Text = $"page {n}" }),
            // Upper and lower case, so that the order depends on the column's collation.
            .. numbers.Select(n => new Code { Id = $"{(n % 2 == 0 ? "a" : "B")}{n}", Text = $"code {n}" }),
            .. numbers.Select(n => new Ticket { Id = new TicketId(n), Text = $"ticket {n}" }),
        ]);

        var result = await host.IndexAsync();

        Assert.Equal((4 * Rows, 0, 0), (result.Indexed, result.Unchanged, result.Skipped));
        var expected = numbers.SelectMany(n => new[] { $"note {n}", $"page {n}", $"code {n}", $"ticket {n}" });
        Assert.Equal(expected.Order(StringComparer.Ordinal), generator.DocumentInputs.Order(StringComparer.Ordinal));
        Assert.All(generator.DocumentCalls, call => Assert.InRange(call.Length, 1, 64));
        foreach (var chunkType in new[] { "NoteRagChunk", "PageRagChunk", "CodeRagChunk", "TicketRagChunk" })
        {
            var chunks = await ChunksAsync(host, chunkType);
            Assert.Equal(Rows, chunks.Select(c => c.Key).Distinct().Count());
        }

        // Each chunk is stored under the key of its own row.
        var tickets = await ChunksAsync(host, "TicketRagChunk");
        Assert.All(tickets, c => Assert.Equal($"ticket {c.Key}", c.Text));

        generator.Clear();
        var second = await host.IndexAsync();

        Assert.Equal((0, 4 * Rows, 0), (second.Indexed, second.Unchanged, second.Skipped));
        Assert.Empty(generator.DocumentCalls);
    }

    // More rows than one page holds, so that binary keys are also paged.
    [Fact]
    public async Task Rows_with_a_binary_key_are_not_embedded_again()
    {
        const int Rows = 150;
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(await postgres.CreateDatabaseAsync(), generator);
        await host.CreateTablesAsync();
        await host.AddAsync([
            .. Enumerable.Range(1, Rows).Select(n => new Blob { Id = BitConverter.GetBytes(n), Text = $"blob {n}" }),
        ]);

        var first = await host.GetRequiredService<IRagIndexer>().IndexAsync<Blob>();
        generator.Clear();
        var second = await host.GetRequiredService<IRagIndexer>().IndexAsync<Blob>();

        Assert.Equal((Rows, 0, 0), (first.Indexed, first.Unchanged, first.Skipped));
        Assert.Equal((0, Rows, 0), (second.Indexed, second.Unchanged, second.Skipped));
        Assert.Empty(generator.DocumentCalls);
    }

    [Fact]
    public async Task A_derived_type_in_its_own_table_is_indexed()
    {
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(await postgres.CreateDatabaseAsync(), generator);
        await host.CreateTablesAsync();
        await host.AddAsync(new Device { Id = 1 }, new Gadget { Id = 2, Text = "lamp" });

        var result = await host.GetRequiredService<IRagIndexer>().IndexAsync<Gadget>();

        Assert.Equal(1, result.Indexed);
        Assert.Equal(["2"], (await ChunksAsync(host, "GadgetRagChunk")).Select(c => c.Key));
    }

    [Fact]
    public async Task Only_changed_text_is_embedded_again()
    {
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(await postgres.CreateDatabaseAsync(), generator);
        await host.CreateTablesAsync();
        await host.AddAsync(
            new Note { Id = 1, TenantId = 1, Text = "boots" },
            new Note { Id = 2, TenantId = 1, Text = "tent" });
        await host.IndexAsync();

        generator.Clear();
        var again = await host.IndexAsync();

        Assert.Equal((0, 2, 0), (again.Indexed, again.Unchanged, again.Skipped));
        Assert.Empty(generator.DocumentCalls);

        await host.InContextAsync(context => context.Database.ExecuteSqlRawAsync(
            "UPDATE \"Notes\" SET \"Text\" = 'stove' WHERE \"Id\" = 2"));
        var changed = await host.IndexAsync();

        Assert.Equal((1, 1, 0), (changed.Indexed, changed.Unchanged, changed.Skipped));
        Assert.Equal(["stove"], generator.DocumentInputs);
        Assert.Equal(["boots", "stove"], (await ChunksAsync(host, "NoteRagChunk")).Select(c => c.Text));
    }

    [Theory]
    [InlineData(100, 64)]
    [InlineData(512, 32)]
    public async Task Changed_chunk_settings_embed_the_rows_again(int size, int overlap)
    {
        var database = await postgres.CreateDatabaseAsync();
        var generator = new FakeEmbeddingGenerator();
        await using (var host = IndexHost.Create(database, generator))
        {
            await host.CreateTablesAsync();
            await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });
            await host.IndexAsync();
        }

        generator.Clear();
        await using var changed = IndexHost.Create(database, generator, new IndexSettings(3, size, overlap));
        var result = await changed.IndexAsync();

        Assert.Equal(1, result.Indexed);
        Assert.Equal(["boots"], generator.DocumentInputs);
    }

    // ADR 0002: a new vector size needs a new migration, with the chunks cleared first.
    [Fact]
    public async Task Changed_dimensions_embed_the_rows_again_after_the_chunks_were_cleared()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using (var host = IndexHost.Create(database, new FakeEmbeddingGenerator()))
        {
            await host.CreateTablesAsync();
            await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });
            await host.IndexAsync();
        }

        await Sql.ExecuteAsync(database, "DELETE FROM \"NoteRagChunks\"");
        await Sql.ExecuteAsync(database, "ALTER TABLE \"NoteRagChunks\" ALTER COLUMN \"Embedding\" TYPE vector(5)");
        var generator = new FakeEmbeddingGenerator(dimensions: 5);
        await using var changed = IndexHost.Create(database, generator, new IndexSettings(Dimensions: 5));

        var result = await changed.GetRequiredService<IRagIndexer>().IndexAsync<Note>();

        Assert.Equal(1, result.Indexed);
        Assert.Equal(["1"], (await ChunksAsync(changed, "NoteRagChunk")).Select(c => c.Key));
    }

    [Fact]
    public async Task A_changed_model_replaces_the_chunks()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using (var host = IndexHost.Create(database, new FakeEmbeddingGenerator()))
        {
            await host.CreateTablesAsync();
            await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });
            await host.IndexAsync();
        }

        // Another default model of the generator.
        var generator = new FakeEmbeddingGenerator(modelId: "second-model");
        await using (var host = IndexHost.Create(database, generator))
        {
            Assert.Equal(1, (await host.IndexAsync()).Indexed);
            Assert.Equal(["second-model"], (await ChunksAsync(host, "NoteRagChunk")).Select(c => c.Model));
        }

        // A model set in the document options wins over the generator's default.
        await using (var host = IndexHost.Create(
            database, generator, configure: o => o.DocumentOptions(new() { ModelId = "third-model" })))
        {
            generator.Clear();

            Assert.Equal(1, (await host.IndexAsync()).Indexed);
            Assert.Equal(["third-model"], (await ChunksAsync(host, "NoteRagChunk")).Select(c => c.Model));
            Assert.All(generator.Calls, call => Assert.Equal("third-model", call.Options!.ModelId));
        }
    }

    [Fact]
    public async Task A_row_without_text_has_no_chunks_and_is_marked_done()
    {
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(await postgres.CreateDatabaseAsync(), generator);
        await host.CreateTablesAsync();
        await host.AddAsync(
            new Note { Id = 1, TenantId = 1, Text = null },
            new Note { Id = 2, TenantId = 1, Text = "" },
            new Note { Id = 3, TenantId = 1, Text = "boots" });
        await host.IndexAsync();
        await host.InContextAsync(context => context.Database.ExecuteSqlRawAsync(
            "UPDATE \"Notes\" SET \"Text\" = NULL WHERE \"Id\" = 3"));
        generator.Clear();

        var result = await host.IndexAsync();

        Assert.Equal((1, 2, 0), (result.Indexed, result.Unchanged, result.Skipped));
        Assert.Empty(generator.DocumentCalls);
        Assert.Empty(await ChunksAsync(host, "NoteRagChunk"));
        await host.InContextAsync(async context => Assert.Equal(
            3, await context.Set<Dictionary<string, object>>("NoteRagState").CountAsync()));
    }

    [Fact]
    public async Task Vectors_above_2000_dimensions_are_stored_as_halfvec()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var host = IndexHost.Create(
            database, new FakeEmbeddingGenerator(dimensions: 2001), new IndexSettings(Dimensions: 2001));
        await host.CreateTablesAsync();
        await host.AddAsync(new Note { Id = 1, TenantId = 1, Text = "boots" });

        await host.IndexAsync();

        var expected = FakeEmbeddingGenerator.Vector("boots", 2001).Select(v => (Half)v);
        var stored = Assert.Single(await Sql.QueryAsync(database, "SELECT \"Embedding\"::text FROM \"NoteRagChunks\""));
        Assert.Equal(expected, stored.Trim('[', ']').Split(',').Select(v => Half.Parse(v, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task A_provider_error_stops_the_call_and_the_next_call_continues()
    {
        var generator = new FakeEmbeddingGenerator();
        await using var host = IndexHost.Create(await postgres.CreateDatabaseAsync(), generator);
        await host.CreateTablesAsync();
        await host.AddAsync([.. Enumerable.Range(1, 150).Select(n => new Note { Id = n, Text = $"note {n}" })]);
        var calls = 0;
        generator.OnDocuments = _ => ++calls == 2 ? throw new HttpRequestException("down") : Task.CompletedTask;

        await Assert.ThrowsAsync<HttpRequestException>(() => host.IndexAsync());

        var saved = (await ChunksAsync(host, "NoteRagChunk")).Count;
        Assert.InRange(saved, 1, 149);

        generator.OnDocuments = null;
        var result = await host.IndexAsync();

        Assert.Equal((150 - saved, saved, 0), (result.Indexed, result.Unchanged, result.Skipped));
    }

    [Fact]
    public async Task An_entity_that_is_not_registered_is_an_error()
    {
        await using var host = IndexHost.Create(await postgres.CreateDatabaseAsync(), new FakeEmbeddingGenerator());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.GetRequiredService<IRagIndexer>().IndexAsync<Product>());

        Assert.Contains("'Product' is not registered for RAG", error.Message);
    }

    internal static async Task<List<StoredChunk>> ChunksAsync(ServiceProvider host, string chunkType)
    {
        List<StoredChunk> chunks = [];
        await host.InContextAsync(async context =>
        {
            var rows = await context.Set<Dictionary<string, object>>(chunkType).ToListAsync();
            chunks = [.. rows
                .Select(row => new StoredChunk(
                    row["SourceKey"] is TicketId id ? id.Value.ToString(CultureInfo.InvariantCulture) : row["SourceKey"].ToString()!,
                    (int)row["Position"],
                    (string)row["Text"],
                    ((Pgvector.Vector)row["Embedding"]).ToArray(),
                    (string)row["Model"]))
                .OrderBy(c => c.Key, StringComparer.Ordinal)
                .ThenBy(c => c.Position)];
        });

        return chunks;
    }

    internal sealed record StoredChunk(string Key, int Position, string Text, float[] Vector, string Model);
}