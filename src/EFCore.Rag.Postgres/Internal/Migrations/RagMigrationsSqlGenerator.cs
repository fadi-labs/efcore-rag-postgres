using EFCore.Rag.Postgres.Internal.Model;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations;

namespace EFCore.Rag.Postgres.Internal.Migrations;

// The base class is internal EF API of the Npgsql provider, hence EF1001.
#pragma warning disable EF1001
internal sealed class RagMigrationsSqlGenerator : NpgsqlMigrationsSqlGenerator
{
#if NET11_0_OR_GREATER
    public RagMigrationsSqlGenerator(
        MigrationsSqlGeneratorDependencies dependencies,
        INpgsqlSingletonOptions npgsqlSingletonOptions,
        Microsoft.EntityFrameworkCore.Query.IQuerySqlGeneratorFactory querySqlGeneratorFactory)
        : base(dependencies, npgsqlSingletonOptions, querySqlGeneratorFactory)
    {
    }
#else
    public RagMigrationsSqlGenerator(
        MigrationsSqlGeneratorDependencies dependencies,
        INpgsqlSingletonOptions npgsqlSingletonOptions)
        : base(dependencies, npgsqlSingletonOptions)
    {
    }
#endif
#pragma warning restore EF1001

    // Raises in the database, so it also works in migration scripts. It is part of the migration's
    // transaction, so a failure leaves no tables behind. Versions are compared as numbers: 0.10 > 0.8.
    private const string VersionCheck =
        """
        DO $rag$
        DECLARE
            found_version text;
        BEGIN
            SELECT extversion INTO found_version FROM pg_extension WHERE extname = 'vector';
            IF found_version IS NULL OR string_to_array(found_version, '.')::int[] < ARRAY[0, 8] THEN
                RAISE EXCEPTION 'EFCore.Rag needs pgvector 0.8 or later, but the database has version %.',
                    COALESCE(found_version, 'none');
            END IF;
        END
        $rag$;
        """;

    protected override void Generate(
        CreateTableOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder,
        bool terminate = true)
    {
        if (IsChunkTable(operation, model))
        {
            builder.AppendLine(VersionCheck).EndCommand();
        }

        base.Generate(operation, model, builder, terminate);
    }

    private static bool IsChunkTable(CreateTableOperation operation, IModel? model)
        => model?.GetRelationalModel()
            .FindTable(operation.Name, operation.Schema)?
            .EntityTypeMappings
            .Any(mapping => mapping.TypeBase.FindAnnotation(RagAnnotationNames.ChunkTable) is not null) == true;
}