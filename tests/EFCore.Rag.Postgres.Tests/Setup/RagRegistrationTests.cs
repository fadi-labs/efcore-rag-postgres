using System.Text.Json;

using EFCore.Rag.Postgres.Internal.Model;
using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.Tests;

public class RagRegistrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AddEFCoreRag_applies_UseRag_and_keeps_the_application_setup(bool ragFirst, bool applicationCallsUseRag)
    {
        var services = new ServiceCollection();
        void AddContext() => services.AddDbContext<ShopContext>(options => options
            .UseNpgsql(ShopContext.ConnectionString, npgsql =>
            {
                npgsql.CommandTimeout(17);
                if (applicationCallsUseRag)
                {
                    npgsql.UseRag();
                }
            })
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));

        if (ragFirst)
        {
            services.AddEFCoreRag<ShopContext>();
            AddContext();
        }
        else
        {
            AddContext();
            services.AddEFCoreRag<ShopContext>();
        }

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();

        // Building the model fails without UseRag.
        Assert.NotNull(context.Model.FindEntityType("ProductRagChunk"));
        Assert.Equal(ShopContext.ConnectionString, context.Database.GetConnectionString());
        Assert.Equal(17, context.Database.GetCommandTimeout());
        Assert.Equal(QueryTrackingBehavior.NoTracking, context.ChangeTracker.QueryTrackingBehavior);
        Assert.Single(context.GetService<IDbContextOptions>().Extensions, e => e is RagOptionsExtension);
    }

    [Fact]
    public void Chunk_settings_default_to_512_and_64_and_are_in_the_runtime_model()
    {
        using var context = new ModelContext(m => m.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3)));

        var product = context.Model.FindEntityType(typeof(Product))!;

        Assert.Equal(512, product[RagAnnotationNames.ChunkSize]);
        Assert.Equal(64, product[RagAnnotationNames.ChunkOverlap]);
        Assert.Equal(3, product[RagAnnotationNames.Dimensions]);
    }

    [Fact]
    public void Chunk_settings_can_be_changed()
    {
        using var context = new ModelContext(m => m.Entity<Product>()
            .HasRag(p => p.Description, r => r.Dimensions(3).ChunkSize(200).ChunkOverlap(0)));

        var product = context.Model.FindEntityType(typeof(Product))!;

        Assert.Equal(200, product[RagAnnotationNames.ChunkSize]);
        Assert.Equal(0, product[RagAnnotationNames.ChunkOverlap]);
    }

    [Fact]
    public void Adding_rag_for_a_second_context_is_an_error()
    {
        var services = new ServiceCollection();
        services.AddEFCoreRag<ShopContext>();
        services.AddEFCoreRag<ShopContext>();

        var error = Assert.Throws<InvalidOperationException>(() => services.AddEFCoreRag<OtherContext>());

        Assert.Contains("'ShopContext'", error.Message);
        Assert.Contains("'OtherContext'", error.Message);
        Assert.Single(services, s => s.ServiceType == typeof(IRagIndexer));
    }

    // Everything the package depends on, directly or through another package, as the build resolved it.
    [Fact]
    public void The_core_references_no_provider_sdk_or_data_ingestion_package()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "EFCore.Rag.Postgres.Tests.deps.json");
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var libraries = document.RootElement.GetProperty("targets").EnumerateObject().Single().Value
            .EnumerateObject()
            .ToDictionary(
                library => library.Name.Split('/')[0],
                library => library.Value.TryGetProperty("dependencies", out var dependencies)
                    ? dependencies.EnumerateObject().Select(d => d.Name).ToArray()
                    : []);

        var found = new HashSet<string>();
        var pending = new Stack<string>(["EFCore.Rag.Postgres"]);
        while (pending.TryPop(out var name))
        {
            foreach (var dependency in libraries[name].Where(found.Add))
            {
                pending.Push(dependency);
            }
        }

        Assert.Contains("Microsoft.Extensions.AI.Abstractions", found);
        Assert.DoesNotContain(found, name => new[]
            {
                "DataIngestion", "OpenAI", "Azure", "Ollama", "Anthropic", "Cohere", "Mistral", "Bedrock", "Google",
                "SemanticKernel",
            }
            .Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase)));
    }

    private sealed class OtherContext(DbContextOptions<OtherContext> options) : DbContext(options);
}