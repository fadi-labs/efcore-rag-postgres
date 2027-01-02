using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.IntegrationTests;

// One table per kind of key: int, Guid, string with renamed columns, and a strongly typed id with a converter.
public class Note
{
    public int Id { get; set; }

    public int TenantId { get; set; }

    public string? Text { get; set; }

    public bool Deleted { get; set; }
}

public class Page
{
    public Guid Id { get; set; }

    public string Text { get; set; } = "";
}

public class Code
{
    public string Id { get; set; } = "";

    public string Text { get; set; } = "";
}

// A binary key: two arrays with the same bytes are different objects in .NET.
public class Blob
{
    public byte[] Id { get; set; } = [];

    public string Text { get; set; } = "";
}

// A derived type in its own table (TPT).
public class Device
{
    public int Id { get; set; }
}

public class Gadget : Device
{
    public string Text { get; set; } = "";
}

public readonly record struct TicketId(int Value);

public class Ticket
{
    public TicketId Id { get; set; }

    public string Text { get; set; } = "";
}

public sealed record IndexSettings(int Dimensions = 3, int ChunkSize = 512, int ChunkOverlap = 64, int Tenant = 1);

public class IndexContext(DbContextOptions<IndexContext> options, IndexSettings settings) : DbContext(options)
{
    public IndexSettings Settings { get; } = settings;

    // The signed-in tenant of one context, so that two scopes of one host can be two tenants.
    public int Tenant { get; set; } = settings.Tenant;

    public DbSet<Note> Notes => Set<Note>();

    public DbSet<Page> Pages => Set<Page>();

    public DbSet<Code> Codes => Set<Code>();

    public DbSet<Ticket> Tickets => Set<Ticket>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Note>().HasQueryFilter(n => n.TenantId == Tenant && !n.Deleted);
        modelBuilder.Entity<Code>(code =>
        {
            code.ToTable("codes");
            code.Property(c => c.Id).HasColumnName("code_id");
            code.Property(c => c.Text).HasColumnName("body_text");
        });
        modelBuilder.Entity<Ticket>().Property(t => t.Id)
            .HasConversion(id => id.Value, value => new TicketId(value))
            .ValueGeneratedNever();

        modelBuilder.Entity<Device>().UseTptMappingStrategy();

        modelBuilder.Entity<Blob>().Property(b => b.Id).ValueGeneratedNever();

        modelBuilder.Entity<Note>().HasRag(n => n.Text, Configure);
        modelBuilder.Entity<Blob>().HasRag(b => b.Text, Configure);
        modelBuilder.Entity<Gadget>().HasRag(g => g.Text, Configure);
        modelBuilder.Entity<Page>().HasRag(p => p.Text, Configure);
        modelBuilder.Entity<Code>().HasRag(c => c.Text, Configure);
        modelBuilder.Entity<Ticket>().HasRag(t => t.Text, Configure);
    }

    private void Configure(RagOptionsBuilder rag)
        => rag.Dimensions(Settings.Dimensions).ChunkSize(Settings.ChunkSize).ChunkOverlap(Settings.ChunkOverlap);
}

// The model depends on the settings, so they are part of its cache key.
public class IndexModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) => (((IndexContext)context).Settings, designTime);
}

// A console-style host: a service collection, without ASP.NET Core or a generic host.
internal static class IndexHost
{
    public static ServiceProvider Create(
        string database,
        FakeEmbeddingGenerator generator,
        IndexSettings? settings = null,
        Action<RagEmbeddingOptions>? configure = null,
        bool retryOnFailure = false,
        IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings ?? new IndexSettings());
        services.AddDbContext<IndexContext>(options =>
        {
            Configure(options, database, retryOnFailure);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });
        services.AddEFCoreRag<IndexContext>().UseEmbeddingGenerator(generator, configure);

        return services.BuildServiceProvider(validateScopes: true);
    }

    // Without UseRag: AddEFCoreRag applies it.
    public static void Configure(DbContextOptionsBuilder options, string database, bool retryOnFailure = false)
        => options
            .UseNpgsql(database, npgsql =>
            {
                if (retryOnFailure)
                {
                    npgsql.EnableRetryOnFailure();
                }
            })
            .ReplaceService<IModelCacheKeyFactory, IndexModelCacheKeyFactory>();

    public static Task<RagIndexResult> IndexAsync(this ServiceProvider host)
        => host.GetRequiredService<IRagIndexer>().IndexAsync();

    // Searches in a scope of its own, as a request of one tenant.
    public static async Task<IReadOnlyList<RagSearchHit>> SearchAsync<TEntity>(
        this ServiceProvider host,
        string question,
        RagSearchOptions<TEntity>? options = null,
        int tenant = 1)
        where TEntity : class
    {
        await using var scope = host.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IndexContext>().Tenant = tenant;
        return await scope.ServiceProvider.GetRequiredService<IRagRetriever>().SearchAsync(question, options);
    }

    public static async Task InContextAsync(this ServiceProvider host, Func<IndexContext, Task> action)
    {
        await using var scope = host.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<IndexContext>());
    }

    public static Task CreateTablesAsync(this ServiceProvider host)
        => host.InContextAsync(context => context.CreateTablesAsync());

    // Not EnsureCreated, which creates nothing when another schema of the database already has tables.
    public static Task CreateTablesAsync(this DbContext context)
        => context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

    public static Task AddAsync(this ServiceProvider host, params object[] entities)
        => host.InContextAsync(async context =>
        {
            context.AddRange(entities);
            await context.SaveChangesAsync();
        });
}