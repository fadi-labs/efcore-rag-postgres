using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EFCore.Rag.Postgres.Tests;

public class HasRagModelTests
{
    [Fact]
    public void Source_table_columns_are_unchanged_and_two_tables_are_added()
    {
        using var before = new ModelContext(m => m.Entity<Product>());
        using var after = new ModelContext(m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3)));

        var tablesBefore = Tables(before);
        var tablesAfter = Tables(after);

        Assert.Equal(["Product"], tablesBefore.Keys);
        Assert.Equal(["Product", "ProductRagChunks", "ProductRagState"], tablesAfter.Keys.Order());
        Assert.Equal(tablesBefore["Product"], tablesAfter["Product"]);
    }

    [Fact]
    public void Chunk_table_matches_the_schema()
    {
        using var context = new ModelContext(m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3)));

        Assert.Equal(
            [
                "Embedding vector(3) not null",
                "Model text not null",
                "Position integer not null",
                "SourceKey integer not null",
                "Text text not null",
            ],
            Tables(context)["ProductRagChunks"]);

        var chunk = Chunk(context, "Product");
        Assert.Equal(["SourceKey", "Model", "Position"], chunk.FindPrimaryKey()!.Properties.Select(p => p.Name));
        AssertCascadesFromSource(chunk, nameof(Product));

        var vectorIndex = Index(chunk, "Embedding");
        Assert.Equal("hnsw", vectorIndex.GetMethod());
        Assert.Equal(["vector_cosine_ops"], vectorIndex.GetOperators());
        Assert.Equal("gin", Index(chunk, "Text").GetMethod());
    }

    [Fact]
    public void State_table_matches_the_schema()
    {
        using var context = new ModelContext(m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3)));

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
            Tables(context)["ProductRagState"]);

        var state = DesignModel(context).FindEntityType("ProductRagState")!;
        Assert.Equal(["SourceKey"], state.FindPrimaryKey()!.Properties.Select(p => p.Name));
        AssertCascadesFromSource(state, nameof(Product));
        Assert.Equal(["Status", "NextAttemptAt"], Assert.Single(state.GetIndexes()).Properties.Select(p => p.Name));
    }

    [Fact]
    public void Text_search_language_defaults_to_english()
    {
        using var context = new ModelContext(m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3)));

        Assert.Equal("english", Index(Chunk(context, "Product"), "Text").GetTsVectorConfig());
        Assert.Contains("to_tsvector('english', \"Text\")", context.Database.GenerateCreateScript());
    }

    [Fact]
    public void Text_search_language_can_be_set()
    {
        using var context = new ModelContext(m => m.Entity<Product>()
            .HasRag(p => p.Description, r => r.Dimensions(3).TextSearchLanguage("german")));

        Assert.Equal("german", Index(Chunk(context, "Product"), "Text").GetTsVectorConfig());
        Assert.Contains("to_tsvector('german', \"Text\")", context.Database.GenerateCreateScript());
    }

    [Fact]
    public void Text_search_language_cannot_break_out_of_the_sql_literal()
    {
        using var context = new ModelContext(m => m.Entity<Product>()
            .HasRag(p => p.Description, r => r.Dimensions(3).TextSearchLanguage("x'); DROP TABLE y; --")));

        Assert.Contains("to_tsvector('x''); DROP TABLE y; --', \"Text\")", context.Database.GenerateCreateScript());
    }

    [Theory]
    [InlineData(1, "vector(1)", "vector_cosine_ops")]
    [InlineData(2000, "vector(2000)", "vector_cosine_ops")]
    [InlineData(2001, "halfvec(2001)", "halfvec_cosine_ops")]
    [InlineData(4000, "halfvec(4000)", "halfvec_cosine_ops")]
    public void Dimensions_choose_the_vector_type_and_are_indexed(int dimensions, string type, string operators)
    {
        using var context = new ModelContext(m => m.Entity<Product>()
            .HasRag(p => p.Description, r => r.Dimensions(dimensions)));

        var chunk = Chunk(context, "Product");

        Assert.Equal(type, chunk.FindProperty("Embedding")!.GetColumnType());
        Assert.Equal("hnsw", Index(chunk, "Embedding").GetMethod());
        Assert.Equal([operators], Index(chunk, "Embedding").GetOperators());
    }

    [Fact]
    public void Entities_with_different_key_types_can_both_be_registered()
    {
        using var context = new ModelContext(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Article>().HasRag(a => a.Body, r => r.Dimensions(5));
        });

        var tables = Tables(context);

        Assert.Contains("SourceKey integer not null", tables["ProductRagChunks"]);
        Assert.Contains("SourceKey integer not null", tables["ProductRagState"]);
        Assert.Contains("SourceKey uuid not null", tables["ArticleRagChunks"]);
        Assert.Contains("SourceKey uuid not null", tables["ArticleRagState"]);
        AssertCascadesFromSource(Chunk(context, "Article"), nameof(Article));
    }

    [Fact]
    public void Source_key_has_the_column_type_of_the_source_key()
    {
        using var context = new ModelContext(m =>
        {
            m.Entity<Document>().Property(d => d.Code).HasMaxLength(20);
            m.Entity<Document>().HasKey(d => d.Code);
            m.Entity<Document>().HasRag(d => d.Body, r => r.Dimensions(3));
        });

        var tables = Tables(context);

        Assert.Contains("SourceKey character varying(20) not null", tables["DocumentRagChunks"]);
        Assert.Contains("SourceKey character varying(20) not null", tables["DocumentRagState"]);
    }

    [Fact]
    public void Version_check_runs_before_each_chunk_table_is_created()
    {
        using var context = new ModelContext(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Article>().HasRag(a => a.Body, r => r.Dimensions(3));
        });

        var script = context.Database.GenerateCreateScript();
        var checks = Positions(script, "DO $rag$");

        Assert.Equal(2, checks.Count);
        Assert.All(["ProductRagChunks", "ArticleRagChunks"], table =>
        {
            // The check is the statement directly before the CREATE TABLE.
            var create = script.IndexOf($"CREATE TABLE \"{table}\"", StringComparison.Ordinal);
            var check = checks.Last(position => position < create);
            Assert.DoesNotContain("CREATE TABLE", script[check..create]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rag_tables_are_in_the_schema_of_the_source_table(bool configuredAfterHasRag)
    {
        using var context = new ModelContext(m =>
        {
            var product = m.Entity<Product>();
            if (!configuredAfterHasRag)
            {
                product.ToTable("Product", "sales");
            }

            product.HasRag(p => p.Description, r => r.Dimensions(3));

            if (configuredAfterHasRag)
            {
                product.ToTable("Product", "sales");
            }
        });

        Assert.Equal(["sales.Product", "sales.ProductRagChunks", "sales.ProductRagState"], QualifiedTables(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rag_tables_follow_the_default_schema(bool configuredAfterHasRag)
    {
        using var context = new ModelContext(m =>
        {
            if (!configuredAfterHasRag)
            {
                m.HasDefaultSchema("app");
            }

            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));

            if (configuredAfterHasRag)
            {
                m.HasDefaultSchema("app");
            }
        });

        Assert.Equal(["app.Product", "app.ProductRagChunks", "app.ProductRagState"], QualifiedTables(context));
    }

    [Fact]
    public void Each_entity_has_its_rag_tables_in_its_own_schema()
    {
        using var context = new ModelContext(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Article>().HasRag(a => a.Body, r => r.Dimensions(3));
            m.Entity<Product>().ToTable("Product", "sales");
            m.HasDefaultSchema("app");
        });

        Assert.Equal(
            [
                "app.Article", "app.ArticleRagChunks", "app.ArticleRagState",
                "sales.Product", "sales.ProductRagChunks", "sales.ProductRagState",
            ],
            QualifiedTables(context));
    }

    [Fact]
    public void Version_check_runs_before_a_chunk_table_in_another_schema()
    {
        using var context = new ModelContext(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Product>().ToTable("Product", "sales");
        });

        var script = context.Database.GenerateCreateScript();
        var check = Assert.Single(Positions(script, "DO $rag$"));
        var create = script.IndexOf("CREATE TABLE sales.\"ProductRagChunks\"", StringComparison.Ordinal);

        Assert.InRange(create, check, script.Length);
        Assert.DoesNotContain("CREATE TABLE", script[check..create]);
    }

    // A common loop at the end of OnModelCreating. Deleted source rows must still take their chunks with them.
    [Fact]
    public void Rag_foreign_keys_stay_cascading_when_the_application_restricts_all_foreign_keys()
    {
        using var context = new ModelContext(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Review>().HasOne<Product>().WithMany().HasForeignKey(r => r.ProductId);

            foreach (var foreignKey in m.Model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()))
            {
                foreignKey.DeleteBehavior = DeleteBehavior.Restrict;
            }
        });

        AssertCascadesFromSource(Chunk(context, "Product"), nameof(Product));
        AssertCascadesFromSource(DesignModel(context).FindEntityType("ProductRagState")!, nameof(Product));
        var reviewForeignKey = Assert.Single(DesignModel(context).FindEntityType(typeof(Review))!.GetForeignKeys());
        Assert.Equal(DeleteBehavior.Restrict, reviewForeignKey.DeleteBehavior);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_UseRag_building_the_model_fails_and_names_the_call(bool useVector)
    {
        using var context = new ModelContext(
            m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3)),
            useRag: false,
            useVector);

        // The design-time model is the one "migrations add" builds.
        var error = Assert.Throws<InvalidOperationException>(() => context.GetService<IDesignTimeModel>().Model);

        Assert.Contains("HasRag on entity 'Product' needs UseRag", error.Message);
        Assert.Contains("o.UseRag()", error.Message);
        Assert.Contains("UseNpgsql", error.Message);
    }

    [Fact]
    public void The_UseRag_mark_does_not_stay_in_the_model()
    {
        using var context = new ModelContext(m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3)));

        Assert.DoesNotContain(DesignModel(context).GetAnnotations(), a => a.Name == "Rag:UseRag");
    }

    private static List<int> Positions(string text, string value)
    {
        var positions = new List<int>();
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
        {
            positions.Add(i);
        }

        return positions;
    }

    private static IModel DesignModel(DbContext context) => context.GetService<IDesignTimeModel>().Model;

    private static IEntityType Chunk(DbContext context, string entity) => DesignModel(context).FindEntityType(entity + "RagChunk")!;

    private static IIndex Index(IEntityType entityType, string property)
        => Assert.Single(entityType.GetIndexes(), i => i.Properties.Single().Name == property);

    private static Dictionary<string, string[]> Tables(DbContext context)
        => DesignModel(context).GetRelationalModel().Tables.ToDictionary(
            table => table.Name,
            table => table.Columns
                .Select(c => $"{c.Name} {c.StoreType} {(c.IsNullable ? "null" : "not null")}")
                .Order(StringComparer.Ordinal)
                .ToArray());

    private static string[] QualifiedTables(DbContext context)
        => DesignModel(context).GetRelationalModel().Tables
            .Select(table => table.Schema is null ? table.Name : $"{table.Schema}.{table.Name}")
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static void AssertCascadesFromSource(IEntityType entityType, string source)
    {
        var foreignKey = Assert.Single(entityType.GetForeignKeys());
        Assert.Equal(source, foreignKey.PrincipalEntityType.ShortName());
        Assert.Equal(["SourceKey"], foreignKey.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Cascade, foreignKey.DeleteBehavior);
    }
}