using System.Linq.Expressions;

using EFCore.Rag.Postgres;
using EFCore.Rag.Postgres.Internal;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Registers columns for RAG.
/// </summary>
public static class RagEntityTypeBuilderExtensions
{
    /// <summary>
    /// Marks a string column for RAG. This adds a chunk table and an index state table to the model,
    /// and leaves the columns of the entity's own table unchanged.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="entityTypeBuilder">
    /// The builder of an entity that has a primary key with one column, configured before this call.
    /// </param>
    /// <param name="column">The string property to index, for example <c>p =&gt; p.Description</c>.</param>
    /// <param name="configure">The settings. <see cref="RagOptionsBuilder.Dimensions"/> is required.</param>
    /// <returns>The same entity type builder, so that calls can be chained.</returns>
    /// <exception cref="InvalidOperationException">
    /// The entity already has a RAG column, or its key, column or dimensions are not supported.
    /// </exception>
    public static EntityTypeBuilder<TEntity> HasRag<TEntity>(
        this EntityTypeBuilder<TEntity> entityTypeBuilder,
        Expression<Func<TEntity, string?>> column,
        Action<RagOptionsBuilder> configure)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entityTypeBuilder);
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new RagOptionsBuilder();
        configure(options);
        RagModelBuilder.Add(entityTypeBuilder.Metadata, column.GetMemberAccess().Name, options);

        return entityTypeBuilder;
    }
}