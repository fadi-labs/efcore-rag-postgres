using EFCore.Rag.Postgres.Internal.Model;

using Microsoft.EntityFrameworkCore;

namespace EFCore.Rag.Postgres.Tests;

public class RagEntitySettingsTests
{
    [Fact]
    public void The_values_given_to_HasRag_are_read_back()
    {
        using var context = new ModelContext(m => m.Entity<Product>().HasRag(
            p => p.Description, r => r.Dimensions(1536).ChunkSize(200).ChunkOverlap(20)));

        var settings = RagEntitySettings.Read(context.Model.FindEntityType(typeof(Product))!);

        Assert.Equal(new RagEntitySettings("Description", 1536, 200, 20), settings);
    }

    // CHK-2: 512 tokens with 64 of overlap.
    [Fact]
    public void Chunk_settings_that_were_not_given_read_back_as_the_defaults()
    {
        using var context = new ModelContext(m => m.Entity<Product>().HasRag(p => p.Name, r => r.Dimensions(3)));

        var settings = RagEntitySettings.Read(context.Model.FindEntityType(typeof(Product))!);

        Assert.Equal(new RagEntitySettings("Name", 3, 512, 64), settings);
    }

    [Fact]
    public void Only_entities_with_HasRag_are_registered()
    {
        using var context = new ModelContext(m =>
        {
            m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            m.Entity<Article>();
        });

        var registered = RagEntitySettings.RegisteredTypes(context.Model);

        Assert.Equal([typeof(Product)], registered.Select(entityType => entityType.ClrType));
        Assert.Null(RagEntitySettings.FindColumn(context.Model.FindEntityType(typeof(Article))!));
    }
}