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

    // Builds a model for one test. The connection string is never used to connect.
    internal sealed class ModelContext(Action<ModelBuilder> configure, bool useRag = true) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseNpgsql("Host=unused", npgsql =>
                {
                    if (useRag)
                    {
                        npgsql.UseRag();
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