using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EFCore.Rag.Postgres.Internal;

// Compares the model's vector size with the configured dimensions (REG-4). A host runs it at startup;
// without one, or when the provider could not be reached then, the indexer runs it before it writes.
// One generator serves every entity, so all of them need the same dimensions for now (ADR 0002).
internal sealed partial class RagStartupCheck(
    RagRegistration registration,
    RagEmbedder embedder,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<RagStartupCheck> logger) : IHostedService
{
    private const string Probe = "dimensions";

    // How long startup waits for the provider.
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);

    private volatile bool _passed;

    public static IEnumerable<IEntityType> RegisteredTypes(IModel model)
        => model.GetEntityTypes()
            .Where(entityType => entityType.FindAnnotation(RagAnnotationNames.Column) is not null);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        List<IEntityType> sources;
        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = (DbContext)scope.ServiceProvider.GetRequiredService(registration.ContextType);
            sources = [.. RegisteredTypes(context.Model)];
        }

        if (sources.Count == 0)
        {
            return;
        }

        CheckOneSize(sources);

        // Outside the try: a missing generator is a configuration error and stops startup.
        _ = embedder.Generator;

        int size;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            // Waiting with a timeout also covers a generator that ignores the token.
            size = await ProbeAsync(probe.Token)
                .WaitAsync(StartupTimeout, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Ends the request that timed out.
            await probe.CancelAsync().ConfigureAwait(false);
            LogNotChecked(logger, exception);
            return;
        }

        Verify(sources, size);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task EnsureCheckedAsync(IModel model, CancellationToken cancellationToken)
    {
        if (!_passed)
        {
            List<IEntityType> sources = [.. RegisteredTypes(model)];
            CheckOneSize(sources);
            Verify(sources, await ProbeAsync(cancellationToken).ConfigureAwait(false));
        }
    }

    private async Task<int> ProbeAsync(CancellationToken cancellationToken)
        => (await embedder.EmbedDocumentsAsync([Probe], cancellationToken).ConfigureAwait(false))[0].Length;

    private static void CheckOneSize(List<IEntityType> sources)
    {
        if (sources.Select(Dimensions).Distinct().Count() > 1)
        {
            var sizes = string.Join(", ", sources.Select(source => $"'{source.ShortName()}' has {Dimensions(source)}"));
            throw new InvalidOperationException(
                "Indexing needs the same Dimensions for every entity registered for RAG in one DbContext, "
                + $"but {sizes}.");
        }
    }

    private static int Dimensions(IEntityType source) => (int)source[RagAnnotationNames.Dimensions]!;

    private void Verify(IEnumerable<IEntityType> sources, int size)
    {
        foreach (var source in sources)
        {
            var dimensions = Dimensions(source);
            if (dimensions != size)
            {
                throw new InvalidOperationException(
                    $"The embedding model returns vectors with {size} dimensions, but RAG on entity "
                    + $"'{source.ShortName()}' is configured with Dimensions({dimensions}).");
            }
        }

        _passed = true;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Could not check the vector size of the embedding model at startup. The next indexing call checks it.")]
    private static partial void LogNotChecked(ILogger logger, Exception exception);
}