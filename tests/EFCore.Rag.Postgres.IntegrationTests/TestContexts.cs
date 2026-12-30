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

// Registers two columns of one entity, which is an error.
public class TwoColumnContext(string connectionString) : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder
            .UseNpgsql(connectionString, npgsql => npgsql.UseRag())
            .EnableServiceProviderCaching(false);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Manual>().HasRag(m => m.Title, rag => rag.Dimensions(3));
        modelBuilder.Entity<Manual>().HasRag(m => m.Body, rag => rag.Dimensions(3));
    }
}

public class Manual
{
    public int Id { get; set; }

    public string Title { get; set; } = "";

    public string Body { get; set; } = "";
}

// The same context before and after the application adds RAG. Migrations belong to a context type,
// so both states must be one class.
public class ShopContext(
    string connectionString,
    bool withRag = true,
    Assembly? migrations = null,
    bool productsInSales = false,
    bool vectorWithoutRag = false,
    bool restrictForeignKeys = false) : DbContext
{
    public DbSet<Product> Products => Set<Product>();

    public DbSet<Article> Articles => Set<Article>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder
            .UseNpgsql(connectionString, npgsql =>
            {
                if (withRag)
                {
                    if (vectorWithoutRag)
                    {
                        npgsql.UseVector();
                    }
                    else
                    {
                        npgsql.UseRag();
                    }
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

        if (restrictForeignKeys)
        {
            foreach (var foreignKey in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()))
            {
                foreignKey.DeleteBehavior = DeleteBehavior.Restrict;
            }
        }
    }
}