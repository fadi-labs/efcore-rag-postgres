using Microsoft.EntityFrameworkCore;

namespace EFCore.Rag.Postgres.Tests;

public class HasRagValidationTests
{
    [Fact]
    public void A_second_column_on_an_entity_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Product>().HasRag(p => p.Name, r => r.Dimensions(3));
        });

        Assert.Contains("'Product' already has the RAG column 'Description'", error.Message);
        Assert.Contains("only one RAG column", error.Message);
    }

    [Fact]
    public void A_missing_key_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasNoKey();
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
        });

        Assert.Contains("'Product' has no primary key", error.Message);
    }

    [Fact]
    public void A_composite_key_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasKey(p => new { p.Id, p.Name });
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
        });

        Assert.Contains("'Product' has a composite primary key", error.Message);
    }

    [Fact]
    public void A_composite_key_configured_after_HasRag_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Product>().HasKey(p => new { p.Id, p.Name });
        });

        Assert.Contains("'Product' has a composite primary key", error.Message);
    }

    // EF would keep the old key as an alternate key, which adds a constraint to the source table.
    [Fact]
    public void A_key_changed_after_HasRag_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Product>().HasKey(p => p.Name);
        });

        Assert.Contains("'Product' changed its primary key after HasRag", error.Message);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(4001)]
    public void Dimensions_outside_1_to_4000_are_an_error(int dimensions)
    {
        var error = BuildError(m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(dimensions)));

        Assert.Contains($"{dimensions} dimensions", error.Message);
        Assert.Contains("1 to 4000", error.Message);
    }

    [Fact]
    public void Missing_dimensions_are_an_error()
    {
        var error = BuildError(m => m.Entity<Product>().HasRag(p => p.Description, _ => { }));

        Assert.Contains("Dimensions", error.Message);
    }

    [Theory]
    [InlineData(0, 0, "chunk size of 0")]
    [InlineData(-1, 0, "chunk size of -1")]
    [InlineData(10, -1, "chunk overlap of -1")]
    [InlineData(10, 10, "chunk overlap of 10")]
    [InlineData(64, 64, "chunk overlap of 64")]
    public void Invalid_chunk_settings_are_an_error(int size, int overlap, string expected)
    {
        var error = BuildError(m => m.Entity<Product>()
            .HasRag(p => p.Description, r => r.Dimensions(3).ChunkSize(size).ChunkOverlap(overlap)));

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void An_unmapped_column_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().Ignore(p => p.Description);
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
        });

        Assert.Contains("'Description' on entity 'Product' is not a mapped column", error.Message);
    }

    [Fact]
    public void Two_entities_with_the_same_type_name_are_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Other.Product>().ToTable("OtherProducts").HasRag(p => p.Description, r => r.Dimensions(3));
        });

        Assert.Contains("ProductRagChunk", error.Message);
    }

    [Fact]
    public void A_column_expression_that_is_not_a_property_is_an_error()
    {
        using var context = new ModelContext(m => m.Entity<Product>()
            .HasRag(p => p.Description!.Trim(), r => r.Dimensions(3)));

        Assert.Throws<ArgumentException>(() => context.Model);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void An_empty_text_search_language_is_an_error(string language)
    {
        using var context = new ModelContext(m => m.Entity<Product>()
            .HasRag(p => p.Description, r => r.Dimensions(3).TextSearchLanguage(language)));

        Assert.Throws<ArgumentException>(() => context.Model);
    }

    // TPC creates no table that holds every row of a type with derived types, so EF leaves the foreign key out.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_tpc_base_type_is_an_error(bool strategySetAfterHasRag)
    {
        var error = BuildError(m =>
        {
            m.Entity<Book>();
            if (!strategySetAfterHasRag)
            {
                m.Entity<Item>().UseTpcMappingStrategy();
            }

            m.Entity<Item>().HasRag(i => i.Summary, r => r.Dimensions(3));

            if (strategySetAfterHasRag)
            {
                m.Entity<Item>().UseTpcMappingStrategy();
            }
        });

        AssertTpcError(error, "Item");
    }

    [Fact]
    public void A_derived_tpc_type_with_its_own_derived_types_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Item>().UseTpcMappingStrategy();
            m.Entity<Manual>();
            m.Entity<Book>().HasRag(b => b.Summary, r => r.Dimensions(3));
        });

        AssertTpcError(error, "Book");
    }

    [Fact]
    public void An_abstract_tpc_base_type_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Vehicle>().UseTpcMappingStrategy();
            m.Entity<Bike>();
            m.Entity<Vehicle>().HasRag(v => v.Summary, r => r.Dimensions(3));
        });

        AssertTpcError(error, "Vehicle");
    }

    [Fact]
    public void A_tpc_type_without_derived_types_has_a_foreign_key_to_its_table()
    {
        var script = Script(m =>
        {
            m.Entity<Item>().UseTpcMappingStrategy();
            m.Entity<Book>();
            m.Entity<Manual>().HasRag(x => x.Summary, r => r.Dimensions(3));
        });

        AssertForeignKeys(script, "Manual", references: "Manual");
    }

    [Theory]
    [InlineData("TPH", "Item")]
    [InlineData("TPH", "Item", "Book")]
    [InlineData("TPH", "Item", "Manual")]
    [InlineData("TPT", "Item")]
    [InlineData("TPT", "Book", "Book")]
    [InlineData("TPT", "Manual", "Manual")]
    public void Tph_and_tpt_types_have_a_foreign_key(string strategy, string table, string registered = "Item")
    {
        var script = Script(m =>
        {
            m.Entity<Item>();
            m.Entity<Book>();
            m.Entity<Manual>();
            _ = registered switch
            {
                "Book" => m.Entity<Book>().HasRag(b => b.Summary, r => r.Dimensions(3)).Metadata,
                "Manual" => m.Entity<Manual>().HasRag(x => x.Summary, r => r.Dimensions(3)).Metadata,
                _ => (object)m.Entity<Item>().HasRag(i => i.Summary, r => r.Dimensions(3)).Metadata,
            };
            if (strategy == "TPT")
            {
                m.Entity<Item>().UseTptMappingStrategy();
            }
        });

        AssertForeignKeys(script, registered, references: table);
    }

    [Theory]
    [InlineData("view")]
    [InlineData("query")]
    [InlineData("none")]
    public void An_entity_without_a_table_is_an_error(string mappedTo)
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));

            // After HasRag, so that the check cannot rely on what HasRag saw.
            _ = mappedTo switch
            {
                "view" => m.Entity<Product>().ToView("ProductView"),
                "query" => m.Entity<Product>().ToSqlQuery("SELECT 1"),
                _ => m.Entity<Product>().ToTable((string?)null),
            };
        });

        Assert.Contains("'Product' is not mapped to a table", error.Message);
    }

    [Fact]
    public void An_entity_removed_from_the_model_after_HasRag_is_an_error()
    {
        var error = BuildError(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Ignore<Product>();
        });

        Assert.Contains("'Product'", error.Message);
        Assert.Contains("removed from the model after HasRag", error.Message);
    }

    private static void AssertTpcError(InvalidOperationException error, string entity)
    {
        Assert.Contains($"'{entity}'", error.Message);
        Assert.Contains("TPC", error.Message);
        Assert.Contains("foreign key", error.Message);
    }

    private static void AssertForeignKeys(string script, string entity, string references)
    {
        foreach (var table in new[] { $"{entity}RagChunks", $"{entity}RagState" })
        {
            Assert.Matches(
                $"CONSTRAINT \"FK_{table}_\\w+_SourceKey\" FOREIGN KEY \\(\"SourceKey\"\\) "
                    + $"REFERENCES \"{references}\" \\(\"Id\"\\) ON DELETE CASCADE",
                script);
        }
    }

    private static string Script(Action<ModelBuilder> configure)
    {
        using var context = new ModelContext(configure);

        return context.Database.GenerateCreateScript();
    }

    private static InvalidOperationException BuildError(Action<ModelBuilder> configure)
    {
        using var context = new ModelContext(configure);

        return Assert.Throws<InvalidOperationException>(() => context.Model);
    }
}