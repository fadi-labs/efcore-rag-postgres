using Microsoft.EntityFrameworkCore;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class CascadeDeleteTests(PostgresFixture postgres)
{
    public enum DeleteWith
    {
        SaveChanges,
        ExecuteDelete,
        RawSql,
    }

    [Theory]
    [InlineData(DeleteWith.SaveChanges)]
    [InlineData(DeleteWith.ExecuteDelete)]
    [InlineData(DeleteWith.RawSql)]
    public async Task Deleting_a_source_row_deletes_its_chunks_and_state(DeleteWith deleteWith)
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        await MigrationHarness.MigrateNewDatabaseAsync(database);

        var deleted = new Product { TenantId = 1, Description = "Tent" };
        var kept = new Product { TenantId = 1, Description = "Stove" };
        var article = new Article { Id = Guid.NewGuid(), Body = "Pitching a tent" };
        await using var context = new ShopContext(database);
        context.AddRange(deleted, kept, article);
        await context.SaveChangesAsync();

        foreach (var id in new[] { deleted.Id, kept.Id })
        {
            await AddChunksAndStateAsync(database, "Product", id.ToString(), "array_fill(0.1, ARRAY[2000])::vector");
        }

        await AddChunksAndStateAsync(database, "Article", $"'{article.Id}'", "array_fill(0.1, ARRAY[2001])::vector::halfvec");

        switch (deleteWith)
        {
            case DeleteWith.SaveChanges:
                context.RemoveRange(deleted, article);
                await context.SaveChangesAsync();
                break;
            case DeleteWith.ExecuteDelete:
                await context.Products.Where(p => p.Id == deleted.Id).ExecuteDeleteAsync();
                await context.Articles.ExecuteDeleteAsync();
                break;
            default:
                await Sql.ExecuteAsync(database, $"DELETE FROM \"Products\" WHERE \"Id\" = {deleted.Id}");
                await Sql.ExecuteAsync(database, "DELETE FROM \"Articles\"");
                break;
        }

        // Only the rows of the product that was kept remain.
        Assert.Equal(
            [$"{kept.Id}", $"{kept.Id}"],
            await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM \"ProductRagChunks\""));
        Assert.Equal([$"{kept.Id}"], await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM \"ProductRagState\""));
        Assert.Empty(await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM \"ArticleRagChunks\""));
        Assert.Empty(await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM \"ArticleRagState\""));
    }

    [Fact]
    public async Task Deleting_a_source_row_in_another_schema_deletes_its_chunks_and_state()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        await MigrationHarness.MigrateNewDatabaseAsync(database, productsInSales: true);
        var product = new Product { TenantId = 1, Description = "Tent" };
        await using var context = new ShopContext(database, productsInSales: true);
        context.Add(product);
        await context.SaveChangesAsync();
        await AddChunksAndStateAsync(
            database, "Product", product.Id.ToString(), "array_fill(0.1, ARRAY[2000])::vector", "sales");

        await Sql.ExecuteAsync(database, "DELETE FROM sales.\"Products\"");

        Assert.Empty(await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM sales.\"ProductRagChunks\""));
        Assert.Empty(await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM sales.\"ProductRagState\""));
    }

    [Fact]
    public async Task Cascade_is_kept_when_the_application_restricts_all_foreign_keys()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        var assembly = await MigrationHarness.MigrateNewDatabaseAsync(database, restrictForeignKeys: true);
        var product = new Product { TenantId = 1, Description = "Tent" };
        await using var context = new ShopContext(database, migrations: assembly, restrictForeignKeys: true);
        context.Add(product);
        await context.SaveChangesAsync();
        await AddChunksAndStateAsync(database, "Product", product.Id.ToString(), "array_fill(0.1, ARRAY[2000])::vector");

        await Sql.ExecuteAsync(database, "DELETE FROM \"Products\"");

        Assert.Empty(await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM \"ProductRagChunks\""));
        Assert.Empty(await Sql.QueryAsync(database, "SELECT \"SourceKey\" FROM \"ProductRagState\""));
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task A_second_migration_is_empty_when_the_application_restricts_all_foreign_keys()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        var assembly = await MigrationHarness.MigrateNewDatabaseAsync(database, restrictForeignKeys: true);
        using var context = new ShopContext(database, migrations: assembly, restrictForeignKeys: true);

        var second = MigrationHarness.Scaffold(context, "A3Nothing");

        // An empty Up and Down have no operation calls.
        Assert.DoesNotContain("migrationBuilder.", second.MigrationCode);
    }

    private static Task AddChunksAndStateAsync(
        string database, string entity, string key, string embedding, string schema = "public")
        => Sql.ExecuteAsync(
            database,
            $"""
            INSERT INTO {schema}."{entity}RagChunks" ("SourceKey", "Model", "Position", "Text", "Embedding")
            VALUES ({key}, 'fake-model', 0, 'first', {embedding}), ({key}, 'fake-model', 1, 'second', {embedding});
            INSERT INTO {schema}."{entity}RagState" ("SourceKey", "Status", "Attempts", "UpdatedAt")
            VALUES ({key}, 0, 0, now());
            """);
}