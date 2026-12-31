using EFCore.Rag.Postgres.Internal.Setup;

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
    /// if pgvector is older than 0.8. Call it once per <see cref="DbContext"/>; <c>HasRag</c> fails without it,
    /// also when the application calls <c>UseVector</c> itself. EF Core does not apply it automatically with
    /// <c>UseInternalServiceProvider</c>, which is not supported.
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