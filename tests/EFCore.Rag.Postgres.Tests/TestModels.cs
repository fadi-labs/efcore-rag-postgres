using Microsoft.EntityFrameworkCore;

namespace EFCore.Rag.Postgres.Tests
{
    internal sealed class Product
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";

        public string? Description { get; set; }
    }

    internal sealed class Article
    {
        public Guid Id { get; set; }

        public string Body { get; set; } = "";
    }

    internal sealed class Document
    {
        public string Code { get; set; } = "";

        public string Body { get; set; } = "";
    }

    // An application table with its own foreign key.
    internal sealed class Review
    {
        public int Id { get; set; }

        public int ProductId { get; set; }
    }

    // A three-level hierarchy, for the inheritance mapping strategies.
    internal class Item
    {
        public int Id { get; set; }

        public string? Summary { get; set; }
    }

    internal class Book : Item
    {
    }

    internal sealed class Manual : Book
    {
    }

    internal abstract class Vehicle
    {
        public int Id { get; set; }

        public string? Summary { get; set; }
    }

    internal sealed class Bike : Vehicle
    {
    }

    // Builds a model for one test. The connection string is never used to connect.
    internal sealed class ModelContext(Action<ModelBuilder> configure, bool useRag = true, bool useVector = false)
        : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseNpgsql("Host=unused", npgsql =>
                {
                    if (useRag)
                    {
                        npgsql.UseRag();
                    }

                    // An application that already uses vectors calls this itself.
                    if (useVector)
                    {
                        npgsql.UseVector();
                    }
                })
                // Without this, EF would reuse the model of the first test that used this context type.
                .EnableServiceProviderCaching(false);

        protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
    }
}

namespace EFCore.Rag.Postgres.Tests.Other
{
    internal sealed class Product
    {
        public int Id { get; set; }

        public string? Description { get; set; }
    }
}