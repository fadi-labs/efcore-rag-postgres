using EFCore.Rag.Postgres;
using EFCore.Rag.Postgres.Internal.Embedding;
using EFCore.Rag.Postgres.Internal.Indexing;
using EFCore.Rag.Postgres.Internal.Search;
using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Adds RAG services to an application.
/// </summary>
public static class RagServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="IRagIndexer"/> and the scoped <see cref="IRagRetriever"/> for a <see cref="DbContext"/> that is
    /// registered with dependency injection, and applies <c>UseRag</c> to its options. When a host starts, it embeds one fixed word and fails if the
    /// vector size differs from the configured dimensions. Startup waits 10 seconds for the provider, then logs a
    /// warning and continues. All registered entities need the same dimensions. Call
    /// <see cref="RagBuilder.UseEmbeddingGenerator"/> on the result to choose the model.
    /// </summary>
    /// <typeparam name="TContext">
    /// The context type. Its options must be configured with <c>UseNpgsql</c>. One context per application is supported.
    /// </typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>A builder that configures the embedding model.</returns>
    /// <exception cref="InvalidOperationException">RAG was already added for another context type.</exception>
    public static RagBuilder AddEFCoreRag<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        var existing = services
            .Select(service => service.ServiceType == typeof(RagRegistration)
                ? service.ImplementationInstance as RagRegistration
                : null)
            .FirstOrDefault(registration => registration is not null);
        if (existing is not null)
        {
            return existing.ContextType == typeof(TContext)
                ? new RagBuilder(existing)
                : throw new InvalidOperationException(
                    $"RAG was already added for '{existing.ContextType.Name}', so it cannot also be added for "
                    + $"'{typeof(TContext).Name}'. One DbContext per application is supported.");
        }

        var added = new RagRegistration(typeof(TContext));
        services.AddSingleton(added);

        // Runs for the application's own registration of the context, whether that comes before or after this call.
        services.ConfigureDbContext<TContext>(options => options.UseNpgsql(npgsql => npgsql.UseRag()));

        services.TryAddSingleton<RagEmbedder>();
        services.TryAddSingleton(provider => new RagStartupCheck(
            provider.GetRequiredService<RagRegistration>(),
            provider.GetRequiredService<RagEmbedder>(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetService<ILogger<RagStartupCheck>>() ?? NullLogger<RagStartupCheck>.Instance));
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<RagStartupCheck>());
        services.TryAddSingleton<IRagIndexer, RagIndexer>();
        // Scoped, so that a search uses the caller's DbContext and the tenant of its query filters.
        services.TryAddScoped<IRagRetriever, RagRetriever>();

        return new RagBuilder(added);
    }
}