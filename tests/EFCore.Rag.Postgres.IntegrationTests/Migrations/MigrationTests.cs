using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace EFCore.Rag.Postgres.IntegrationTests;

[Collection(PostgresCollection.Name)]
public class MigrationTests(PostgresFixture postgres)
{
    private static readonly string[] AllTables =
    [
        "ArticleRagChunks", "ArticleRagState", "Articles", "ProductRagChunks", "ProductRagState", "Products",
        "__EFMigrationsHistory",
    ];

    [Fact]
    public async Task Migration_compiles_applies_and_creates_the_storage()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();

        await MigrationHarness.MigrateNewDatabaseAsync(database);

        Assert.Equal(["1.0.0"], await Sql.QueryAsync(database, "SELECT extversion FROM pg_extension WHERE extname = 'vector'"));
        Assert.Equal(AllTables, await Sql.TablesAsync(database));

        // The exact column lists also show that there is no extra text-search column.
        Assert.Equal(
            [
                "Embedding vector(2000) not null",
                "Model text not null",
                "Position integer not null",
                "SourceKey integer not null",
                "Text text not null",
            ],
            await Sql.ColumnsAsync(database, "ProductRagChunks"));
        Assert.Equal(
            [
                "Embedding halfvec(2001) not null",
                "Model text not null",
                "Position integer not null",
                "SourceKey uuid not null",
                "Text text not null",
            ],
            await Sql.ColumnsAsync(database, "ArticleRagChunks"));
        Assert.Equal(
            [
                "Attempts integer not null",
                "ClaimedUntil timestamp with time zone null",
                "ContentHash text null",
                "LastError text null",
                "Model text null",
                "NextAttemptAt timestamp with time zone null",
                "SourceKey integer not null",
                "Status integer not null",
                "UpdatedAt timestamp with time zone not null",
            ],
            await Sql.ColumnsAsync(database, "ProductRagState"));
        Assert.Contains("SourceKey uuid not null", await Sql.ColumnsAsync(database, "ArticleRagState"));

        await AssertChunkIndexesAsync(database, "ProductRagChunks", "vector_cosine_ops", "english");
        await AssertChunkIndexesAsync(database, "ArticleRagChunks", "halfvec_cosine_ops", "german");

        Assert.Contains(
            await Sql.IndexesAsync(database, "ProductRagState"),
            index => index.EndsWith("USING btree (\"Status\", \"NextAttemptAt\")", StringComparison.Ordinal));

        // 'p' is a primary key; 'f|c' is a foreign key with ON DELETE CASCADE.
        Assert.Equal(
            [
                "ArticleRagChunks|f|c|Articles",
                "ArticleRagState|f|c|Articles",
                "ProductRagChunks|f|c|Products",
                "ProductRagState|f|c|Products",
            ],
            await Sql.QueryAsync(
                database,
                """
                SELECT r.relname, c.contype, c.confdeltype, p.relname
                FROM pg_constraint c
                JOIN pg_class r ON r.oid = c.conrelid
                JOIN pg_class p ON p.oid = c.confrelid
                WHERE c.contype = 'f'
                ORDER BY r.relname COLLATE "C"
                """));
        Assert.Equal(
            ["PRIMARY KEY (\"SourceKey\", \"Model\", \"Position\")", "PRIMARY KEY (\"SourceKey\")"],
            await Sql.QueryAsync(
                database,
                """
                SELECT pg_get_constraintdef(oid) FROM pg_constraint
                WHERE contype = 'p' AND conrelid IN ('"ProductRagChunks"'::regclass, '"ProductRagState"'::regclass)
                ORDER BY conname COLLATE "C"
                """));
    }

    [Fact]
    public async Task A_second_migration_with_no_model_change_is_empty()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        ScaffoldedMigration first;
        using (var context = new ShopContext(database))
        {
            first = MigrationHarness.Scaffold(context, MigrationHarness.AddRag);
        }

        // The mark that UseRag leaves for HasRag is not part of the migration.
        Assert.DoesNotContain("Rag:UseRag", first.MetadataCode + first.SnapshotCode);

        var firstAssembly = MigrationHarness.Compile(first);
        ScaffoldedMigration second;
        using (var context = new ShopContext(database, migrations: firstAssembly))
        {
            second = MigrationHarness.Scaffold(context, "A3Nothing");
        }

        // A separate context, so that this check cannot affect the scaffold above.
        using (var context = new ShopContext(database, migrations: firstAssembly))
        {
            Assert.False(context.Database.HasPendingModelChanges());
        }

        using var compiled = new ShopContext(database, migrations: MigrationHarness.Compile(first, second));
        var migration = MigrationHarness.Load(compiled, "A3Nothing");

        Assert.Empty(migration.UpOperations);
        Assert.Empty(migration.DownOperations);
    }

    [Fact]
    public async Task Changing_only_the_chunk_settings_gives_an_empty_migration()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        ScaffoldedMigration first;
        using (var context = Create(new IndexSettings()))
        {
            first = MigrationHarness.Scaffold(context, MigrationHarness.AddRag);
        }

        var changed = new IndexSettings(ChunkSize: 100, ChunkOverlap: 10);
        var firstAssembly = MigrationHarness.Compile(first);
        ScaffoldedMigration second;
        using (var context = Create(changed, firstAssembly))
        {
            second = MigrationHarness.Scaffold(context, "A3Nothing");
        }

        using (var context = Create(changed, firstAssembly))
        {
            Assert.False(context.Database.HasPendingModelChanges());
        }

        using var compiled = Create(changed, MigrationHarness.Compile(first, second));
        var migration = MigrationHarness.Load(compiled, "A3Nothing");

        Assert.Empty(migration.UpOperations);
        Assert.Empty(migration.DownOperations);

        IndexContext Create(IndexSettings settings, System.Reflection.Assembly? migrations = null)
        {
            var options = new DbContextOptionsBuilder<IndexContext>()
                .UseNpgsql(database, npgsql =>
                {
                    npgsql.UseRag();
                    if (migrations is not null)
                    {
                        npgsql.MigrationsAssembly(migrations);
                    }
                })
                .EnableServiceProviderCaching(false);

            return new IndexContext(options.Options, settings);
        }
    }

    [Fact]
    public async Task Adding_rag_to_a_database_with_rows_leaves_them_unchanged()
    {
        const string Products = """SELECT "Id", "TenantId", "Description", "Deleted", xmin FROM "Products" ORDER BY "Id" """;
        const string Articles = """SELECT "Id", "Body", xmin FROM "Articles" """;
        var database = await postgres.CreateTemporaryDatabaseAsync();

        ScaffoldedMigration initial;
        using (var context = new ShopContext(database, withRag: false))
        {
            initial = MigrationHarness.Scaffold(context, MigrationHarness.Initial);
        }

        var initialAssembly = MigrationHarness.Compile(initial);
        await using (var context = new ShopContext(database, withRag: false, initialAssembly))
        {
            await context.Database.MigrateAsync();
            context.Products.AddRange(
                new Product { TenantId = 1, Description = "Waterproof hiking boots" },
                new Product { TenantId = 2, Description = null, Deleted = true });
            context.Articles.Add(new Article { Id = Guid.NewGuid(), Body = "How to lace boots" });
            await context.SaveChangesAsync();
        }

        var productsBefore = await Sql.QueryAsync(database, Products);
        var articlesBefore = await Sql.QueryAsync(database, Articles);
        var columnsBefore = await Sql.ColumnsAsync(database, "Products");

        ScaffoldedMigration addRag;
        using (var context = new ShopContext(database, migrations: initialAssembly))
        {
            addRag = MigrationHarness.Scaffold(context, MigrationHarness.AddRag);
        }

        await using var migrated = new ShopContext(database, migrations: MigrationHarness.Compile(initial, addRag));

        // Nothing in the migration touches the source tables.
        Assert.All(
            MigrationHarness.Load(migrated, MigrationHarness.AddRag).UpOperations,
            operation => Assert.True(
                operation is AlterDatabaseOperation or CreateTableOperation or CreateIndexOperation,
                operation.GetType().Name));

        await migrated.Database.MigrateAsync();

        Assert.Equal(2, productsBefore.Count);
        Assert.Equal(productsBefore, await Sql.QueryAsync(database, Products));
        Assert.Equal(articlesBefore, await Sql.QueryAsync(database, Articles));
        Assert.Equal(columnsBefore, await Sql.ColumnsAsync(database, "Products"));
        Assert.Equal(AllTables, await Sql.TablesAsync(database));
        // No state row means "not indexed yet", so the migration adds none.
        Assert.Equal(["0"], await Sql.QueryAsync(database, "SELECT count(*) FROM \"ProductRagState\""));
    }

    [Fact]
    public async Task An_idempotent_script_creates_the_storage_and_can_run_twice()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        ScaffoldedMigration scaffolded;
        using (var context = new ShopContext(database))
        {
            scaffolded = MigrationHarness.Scaffold(context, MigrationHarness.AddRag);
        }

        using var compiled = new ShopContext(database, migrations: MigrationHarness.Compile(scaffolded));
        var script = compiled.GetService<IMigrator>()
            .GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);

        await Sql.ExecuteAsync(database, script);
        await Sql.ExecuteAsync(database, script);

        Assert.Contains("DO $rag$", script);
        Assert.Equal(AllTables, await Sql.TablesAsync(database));
    }

    [Fact]
    public async Task Rag_tables_of_a_source_table_in_another_schema_are_created_there()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        ScaffoldedMigration first;
        using (var context = new ShopContext(database, productsInSales: true))
        {
            first = MigrationHarness.Scaffold(context, MigrationHarness.AddRag);
        }

        var firstAssembly = MigrationHarness.Compile(first);
        await using (var context = new ShopContext(database, migrations: firstAssembly, productsInSales: true))
        {
            await context.Database.MigrateAsync();
        }

        Assert.Equal(
            [
                "public|ArticleRagChunks", "public|ArticleRagState", "public|Articles",
                "public|__EFMigrationsHistory",
                "sales|ProductRagChunks", "sales|ProductRagState", "sales|Products",
            ],
            await Sql.QueryAsync(
                database,
                """
                SELECT schemaname, tablename FROM pg_tables
                WHERE schemaname NOT IN ('pg_catalog', 'information_schema')
                ORDER BY schemaname COLLATE "C", tablename COLLATE "C"
                """));
        Assert.Equal(
            [
                "sales|IX_ProductRagChunks_Embedding", "sales|IX_ProductRagChunks_Text",
                "sales|IX_ProductRagState_Status_NextAttemptAt",
                "sales|PK_ProductRagChunks", "sales|PK_ProductRagState",
            ],
            await Sql.QueryAsync(
                database,
                """
                SELECT schemaname, indexname FROM pg_indexes
                WHERE tablename IN ('ProductRagChunks', 'ProductRagState')
                ORDER BY indexname COLLATE "C"
                """));
        // Constraint schema, table and referenced table.
        Assert.Equal(
            ["sales|ProductRagChunks|sales|Products|c", "sales|ProductRagState|sales|Products|c"],
            await Sql.QueryAsync(
                database,
                """
                SELECT n.nspname, r.relname, pn.nspname, p.relname, c.confdeltype
                FROM pg_constraint c
                JOIN pg_namespace n ON n.oid = c.connamespace
                JOIN pg_class r ON r.oid = c.conrelid
                JOIN pg_class p ON p.oid = c.confrelid
                JOIN pg_namespace pn ON pn.oid = p.relnamespace
                WHERE c.contype = 'f' AND p.relname = 'Products'
                ORDER BY r.relname COLLATE "C"
                """));

        ScaffoldedMigration second;
        using (var context = new ShopContext(database, migrations: firstAssembly, productsInSales: true))
        {
            second = MigrationHarness.Scaffold(context, "A3Nothing");
        }

        using var compiled = new ShopContext(
            database, migrations: MigrationHarness.Compile(first, second), productsInSales: true);
        var migration = MigrationHarness.Load(compiled, "A3Nothing");

        Assert.Empty(migration.UpOperations);
        Assert.Empty(migration.DownOperations);
    }

    [Fact]
    public async Task Migrations_add_fails_without_UseRag_even_with_UseVector()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync(PostgresFixture.TooOld);
        using var context = new ShopContext(database, productsInSales: true, vectorWithoutRag: true);

        var error = Assert.Throws<InvalidOperationException>(
            () => MigrationHarness.Scaffold(context, MigrationHarness.AddRag));

        Assert.Contains("needs UseRag", error.Message);
    }

    [Fact]
    public async Task Migrations_add_fails_for_a_second_rag_column_on_an_entity()
    {
        var database = await postgres.CreateTemporaryDatabaseAsync();
        using var context = new TwoColumnContext(database);

        var error = Assert.Throws<InvalidOperationException>(
            () => MigrationHarness.Scaffold(context, MigrationHarness.AddRag));

        Assert.Contains("'Manual' already has the RAG column 'Title'", error.Message);
        Assert.Contains("only one RAG column", error.Message);
    }

    private static async Task AssertChunkIndexesAsync(string database, string table, string operators, string language)
    {
        var indexes = await Sql.IndexesAsync(database, table);

        Assert.Contains(
            indexes,
            index => index.EndsWith($"USING hnsw (\"Embedding\" {operators})", StringComparison.Ordinal));
        Assert.Contains(
            indexes,
            index => index.EndsWith($"USING gin (to_tsvector('{language}'::regconfig, \"Text\"))", StringComparison.Ordinal));
    }
}