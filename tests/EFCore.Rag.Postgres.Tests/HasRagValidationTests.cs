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

    private static InvalidOperationException BuildError(Action<ModelBuilder> configure)
    {
        using var context = new ModelContext(configure);

        return Assert.Throws<InvalidOperationException>(() => context.Model);
    }
}