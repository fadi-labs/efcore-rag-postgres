using System.Data;
using System.Transactions;

using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

namespace EFCore.Rag.Postgres.IntegrationTests;

// On pgvector 0.8.0, where iterative scans are off by default, a selective search only gives enough rows if the
// setting reaches the connection that runs it, whatever kind of transaction the caller has.
[Collection(PostgresCollection.Name)]
public class SearchTransactionTests(PostgresFixture postgres)
{
    private const int Count = 10;

    // Tenant 1 has the rows 8,001 to 10,000. Row 8,001 is deleted before the search.
    private const string Delete = """DELETE FROM "Notes" WHERE "Id" = 8001""";

    [Theory]
    [InlineData("TransactionScope", true, false)]
    [InlineData("TransactionScope", true, true)]
    [InlineData("TransactionScope", false, false)]
    [InlineData("TransactionScope", false, true)]
    [InlineData("TransactionScope after the connection was opened", true, false)]
    [InlineData("TransactionScope after the connection was opened", false, false)]
    [InlineData("TransactionScope inside the execution strategy", true, true)]
    [InlineData("EnlistTransaction", true, false)]
    [InlineData("EnlistTransaction", false, false)]
    [InlineData("EF transaction", true, false)]
    [InlineData("no transaction", true, true)]
    public async Task A_selective_search_gives_the_full_count(string transaction, bool enlist, bool retryOnFailure)
    {
        var database = await postgres.CreateDatabaseAsync(
            PostgresFixture.Minimum, $"tx{(enlist ? 1 : 0)}{(retryOnFailure ? 1 : 0)}_{transaction.Replace(' ', '_')}");
        var generator = new FakeEmbeddingGenerator();
        generator.Known["question"] = [1];
        await using var host = IndexHost.Create(
            new NpgsqlConnectionStringBuilder(database) { Enlist = enlist }.ConnectionString,
            generator,
            retryOnFailure: retryOnFailure);
        await host.CreateTablesAsync();
        await SearchPlanTests.FillAsync(database, 3, "vector");

        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();
        Task<IReadOnlyList<RagSearchHit>> SearchAsync()
            => retriever.SearchAsync("question", new RagSearchOptions<Note> { Count = Count });

        // Deletes in the caller's transaction, so that only a search in it misses the row, then searches.
        async Task<IReadOnlyList<RagSearchHit>> DeleteAndSearchAsync()
        {
            await context.Database.ExecuteSqlRawAsync(Delete);
            var found = await SearchAsync();
            Assert.Equal("off", await SettingAsync(context));
            return found;
        }

        IReadOnlyList<RagSearchHit> hits;
        switch (transaction)
        {
            case "TransactionScope" when !enlist && retryOnFailure:
                // EF Core runs no command of its own here, because the strategy rejects the ambient transaction.
                await Sql.ExecuteAsync(database, Delete);
                using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                {
                    hits = await SearchAsync();
                }

                break;
            case "TransactionScope" when retryOnFailure:
                // EF Core rejects this for every query, unless it runs inside the execution strategy.
                await Sql.ExecuteAsync(database, Delete);
                using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(SearchAsync);
                }

                return;
            case "TransactionScope":
                using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                {
                    await context.Database.OpenConnectionAsync();
                    hits = await DeleteAndSearchAsync();
                }

                break;
            case "TransactionScope after the connection was opened":
                await context.Database.OpenConnectionAsync();
                using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                {
                    hits = await DeleteAndSearchAsync();
                }

                break;
            case "TransactionScope inside the execution strategy":
                hits = await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                    await context.Database.OpenConnectionAsync();
                    return await DeleteAndSearchAsync();
                });
                break;
            case "EnlistTransaction":
                using (var committable = new CommittableTransaction())
                {
                    await context.Database.OpenConnectionAsync();
                    context.Database.EnlistTransaction(committable);
                    hits = await DeleteAndSearchAsync();
                    committable.Rollback();
                }

                break;
            case "EF transaction":
                await using (await context.Database.BeginTransactionAsync())
                {
                    hits = await DeleteAndSearchAsync();
                }

                break;
            default:
                await Sql.ExecuteAsync(database, Delete);
                hits = await SearchAsync();
                break;
        }

        Assert.Equal(Count, hits.Count);
        Assert.All(hits, hit => Assert.True((int)hit.SourceKey > 8001));
    }

    // Through ADO.NET, so that the execution strategy does not take part.
    private static async Task<string> SettingAsync(DbContext context)
    {
        var connection = context.Database.GetDbConnection();
        Assert.Equal(ConnectionState.Open, connection.State);
        await using var command = connection.CreateCommand();
        command.Transaction = context.Database.CurrentTransaction is { } current
            ? Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(current)
            : null;
        command.CommandText =
            "SELECT current_setting('hnsw.iterative_scan') FROM (SELECT '[1]'::vector) AS loaded";
        return (string)(await command.ExecuteScalarAsync())!;
    }
}