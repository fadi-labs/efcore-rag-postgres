using Npgsql;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class PgvectorVersionTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Pgvector_0_8_0_works()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync(PostgresFixture.Minimum);

        await MigrationHarness.MigrateNewDatabaseAsync(database);

        Assert.Equal(["0.8.0"], await InstalledVersionAsync(database));
        Assert.Contains("ProductRagChunks", await Sql.TablesAsync(database));
        Assert.Contains("ArticleRagChunks", await Sql.TablesAsync(database));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pgvector_0_7_4_fails_with_a_clear_error_and_leaves_no_rag_tables(bool extensionAlreadyExists)
    {
        var database = await postgres.CreateTemporaryDatabaseAsync(PostgresFixture.TooOld);
        if (extensionAlreadyExists)
        {
            await Sql.ExecuteAsync(database, "CREATE EXTENSION vector");
        }

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => MigrationHarness.MigrateNewDatabaseAsync(database));

        AssertVersionError(error, "0.7.4");
        Assert.DoesNotContain(await Sql.TablesAsync(database), table => table.Contains("Rag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_version_check_also_runs_for_a_chunk_table_in_another_schema()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync(PostgresFixture.TooOld);

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => MigrationHarness.MigrateNewDatabaseAsync(database, productsInSales: true));

        AssertVersionError(error, "0.7.4");
        Assert.Empty(await Sql.QueryAsync(database, "SELECT tablename FROM pg_tables WHERE tablename LIKE '%Rag%'"));
    }

    // 0.10 is newer than 0.8, although it sorts before it as text. There is no such image,
    // so the version recorded in the catalog is changed.
    [Fact]
    public async Task Versions_are_compared_as_numbers()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        await RecordVersionAsync(database, "0.10.0");

        await MigrationHarness.MigrateNewDatabaseAsync(database);

        Assert.Contains("ProductRagChunks", await Sql.TablesAsync(database));
    }

    [Fact]
    public async Task A_version_below_0_8_is_rejected_whatever_the_image()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        await RecordVersionAsync(database, "0.7.10");

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => MigrationHarness.MigrateNewDatabaseAsync(database));

        AssertVersionError(error, "0.7.10");
    }

    private static void AssertVersionError(PostgresException error, string found)
    {
        Assert.Contains("pgvector 0.8 or later", error.MessageText);
        Assert.Contains($"version {found}.", error.MessageText);
    }

    private static Task RecordVersionAsync(string database, string version)
        => Sql.ExecuteAsync(
            database,
            $"CREATE EXTENSION vector; UPDATE pg_extension SET extversion = '{version}' WHERE extname = 'vector'");

    private static Task<List<string>> InstalledVersionAsync(string database)
        => Sql.QueryAsync(database, "SELECT extversion FROM pg_extension WHERE extname = 'vector'");
}