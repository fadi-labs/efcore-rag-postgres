using System.Linq.Expressions;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EFCore.Rag.Postgres.Internal.Setup;

// Rejects a search that would ignore query filters, because that shows the rows of other tenants. It looks at the
// query that EF Core compiles, after EF has run and inlined everything that a filter captures, so it does not have
// to guess what EF will do with the filter. Registered by UseRag.
//
// A search query carries a marker that EF Core cannot translate and only this interceptor removes. So a query
// that was not checked does not run, and a compiled query from EF's cache has passed the check. Queries of the
// application have no marker and are left as they are.
internal sealed class RagSearchGuard : IQueryExpressionInterceptor
{
    private static readonly MethodInfo Marker =
        new Func<IQueryable<object>, IQueryable<object>>(Checked).Method.GetGenericMethodDefinition();

    public static IQueryable<T> Mark<T>(IQueryable<T> query)
        => query.Provider.CreateQuery<T>(
            Expression.Call(null, Marker.MakeGenericMethod(typeof(T)), query.Expression));

    // A simple look for a direct call, which runs nothing. The check of the compiled query finds all others.
    public static void ThrowIfIgnoresQueryFilters(Expression filter)
    {
        var finder = new Finder(intoQueries: false);
        finder.Visit(filter);
        if (finder.IgnoresQueryFilters)
        {
            throw Rejected();
        }
    }

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        var finder = new Finder(intoQueries: true);
        var unmarked = finder.Visit(queryExpression)!;
        if (!finder.Marked)
        {
            return queryExpression;
        }

        return finder.IgnoresQueryFilters ? throw Rejected() : unmarked;
    }

    private static IQueryable<T> Checked<T>(IQueryable<T> query)
        => throw new InvalidOperationException("The marker of a search query is not meant to run.");

    private static InvalidOperationException Rejected()
        => new(
            "A search filter cannot use IgnoreQueryFilters, also not through a captured query, because it would "
            + "remove the query filters of the whole search.");

    private sealed class Finder(bool intoQueries) : ExpressionVisitor
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);

        public bool Marked { get; private set; }

        public bool IgnoresQueryFilters { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.IsGenericMethod && node.Method.GetGenericMethodDefinition() == Marker)
            {
                Marked = true;
                return Visit(node.Arguments[0]);
            }

            // Both overloads: all filters, and filters by name.
            IgnoresQueryFilters |= node.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
                && node.Method.Name == nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters);
            return base.VisitMethodCall(node);
        }

        // A query that the tree holds as a value is part of it too.
        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (intoQueries && node.Value is IQueryable query && _seen.Add(query))
            {
                Visit(query.Expression);
            }

            return node;
        }
    }
}