using EFCore.Rag.Postgres.Internal.Embedding;
using EFCore.Rag.Postgres.Internal.Model;
using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.Internal.Search;

// Scoped. It opens no scope of its own, so that the caller's DbContext and its query filters are used.
internal sealed class RagRetriever(
    RagRegistration registration,
    RagEmbedder embedder,
    IServiceProvider services) : IRagRetriever
{
    public async Task<IReadOnlyList<RagSearchHit>> SearchAsync<TEntity>(
        string query,
        RagSearchOptions<TEntity>? options = null,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        options ??= new RagSearchOptions<TEntity>();

        var context = (DbContext)services.GetRequiredService(registration.ContextType);
        var source = FindSource(context, typeof(TEntity));

        // UseRag registers the check of the compiled query. It is missing with UseInternalServiceProvider.
        if (!context.GetService<IEnumerable<IInterceptor>>().OfType<RagSearchGuard>().Any())
        {
            throw new InvalidOperationException(
                $"Search needs UseRag on '{registration.ContextType.Name}', which also checks that a search keeps "
                + "the query filters. EF Core does not apply it with UseInternalServiceProvider, which is not "
                + "supported.");
        }

        // A direct call is rejected before the question is sent anywhere.
        if (options.Filter is not null)
        {
            RagSearchGuard.ThrowIfIgnoresQueryFilters(options.Filter);
        }

        var modelName = embedder.ModelName;
        var vector = await embedder.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);
        var dimensions = RagEntitySettings.Read(source).Dimensions;
        if (vector.Length != dimensions)
        {
            throw new InvalidOperationException(
                $"The embedding model returned a vector with {vector.Length} dimensions, but RAG on entity "
                + $"'{source.ShortName()}' is configured with Dimensions({dimensions}).");
        }

        var hits = await Create<TEntity>(context, source)
            .RunAsync(vector, modelName, options.Count, options.Filter, cancellationToken)
            .ConfigureAwait(false);

        // Applied here rather than in SQL, so that a high minimum does not cause a long index scan.
        return options.MinimumScore is { } minimum ? [.. hits.Where(hit => hit.Score >= minimum)] : hits;
    }

    private IEntityType FindSource(DbContext context, Type entityClrType)
    {
        var sources = RagEntitySettings.RegisteredTypes(context.Model)
            .Where(source => source.ClrType == entityClrType)
            .ToList();

        return sources.Count switch
        {
            1 => sources[0],
            0 => throw new InvalidOperationException(
                $"Entity '{entityClrType.Name}' is not registered for RAG in '{registration.ContextType.Name}'. "
                + "Register it with HasRag."),
            _ => throw new InvalidOperationException(
                $"'{entityClrType.Name}' is registered for RAG as several shared-type entities, so a search cannot "
                + "tell which one is meant."),
        };
    }

    // The key type is only known from the model.
    private static RagEntitySearch<TEntity> Create<TEntity>(DbContext context, IEntityType source)
        where TEntity : class
    {
        var type = typeof(RagEntitySearch<,>).MakeGenericType(
            typeof(TEntity), source.FindPrimaryKey()!.Properties[0].ClrType);

        return (RagEntitySearch<TEntity>)Activator.CreateInstance(type, context, source)!;
    }
}