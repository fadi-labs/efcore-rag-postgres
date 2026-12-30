using System.Reflection;

using Microsoft.EntityFrameworkCore;

namespace EFCore.Rag.Postgres.IntegrationTests;

public class Product
{
    public int Id { get; set; }

    public int TenantId { get; set; }

    public string? Description { get; set; }

    public bool Deleted { get; set; }
}

public class Article
{
    public Guid Id { get; set; }

    public string Body { get; set; } = "";
}

// The same context before and after the application adds RAG. Migrations belong to a context type,
// so both states must be one class.
public class ShopContext(
    string connectionString,
    bool withRag = true,
    Assembly? migrations = null,
    bool productsInSales = false) : DbContext
{
    public DbSet<Product> Products => Set<Product>();

    public DbSet<Article> Articles => Set<Article>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder
            .UseNpgsql(connectionString, npgsql =>
            {
                if (withRag)
                {
                    npgsql.UseRag();
                }

                if (migrations is not null)
                {
                    npgsql.MigrationsAssembly(migrations);
                }
            })
            .EnableServiceProviderCaching(false);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Product>().HasQueryFilter(p => !p.Deleted);
        modelBuilder.Entity<Article>();

        if (withRag)
        {
            // The default language and vector column, then another language and a halfvec column.
            modelBuilder.Entity<Product>().HasRag(p => p.Description, rag => rag.Dimensions(2000));
            modelBuilder.Entity<Article>()
                .HasRag(a => a.Body, rag => rag.Dimensions(2001).TextSearchLanguage("german"));
        }

        // After HasRag on purpose: the RAG tables must still follow the source table.
        if (productsInSales)
        {
            modelBuilder.Entity<Product>().ToTable("Products", "sales");
        }
    }
}