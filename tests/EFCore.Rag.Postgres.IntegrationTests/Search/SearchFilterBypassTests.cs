using System.Data.Common;
using System.Linq.Expressions;

using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.IntegrationTests;

// Ways of hiding IgnoreQueryFilters in a filter that a check of the caller's own expression cannot see. Two
// tenants: rows 1 and 2 are tenant 1's, and the closest matches belong to tenant 2 or are deleted.
[Collection(PostgresCollection.Name)]
public class SearchFilterBypassTests(PostgresFixture postgres)
{
    private const string Question = "question";

    [Theory]
    [InlineData("specification class in Where")]
    [InlineData("specification struct in Where")]
    [InlineData("query from an in-memory query")]
    [InlineData("property of an object from an in-memory query")]
    [InlineData("list element by a counted index")]
    [InlineData("list element cast from object")]
    [InlineData("array element by a counted index")]
    [InlineData("named query filter key")]
    [InlineData("named query filter key in a captured query")]
    [InlineData("captured expression on the row")]
    public async Task A_hidden_IgnoreQueryFilters_is_rejected_before_the_search_runs(string way)
    {
        var commands = new Commands();
        await using var host = await TwoTenantsAsync($"hidden_{way.Replace(' ', '_')}", commands);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();
        var filter = Hidden(context, way);
        commands.Sql.Clear();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => retriever.SearchAsync(Question, new RagSearchOptions<Note> { Filter = filter }));

        Assert.Contains("IgnoreQueryFilters", error.Message);
        Assert.Empty(commands.Sql);
    }

    // EF Core may run a subquery separately, as it does in these forms. Such a query is not checked and can read
    // other rows, but it cannot add rows to the hits.
    [Theory]
    [InlineData("class")]
    [InlineData("struct")]
    [InlineData("captured expression")]
    public async Task IgnoreQueryFilters_in_a_subquery_of_its_own_returns_no_foreign_row(string kind)
    {
        await using var host = await TwoTenantsAsync($"own_query_{kind}");
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();
        var spec = new Specification(context);
        var structSpec = new StructSpecification(context);
        Expression<Func<Note, bool>> any = p => context.Notes.IgnoreQueryFilters().Any(o => o.Id > 0);
        Expression<Func<Note, bool>> filter = kind switch
        {
            "class" => n => context.Notes.Any(spec) && n.Id > 0,
            "struct" => n => context.Notes.Any(structSpec) && n.Id > 0,
            _ => n => context.Notes.AsQueryable().Any(any) && n.Id > 0,
        };

        var hits = await retriever.SearchAsync(Question, new RagSearchOptions<Note> { Filter = filter });

        Assert.Equal(["1 near", "1 far"], hits.Select(h => h.Text));
    }

    [Fact]
    public async Task A_list_of_ids_from_a_subquery_stays_part_of_one_command()
    {
        var commands = new Commands();
        await using var host = await TwoTenantsAsync("to_list", commands);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var options = new RagSearchOptions<Note>
        {
            Filter = n => context.Notes.Where(x => x.Id > 1).Select(x => x.Id).ToList().Contains(n.Id),
        };
        commands.Sql.Clear();

        var hits = await scope.ServiceProvider.GetRequiredService<IRagRetriever>().SearchAsync(Question, options);

        Assert.Equal(["1 far"], hits.Select(h => h.Text));
        Assert.Contains("<=>", Assert.Single(commands.Sql));
    }

    // SQL in a subquery can only decide which of the rows that the query filters allow are returned.
    [Theory]
    [InlineData("every row")]
    [InlineData("another tenant's rows")]
    public async Task Raw_SQL_in_a_filter_returns_no_foreign_row(string rows)
    {
        await using var host = await TwoTenantsAsync($"raw_sql_{rows.Length}");
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();
        Expression<Func<Note, bool>> filter = rows == "every row"
            ? n => context.Notes.FromSqlRaw("SELECT * FROM \"Notes\"").Any(o => o.Id == n.Id)
            : n => context.Notes.FromSqlRaw("SELECT * FROM \"Notes\" WHERE \"TenantId\" = 2").Any();

        var hits = await retriever.SearchAsync(Question, new RagSearchOptions<Note> { Filter = filter });

        // The second SQL has no row that the subquery may see, because the query filters apply to it too.
        string[] expected = rows == "every row" ? ["1 near", "1 far"] : [];
        Assert.Equal(expected, hits.Select(h => h.Text));
    }

    // EF Core keeps compiled queries by their shape. A safe and an unsafe filter of one shape differ in what the
    // captured query holds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cached_query_does_not_skip_the_check(bool unsafeFirst)
    {
        await using var host = await TwoTenantsAsync($"cache_{unsafeFirst}");
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();
        bool[] order = unsafeFirst ? [true, false, true, true, false] : [false, true, false, true, true];

        foreach (var isUnsafe in order)
        {
            var notes = isUnsafe ? context.Notes.IgnoreQueryFilters() : context.Notes;
            var options = new RagSearchOptions<Note> { Filter = n => notes.Any(o => o.Id == n.Id) };
            if (isUnsafe)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => retriever.SearchAsync(Question, options));
                Assert.Contains("IgnoreQueryFilters", error.Message);
            }
            else
            {
                Assert.Equal(["1 near", "1 far"], (await retriever.SearchAsync(Question, options)).Select(h => h.Text));
            }
        }
    }

    [Fact]
    public async Task The_applications_own_queries_and_query_interceptor_are_not_affected()
    {
        var application = new ApplicationInterceptor();
        await using var host = await TwoTenantsAsync("application", application);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();

        var own = await context.Notes.IgnoreQueryFilters().CountAsync();
        var hits = await scope.ServiceProvider.GetRequiredService<IRagRetriever>().SearchAsync<Note>(Question);

        Assert.Equal(4, own);
        Assert.Equal(2, hits.Count);
        // It still sees the search query, without the library's marker.
        var search = Assert.Single(application.Seen, query => query.Contains("CosineDistance"));
        Assert.DoesNotContain("Checked", search);
    }

    private sealed class ApplicationInterceptor : IQueryExpressionInterceptor
    {
        public List<string> Seen { get; } = [];

        public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
        {
            Seen.Add(queryExpression.ToString());
            return queryExpression;
        }
    }

    private static Expression<Func<Note, bool>> Hidden(IndexContext context, string way)
    {
        var ignoring = context.Notes.IgnoreQueryFilters();
        var queries = new List<IQueryable<Note>> { ignoring };
        var sources = new List<Source> { new(ignoring) };
        var sequences = new List<IEnumerable<Note>> { ignoring };
        var objects = new List<object> { ignoring };
        var array = new IEnumerable<Note>[] { ignoring };
        var ids = new[] { 1 };
        var spec = new Specification(context);
        var structSpec = new StructSpecification(context);
        var named = context.Notes.IgnoreQueryFilters(new[] { "any" });

        Expression<Func<Note, bool>> onTheRow = p => context.Notes.IgnoreQueryFilters().Any(o => o.Id == p.Id);

        return way switch
        {
            "captured expression on the row" => n => context.Notes.Where(onTheRow).Any(o => o.Id == n.Id),
            "specification class in Where" => n => context.Notes.Where(spec).Any(o => o.Id == n.Id),
            "specification struct in Where" => n => context.Notes.Where(structSpec).Any(o => o.Id == n.Id),
            "query from an in-memory query" => n => queries.AsQueryable().First().Any(o => o.Id == n.Id),
            "property of an object from an in-memory query" =>
                n => sources.AsQueryable().First().Notes.Any(o => o.Id == n.Id),
            "list element by a counted index" =>
                n => sequences.ElementAt(ids.AsQueryable().Count() - 1).Any(o => o.Id == n.Id),
            "list element cast from object" =>
                n => ((IEnumerable<Note>)objects.ElementAt(ids.AsQueryable().Count() - 1)).Any(o => o.Id == n.Id),
            "array element by a counted index" =>
                n => array[ids.AsQueryable().Count() - 1].Any(o => o.Id == n.Id),
            "named query filter key" =>
                n => context.Notes.IgnoreQueryFilters(new[] { "any" }).Any(o => o.Id == n.Id),
            "named query filter key in a captured query" => n => named.Any(o => o.Id == n.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(way)),
        };
    }

    private async Task<ServiceProvider> TwoTenantsAsync(string name, IInterceptor? interceptor = null)
    {
        var generator = new FakeEmbeddingGenerator();
        generator.Known[Question] = [1, 0, 0];
        generator.Known["1 near"] = [2, 1, 0];
        generator.Known["1 far"] = [1, 2, 0];
        generator.Known["2 near"] = [4, 1, 0];
        generator.Known["1 deleted"] = [1, 0, 0];

        var host = IndexHost.Create(
            await postgres.CreateDatabaseAsync(test: $"bypass_{name}"), generator, interceptor: interceptor);
        await host.CreateTablesAsync();
        await host.AddAsync(
            new Note { Id = 1, TenantId = 1, Text = "1 near" },
            new Note { Id = 2, TenantId = 1, Text = "1 far" },
            new Note { Id = 3, TenantId = 2, Text = "2 near" },
            new Note { Id = 4, TenantId = 1, Text = "1 deleted", Deleted = true });
        await host.IndexAsync();
        return host;
    }

    private sealed record Source(IEnumerable<Note> Notes);

    // A conversion to an expression that EF Core runs and puts into the query.
    private sealed class Specification(IndexContext context)
    {
        public static implicit operator Expression<Func<Note, bool>>(Specification specification)
        {
            var notes = specification.Context.Notes;
            return n => notes.IgnoreQueryFilters().Any(o => o.Id == n.Id);
        }

        private IndexContext Context => context;
    }

    private readonly struct StructSpecification(IndexContext context)
    {
        private readonly IndexContext _context = context;

        public static implicit operator Expression<Func<Note, bool>>(StructSpecification specification)
        {
            var notes = specification._context.Notes;
            return n => notes.IgnoreQueryFilters().Any(o => o.Id == n.Id);
        }
    }

    // Every command that reads rows.
    private sealed class Commands : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Sql.Add(command.CommandText);
            return result;
        }
    }
}