using EFCore.Rag.Postgres.Internal.Embedding;
using EFCore.Rag.Postgres.Internal.Model;
using EFCore.Rag.Postgres.Internal.Setup;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.Internal.Indexing;

internal sealed class RagIndexer(
    RagRegistration registration,
    RagEmbedder embedder,
    RagStartupCheck check,
    IServiceScopeFactory scopeFactory) : IRagIndexer
{
    public Task<RagIndexResult> IndexAsync<TEntity>(CancellationToken cancellationToken = default)
        where TEntity : class
        => RunAsync(typeof(TEntity), cancellationToken);

    public Task<RagIndexResult> IndexAsync(CancellationToken cancellationToken = default)
        => RunAsync(null, cancellationToken);

    private async Task<RagIndexResult> RunAsync(Type? entityClrType, CancellationToken cancellationToken)
    {
        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = (DbContext)scope.ServiceProvider.GetRequiredService(registration.ContextType);
            var sources = RagEntitySettings.RegisteredTypes(context.Model)
                .Where(source => entityClrType is null || source.ClrType == entityClrType)
                .ToList();
            if (entityClrType is not null && sources.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Entity '{entityClrType.Name}' is not registered for RAG in '{registration.ContextType.Name}'. "
                    + "Register it with HasRag.");
            }

            var modelName = embedder.ModelName;
            await check.EnsureCheckedAsync(context.Model, cancellationToken).ConfigureAwait(false);

            var indexed = 0;
            var unchanged = 0;
            var skipped = 0;
            foreach (var source in sources)
            {
                var result = await Create(context, source, modelName).RunAsync(cancellationToken).ConfigureAwait(false);
                indexed += result.Indexed;
                unchanged += result.Unchanged;
                skipped += result.Skipped;
            }

            return new RagIndexResult(indexed, unchanged, skipped);
        }
    }

    // The entity and key types are only known from the model.
    private RagEntityIndexer Create(DbContext context, IEntityType source, string modelName)
    {
        var type = typeof(RagEntityIndexer<,>).MakeGenericType(
            source.ClrType, source.FindPrimaryKey()!.Properties[0].ClrType);

        return (RagEntityIndexer)Activator.CreateInstance(type, context, source, embedder, modelName)!;
    }
}