using System.Data.Common;
using System.Linq.Expressions;

using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.IntegrationTests;

// The closest matches are always rows that the search must not return, so these tests fail if the search did not
// join to the source entity with its query filters.
[Collection(PostgresCollection.Name)]
public class SearchIsolationTests(PostgresFixture postgres)
{
    private const string Question = "question";

    [Theory]
    [InlineData(1, "1 near,1 far", "1 near")]
    [InlineData(2, "2 near,2 far", "2 near")]
    public async Task No_foreign_or_deleted_row_is_returned_even_if_it_is_the_closest(
        int tenant,
        string all,
        string closest)
    {
        await using var host = await TwoTenantsAsync(await postgres.CreateDatabaseAsync());

        var hits = await host.SearchAsync<Note>(Question, tenant: tenant);
        var first = await host.SearchAsync(Question, new RagSearchOptions<Note> { Count = 1 }, tenant);

        Assert.Equal(all, string.Join(',', hits.Select(h => h.Text)));
        Assert.Equal(closest, Assert.Single(first).Text);
    }

    public static TheoryData<string, string> Filters => new()
    {
        { "own row", "1 far" },
        { "another tenant", "" },
        { "both tenants", "1 near,1 far" },
        { "deleted rows", "" },
        { "everything", "1 near,1 far" },
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task A_filter_narrows_the_results_and_cannot_widen_them(string name, string expected)
    {
        await using var host = await TwoTenantsAsync(await postgres.CreateDatabaseAsync(test: $"filter_{name}"));
        Expression<Func<Note, bool>> filter = name switch
        {
            "own row" => n => n.Id == 2,
            "another tenant" => n => n.TenantId == 2,
            "both tenants" => n => n.TenantId == 1 || n.TenantId == 2,
            "deleted rows" => n => n.Deleted,
            _ => n => true,
        };

        var hits = await host.SearchAsync(Question, new RagSearchOptions<Note> { Filter = filter });

        Assert.Equal(expected, string.Join(',', hits.Select(h => h.Text)));
    }

    [Fact]
    public async Task A_filter_is_applied_before_the_count()
    {
        await using var host = await TwoTenantsAsync(await postgres.CreateDatabaseAsync());

        var hits = await host.SearchAsync(
            Question, new RagSearchOptions<Note> { Count = 1, Filter = n => n.Id == 2 });

        Assert.Equal("1 far", Assert.Single(hits).Text);
    }

    [Fact]
    public async Task An_optional_filter_with_no_value_keeps_the_query_filters()
    {
        await using var host = await TwoTenantsAsync(await postgres.CreateDatabaseAsync());
        Holder? holder = null;

        var hits = await host.SearchAsync(
            Question, new RagSearchOptions<Note> { Filter = n => holder == null || holder.Ids.Contains(n.Id) });

        Assert.Equal(["1 near", "1 far"], hits.Select(h => h.Text));
    }

    private sealed record Holder(IReadOnlyList<int> Ids);

    [Fact]
    public async Task A_filter_cannot_remove_the_query_filters()
    {
        await using var host = await TwoTenantsAsync(await postgres.CreateDatabaseAsync());
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();
        var captured = context.Notes.IgnoreQueryFilters();
        Expression<Func<Note, bool>>[] filters =
        [
            n => context.Notes.IgnoreQueryFilters().Any(other => other.Id == n.Id),
            n => captured.Any(other => other.Id == n.Id),
        ];

        foreach (var filter in filters)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => retriever.SearchAsync(Question, new RagSearchOptions<Note> { Filter = filter }));
        }
    }

    // Filters whose captured values the search reads itself before it runs the query.
    [Theory]
    [InlineData("list")]
    [InlineData("query")]
    [InlineData("expression")]
    [InlineData("object")]
    [InlineData("optional with a value")]
    [InlineData("conditional")]
    [InlineData("scalar subquery")]
    public async Task Captured_values_still_narrow_the_results_and_stay_parameters(string kind)
    {
        var log = new SearchSql();
        await using var host = await TwoTenantsAsync(
            await postgres.CreateDatabaseAsync(test: $"captured_{kind}"), log);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IndexContext>();
        IReadOnlyList<string> texts = ["1 far", "2 far"];
        var wanted = "1 far";
        var query = context.Notes.Where(n => n.Text == wanted);
        Expression<Func<Note, bool>> expression = n => n.Text == wanted;
        var holder = new Wanted(wanted);
        var all = false;
        Expression<Func<Note, bool>> filter = kind switch
        {
            "list" => n => texts.Contains(n.Text!),
            "query" => n => query.Any(o => o.Id == n.Id),
            "expression" => n => context.Notes.AsQueryable().Where(expression).Any(o => o.Id == n.Id),
            "object" => n => n.Text == holder.Text,
            "optional with a value" => n => holder == null || n.Text == holder.Text,
            "conditional" => n => all ? true : n.Text == wanted,
            _ => n => n.Id == context.Notes.OrderByDescending(o => o.Id).First(o => o.Text == wanted).Id,
        };

        var hits = await scope.ServiceProvider.GetRequiredService<IRagRetriever>()
            .SearchAsync("question", new RagSearchOptions<Note> { Filter = filter });

        Assert.Equal(["1 far"], hits.Select(h => h.Text));
        Assert.DoesNotContain("far", log.Sql);
    }

    private sealed record Wanted(string Text);

    private sealed class SearchSql : DbCommandInterceptor
    {
        public string Sql { get; private set; } = "";

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("<=>"))
            {
                Sql = command.CommandText;
            }

            return ValueTask.FromResult(result);
        }
    }

    // The filter gives an ordinary query when it is first read, and one without filters after that.
    [Fact]
    public async Task A_query_that_changes_after_the_check_cannot_remove_the_query_filters()
    {
        await using var host = await TwoTenantsAsync(await postgres.CreateDatabaseAsync());
        await using var scope = host.CreateAsyncScope();
        var changing = new Changing(scope.ServiceProvider.GetRequiredService<IndexContext>(), throwsFirst: false);
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();

        var hits = await retriever.SearchAsync(
            Question, new RagSearchOptions<Note> { Filter = n => changing.Notes().Any(o => o.Id == n.Id) });

        Assert.Equal(["1 near", "1 far"], hits.Select(h => h.Text));
        Assert.Equal(1, changing.Reads);
    }

    // The filter cannot be read when it is first tried, and gives a query without filters after that.
    [Fact]
    public async Task A_value_that_cannot_be_checked_is_never_run()
    {
        await using var host = await TwoTenantsAsync(await postgres.CreateDatabaseAsync());
        await using var scope = host.CreateAsyncScope();
        var changing = new Changing(scope.ServiceProvider.GetRequiredService<IndexContext>(), throwsFirst: true);
        var retriever = scope.ServiceProvider.GetRequiredService<IRagRetriever>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => retriever.SearchAsync(
            Question, new RagSearchOptions<Note> { Filter = n => changing.Notes().Any(o => o.Id == n.Id) }));

        Assert.Contains("could not be read", error.Message);
        Assert.Equal(1, changing.Reads);
    }

    private sealed class Changing(IndexContext context, bool throwsFirst)
    {
        public int Reads { get; private set; }

        public IQueryable<Note> Notes()
        {
            if (++Reads > 1)
            {
                return context.Notes.IgnoreQueryFilters();
            }

            return throwsFirst ? throw new NotSupportedException("Not yet.") : context.Notes;
        }
    }

    private static FakeEmbeddingGenerator Generator()
    {
        var generator = new FakeEmbeddingGenerator();
        generator.Known[Question] = [1, 0, 0];
        generator.Known["1 near"] = [2, 1, 0];
        generator.Known["1 far"] = [1, 2, 0];
        generator.Known["2 near"] = [4, 1, 0];
        generator.Known["2 far"] = [1, 4, 0];
        generator.Known["1 deleted"] = [1, 0, 0];
        generator.Known["2 deleted"] = [1, 0, 0];
        return generator;
    }

    // Tenant 1 has rows 1 and 2, tenant 2 has rows 3 and 4. Rows 5 and 6 are deleted rows of each. The deleted rows
    // and the other tenant's "near" row match the question as well as or better than a tenant's own rows.
    private async Task<ServiceProvider> TwoTenantsAsync(string database, IInterceptor? interceptor = null)
    {
        var host = IndexHost.Create(database, Generator(), interceptor: interceptor);
        await host.CreateTablesAsync();
        await host.AddAsync(
            new Note { Id = 1, TenantId = 1, Text = "1 near" },
            new Note { Id = 2, TenantId = 1, Text = "1 far" },
            new Note { Id = 3, TenantId = 2, Text = "2 near" },
            new Note { Id = 4, TenantId = 2, Text = "2 far" },
            new Note { Id = 5, TenantId = 1, Text = "1 deleted", Deleted = true },
            new Note { Id = 6, TenantId = 2, Text = "2 deleted", Deleted = true });
        await host.IndexAsync();
        return host;
    }
}