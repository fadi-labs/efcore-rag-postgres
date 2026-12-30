using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace EFCore.Rag.Postgres.Internal;

// Finishes what HasRag started, once OnModelCreating is done: the source entity can be configured
// after HasRag, so its schema and key are only final here.
internal sealed class RagModelConvention : IConventionSetPlugin, IModelFinalizingConvention
{
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        // First, so that EF's own finalizing conventions see the tables in their final schema.
        conventionSet.ModelFinalizingConventions.Insert(0, this);
        return conventionSet;
    }

    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context)
    {
        var model = modelBuilder.Metadata;
        var chunks = model.GetEntityTypes()
            .Where(entityType => entityType.FindAnnotation(RagAnnotationNames.ChunkTable) is not null)
            .ToList();

        foreach (var chunk in chunks)
        {
            var foreignKey = chunk.GetForeignKeys().Single();
            var source = foreignKey.PrincipalEntityType;

            CheckKey(source, foreignKey);

            var schema = source.GetSchema();
            if (schema != model.GetDefaultSchema())
            {
                chunk.SetSchema(schema);
                model.FindEntityType(RagModelBuilder.StateName(source))!.SetSchema(schema);
            }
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