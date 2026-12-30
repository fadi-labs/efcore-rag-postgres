using EFCore.Rag.Postgres.Internal;

using Microsoft.EntityFrameworkCore.Infrastructure;

using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Sets up RAG support for a <see cref="DbContext"/>.
/// </summary>
public static class RagNpgsqlOptionsExtensions
{
    /// <summary>
    /// Adds vector support, and makes a migration that creates a chunk table fail with a clear error
    /// if pgvector is older than 0.8. Call it once per <see cref="DbContext"/>.
    /// </summary>
    /// <param name="optionsBuilder">The builder passed to <c>UseNpgsql</c>.</param>
    /// <returns>The same builder, so that calls can be chained.</returns>
    public static NpgsqlDbContextOptionsBuilder UseRag(this NpgsqlDbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        optionsBuilder.UseVector();

        var coreOptionsBuilder = ((IRelationalDbContextOptionsBuilderInfrastructure)optionsBuilder).OptionsBuilder;
        var extension = coreOptionsBuilder.Options.FindExtension<RagOptionsExtension>() ?? new RagOptionsExtension();
        ((IDbContextOptionsBuilderInfrastructure)coreOptionsBuilder).AddOrUpdateExtension(extension);

        return optionsBuilder;
    }
}