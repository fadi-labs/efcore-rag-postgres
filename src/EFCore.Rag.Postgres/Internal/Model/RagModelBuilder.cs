using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

using Pgvector;

namespace EFCore.Rag.Postgres.Internal.Model;

// Adds the tables of ADR 0002 to the model.
internal static class RagModelBuilder
{
    // pgvector cannot index a vector column above 2,000 dimensions, or a halfvec column above 4,000.
    private const int MaxVectorDimensions = 2000;
    private const int MaxHalfVectorDimensions = 4000;

    private const string ChunkSuffix = "RagChunk";

    public static void Add(IMutableEntityType source, string column, RagOptionsBuilder options)
    {
        var sourceName = source.ShortName();

        // Without UseRag, the pgvector version check and RagModelConvention would be skipped silently.
        if (source.Model.FindAnnotation(RagAnnotationNames.UseRag) is null)
        {
            throw new InvalidOperationException(
                $"HasRag on entity '{sourceName}' needs UseRag. Call it inside UseNpgsql: "
                + "UseNpgsql(connectionString, o => o.UseRag()). EF Core does not apply UseRag automatically with UseInternalServiceProvider, which is not supported.");
        }

        if (RagEntitySettings.FindColumn(source) is { } existing)
        {
            throw new InvalidOperationException(
                $"Entity '{sourceName}' already has the RAG column '{existing}'. An entity can have only one RAG column.");
        }

        if (source.FindProperty(column) is null)
        {
            throw new InvalidOperationException(
                $"'{column}' on entity '{sourceName}' is not a mapped column, so it cannot be used for RAG.");
        }

        var key = source.FindPrimaryKey()
            ?? throw new InvalidOperationException(
                $"Entity '{sourceName}' has no primary key. RAG needs a primary key with one column, configured before HasRag.");

        if (key.Properties.Count != 1)
        {
            throw new InvalidOperationException(
                $"Entity '{sourceName}' has a composite primary key. RAG supports only a primary key with one column.");
        }

        var dimensions = options.VectorDimensions
            ?? throw new InvalidOperationException(
                $"RAG on entity '{sourceName}' needs the vector size. Set it with Dimensions.");

        if (dimensions is < 1 or > MaxHalfVectorDimensions)
        {
            throw new InvalidOperationException(
                $"RAG on entity '{sourceName}' has {dimensions} dimensions. The supported range is 1 to {MaxHalfVectorDimensions}.");
        }

        if (options.ChunkTokens < 1)
        {
            throw new InvalidOperationException(
                $"RAG on entity '{sourceName}' has a chunk size of {options.ChunkTokens} tokens. It must be at least 1.");
        }

        if (options.OverlapTokens < 0 || options.OverlapTokens >= options.ChunkTokens)
        {
            throw new InvalidOperationException(
                $"RAG on entity '{sourceName}' has a chunk overlap of {options.OverlapTokens} tokens. "
                + $"It must be from 0 to below the chunk size of {options.ChunkTokens}.");
        }

        var model = source.Model;
        var chunkName = ChunkName(source);
        var stateName = StateName(source);

        if (model.FindEntityType(chunkName) is not null || model.FindEntityType(stateName) is not null)
        {
            throw new InvalidOperationException(
                $"Entity '{source.Name}' cannot be registered for RAG, because the model already has '{chunkName}' or '{stateName}'. "
                + "Entities registered for RAG need different type names.");
        }

        PostgresExtension.GetOrAddPostgresExtension(model, null, "vector", null);

        AddChunkTable(model, source, key, chunkName, dimensions, options.Language);
        AddStateTable(model, source, key, stateName);

        source.SetAnnotation(RagAnnotationNames.Column, column);
        source.SetAnnotation(RagAnnotationNames.Dimensions, dimensions);
        source.SetAnnotation(RagAnnotationNames.ChunkSize, options.ChunkTokens);
        source.SetAnnotation(RagAnnotationNames.ChunkOverlap, options.OverlapTokens);
    }

    // The reverse of the chunk entity's name, for when the source entity is no longer in the model.
    public static string SourceName(IReadOnlyEntityType chunk) => chunk.Name[..^ChunkSuffix.Length];

    public static string ChunkName(IReadOnlyEntityType source) => source.ShortName() + ChunkSuffix;

    public static string StateName(IReadOnlyEntityType source) => source.ShortName() + "RagState";

    private static void AddChunkTable(
        IMutableModel model,
        IMutableEntityType source,
        IMutableKey sourceKey,
        string name,
        int dimensions,
        string language)
    {
        var chunk = model.AddEntityType(name, typeof(Dictionary<string, object>));
        chunk.SetTableName(name + "s");
        chunk.SetAnnotation(RagAnnotationNames.ChunkTable, true);

        var key = AddRequired(chunk, RagColumnNames.SourceKey, sourceKey.Properties[0].ClrType);
        var modelName = AddRequired(chunk, RagColumnNames.Model, typeof(string));
        var position = chunk.AddIndexerProperty(RagColumnNames.Position, typeof(int));
        var text = AddRequired(chunk, RagColumnNames.Text, typeof(string));

        var half = dimensions > MaxVectorDimensions;
        var embedding = AddRequired(chunk, RagColumnNames.Embedding, half ? typeof(HalfVector) : typeof(Vector));
        embedding.SetColumnType($"{(half ? "halfvec" : "vector")}({dimensions})");

        chunk.SetPrimaryKey([key, modelName, position]);
        AddSourceForeignKey(chunk, key, source, sourceKey);

        var vectorIndex = chunk.AddIndex(embedding);
        vectorIndex.SetMethod("hnsw");
        // An array, not a collection expression: "migrations add" cannot write the compiler's own list types.
        vectorIndex.SetOperators(new[] { half ? "halfvec_cosine_ops" : "vector_cosine_ops" });

        var textIndex = chunk.AddIndex(text);
        textIndex.SetMethod("gin");
        textIndex.SetTsVectorConfig(language);
    }

    private static void AddStateTable(
        IMutableModel model,
        IMutableEntityType source,
        IMutableKey sourceKey,
        string name)
    {
        var state = model.AddEntityType(name, typeof(Dictionary<string, object>));
        state.SetTableName(name);

        var key = AddRequired(state, RagColumnNames.SourceKey, sourceKey.Properties[0].ClrType);
        var status = state.AddIndexerProperty(RagColumnNames.Status, typeof(int));
        state.AddIndexerProperty(RagColumnNames.ContentHash, typeof(string));
        state.AddIndexerProperty(RagColumnNames.Model, typeof(string));
        state.AddIndexerProperty(RagColumnNames.Attempts, typeof(int));
        var nextAttemptAt = state.AddIndexerProperty(RagColumnNames.NextAttemptAt, typeof(DateTimeOffset?));
        state.AddIndexerProperty(RagColumnNames.LastError, typeof(string));
        state.AddIndexerProperty(RagColumnNames.ClaimedUntil, typeof(DateTimeOffset?));
        state.AddIndexerProperty(RagColumnNames.UpdatedAt, typeof(DateTimeOffset));

        state.SetPrimaryKey([key]);
        AddSourceForeignKey(state, key, source, sourceKey);
        state.AddIndex([status, nextAttemptAt]);
    }

    private static IMutableProperty AddRequired(IMutableEntityType entityType, string name, Type type)
    {
        var property = entityType.AddIndexerProperty(name, type);
        property.IsNullable = false;
        return property;
    }

    // ON DELETE CASCADE, so that deletes made with raw SQL also remove the rows.
    private static void AddSourceForeignKey(
        IMutableEntityType entityType,
        IMutableProperty property,
        IMutableEntityType source,
        IMutableKey sourceKey)
    {
        var foreignKey = entityType.AddForeignKey(property, sourceKey, source);
        foreignKey.DeleteBehavior = DeleteBehavior.Cascade;
    }
}