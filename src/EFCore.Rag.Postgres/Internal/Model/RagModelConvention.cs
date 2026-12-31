using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace EFCore.Rag.Postgres.Internal.Model;

// Registered by UseRag. It marks the model before OnModelCreating, so that HasRag can tell that UseRag
// was called. It finishes what HasRag started after OnModelCreating: the source entity can be configured
// after HasRag, so its mapping, schema and key are only final then, and the application can change the
// RAG tables' foreign keys.
internal sealed class RagModelConvention : IConventionSetPlugin, IModelInitializedConvention, IModelFinalizingConvention
{
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        conventionSet.ModelInitializedConventions.Add(this);
        // First, so that EF's own finalizing conventions see the tables in their final schema.
        conventionSet.ModelFinalizingConventions.Insert(0, this);
        return conventionSet;
    }

    public void ProcessModelInitialized(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context)
        => modelBuilder.HasAnnotation(RagAnnotationNames.UseRag, true);

    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context)
    {
        var model = modelBuilder.Metadata;
        model.RemoveAnnotation(RagAnnotationNames.UseRag);

        var chunks = model.GetEntityTypes()
            .Where(entityType => entityType.FindAnnotation(RagAnnotationNames.ChunkTable) is not null)
            .ToList();

        foreach (var chunk in chunks)
        {
            // Removing the source entity, for example with Ignore, also removes the foreign keys to it.
            var foreignKey = chunk.GetForeignKeys().SingleOrDefault()
                ?? throw new InvalidOperationException(
                    $"Entity '{RagModelBuilder.SourceName(chunk)}' was removed from the model after HasRag. "
                    + "Remove the HasRag call, or keep the entity in the model.");
            var source = foreignKey.PrincipalEntityType;

            CheckForeignKeyIsCreated(source);
            CheckKey(source, foreignKey);

            var state = model.FindEntityType(RagModelBuilder.StateName(source))!;
            KeepCascade(foreignKey);
            KeepCascade(state.GetForeignKeys().Single());

            var schema = source.GetSchema();
            if (schema != model.GetDefaultSchema())
            {
                chunk.SetSchema(schema);
                state.SetSchema(schema);
            }
        }
    }

    // An application may set the delete behavior of every foreign key, for example to Restrict. That is
    // explicit configuration, which a convention's own setter cannot override, so the mutable one is used.
    private static void KeepCascade(IConventionForeignKey foreignKey)
        => ((IMutableForeignKey)foreignKey).DeleteBehavior = DeleteBehavior.Cascade;

    // EF silently leaves the database foreign key out in these cases. Deleted rows would then keep their
    // chunks, so they are rejected.
    private static void CheckForeignKeyIsCreated(IConventionEntityType source)
    {
        // Before the table check: an abstract TPC type has no table either.
        if (source.GetMappingStrategy() == RelationalAnnotationNames.TpcMappingStrategy
            && source.GetDirectlyDerivedTypes().Any())
        {
            throw new InvalidOperationException(
                $"Entity '{source.ShortName()}' cannot be registered for RAG. It uses TPC mapping and has derived types, "
                + "so no single table holds its rows and the database cannot have a foreign key to them.");
        }

        if (source.GetTableName() is null)
        {
            throw new InvalidOperationException(
                $"Entity '{source.ShortName()}' is not mapped to a table, so the database cannot have a foreign key to it. "
                + "RAG needs a source table.");
        }
    }

    private static void CheckKey(IConventionEntityType source, IConventionForeignKey foreignKey)
    {
        if (source.FindPrimaryKey() is { Properties.Count: > 1 })
        {
            throw new InvalidOperationException(
                $"Entity '{source.ShortName()}' has a composite primary key. RAG supports only a primary key with one column.");
        }

        if (!foreignKey.PrincipalKey.IsPrimaryKey())
        {
            throw new InvalidOperationException(
                $"Entity '{source.ShortName()}' changed its primary key after HasRag. Configure the key before calling HasRag.");
        }
    }
}