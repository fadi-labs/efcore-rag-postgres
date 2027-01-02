using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class SharedTypeSearchTests(PostgresFixture postgres)
{
    private const string Question = "question";

    [Fact]
    public async Task A_shared_type_entity_is_searched_with_its_query_filter()
    {
        var database = await postgres.CreateDatabaseAsync();
        var generator = new FakeEmbeddingGenerator();
        generator.Known[Question] = [1, 0, 0];
        generator.Known["own"] = [1, 1, 0];
        generator.Known["foreign"] = [1, 0, 0];
        var services = new ServiceCollection();
        services.AddDbContext<SharedContext>(options => options.UseNpgsql(database));
        services.AddEFCoreRag<SharedContext>().UseEmbeddingGenerator(generator);
        await using var host = services.BuildServiceProvider(validateScopes: true);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<SharedContext>();
        await context.Database.EnsureCreatedAsync();
        context.Set<Entry>("Memo").AddRange(
            new Entry { Id = 1, TenantId = 1, Text = "own" },
            // The closest match, which another tenant owns.
            new Entry { Id = 2, TenantId = 2, Text = "foreign" });
        await context.SaveChangesAsync();
        await host.GetRequiredService<IRagIndexer>().IndexAsync();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();

        var hit = Assert.Single(await retriever.SearchAsync<Entry>(Question));
        var filtered = await retriever.SearchAsync(
            Question, new RagSearchOptions<Entry> { Filter = e => e.TenantId == 2 });

        Assert.Equal(("own", 1, "Memo"), (hit.Text, (int)hit.SourceKey, hit.EntityName));
        Assert.Empty(filtered);
    }

    public class Entry
    {
        public int Id { get; set; }

        public int TenantId { get; set; }

        public string Text { get; set; } = "";
    }

    public class SharedContext(DbContextOptions<SharedContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.SharedTypeEntity<Entry>("Memo", memo =>
            {
                memo.HasQueryFilter(e => e.TenantId == 1);
                memo.HasRag(e => e.Text, rag => rag.Dimensions(3));
            });
    }
}