using System.Linq.Expressions;

using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics.Internal;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

namespace EFCore.Rag.Postgres.Tests;

// No database: every search here stops before it runs a query.
public class RagRetrieverTests
{
    [Fact]
    public void The_retriever_is_scoped()
    {
        var services = new ServiceCollection();
        services.AddEFCoreRag<ShopContext>();

        var retriever = Assert.Single(services, s => s.ServiceType == typeof(IRagRetriever));
        Assert.Equal(ServiceLifetime.Scoped, retriever.Lifetime);
    }

    [Fact]
    public void The_count_defaults_to_5_and_there_is_no_minimum_score_or_filter()
    {
        var options = new RagSearchOptions<Product>();

        Assert.Equal(5, options.Count);
        Assert.Null(options.MinimumScore);
        Assert.Null(options.Filter);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_count_below_1_is_an_error(int count)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RagSearchOptions<Product> { Count = count });

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task An_empty_question_is_an_error(string question)
    {
        var generator = new FakeEmbeddingGenerator();
        using var provider = Build(generator);
        using var scope = provider.CreateScope();

        await Assert.ThrowsAsync<ArgumentException>(() => Retriever(scope).SearchAsync<Product>(question));

        Assert.Empty(generator.Calls);
    }

    [Fact]
    public async Task An_unregistered_entity_is_an_error()
    {
        var generator = new FakeEmbeddingGenerator();
        using var provider = Build(generator);
        using var scope = provider.CreateScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Retriever(scope).SearchAsync<Article>("a question"));

        Assert.Contains("'Article'", error.Message);
        Assert.Contains("'ShopContext'", error.Message);
        Assert.Empty(generator.Calls);
    }

    [Fact]
    public async Task A_class_registered_as_two_shared_type_entities_is_an_error()
    {
        var generator = new FakeEmbeddingGenerator();
        var services = new ServiceCollection();
        services.AddDbContext<TwiceContext>(options => options.UseNpgsql(ShopContext.ConnectionString));
        services.AddEFCoreRag<TwiceContext>().UseEmbeddingGenerator(generator);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Retriever(scope).SearchAsync<Product>("a question"));

        Assert.Contains("'Product'", error.Message);
        Assert.Contains("several shared-type entities", error.Message);
        Assert.Empty(generator.Calls);
    }

    private sealed class TwiceContext(DbContextOptions<TwiceContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            foreach (var name in new[] { "Current", "Archive" })
            {
                modelBuilder.SharedTypeEntity<Product>(
                    name, product => product.HasRag(p => p.Description, r => r.Dimensions(3)));
            }
        }
    }

    [Fact]
    public async Task A_wrong_query_vector_size_names_both_sizes()
    {
        var generator = new FakeEmbeddingGenerator { DocumentDimensions = 4 };
        using var provider = Build(generator);
        using var scope = provider.CreateScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Retriever(scope).SearchAsync<Product>("a question"));

        Assert.Contains("4 dimensions", error.Message);
        Assert.Contains("Dimensions(3)", error.Message);
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("captured query")]
    [InlineData("captured as IEnumerable")]
    [InlineData("query inside a captured query")]
    [InlineData("from a method")]
    [InlineData("captured in a list")]
    [InlineData("captured expression")]
    [InlineData("query as a constant")]
    public async Task A_filter_with_IgnoreQueryFilters_is_rejected_before_the_search_runs(string source)
    {
        var generator = new FakeEmbeddingGenerator();
        using var provider = Build(generator);
        using var scope = provider.CreateScope();
        var options = new RagSearchOptions<Product>
        {
            Filter = Ignoring(scope.ServiceProvider.GetRequiredService<ShopContext>(), source),
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Retriever(scope).SearchAsync("a question", options));

        Assert.Contains("IgnoreQueryFilters", error.Message);
        // Only a direct call is found before the question is embedded.
        if (source == "direct")
        {
            Assert.Empty(generator.Calls);
        }
        else
        {
            Assert.Single(generator.Calls);
        }
    }

    [Fact]
    public async Task Ordinary_filters_are_allowed()
    {
        using var provider = Build(new FakeEmbeddingGenerator());
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        var ids = new[] { 1, 2 };
        var list = new List<int> { 3 };
        var name = "boots";
        var other = context.Set<Product>().Where(p => p.Id > 0);
        Expression<Func<Product, bool>>[] filters =
        [
            p => ids.Contains(p.Id) || list.Contains(p.Id),
            p => p.Name == name && p.Name.StartsWith(name.ToUpper()),
            p => other.Any(o => o.Id == p.Id),
            p => context.Set<Product>().Any(o => o.Id == p.Id && ids.Contains(o.Id)),
            p => EF.Functions.ILike(p.Name, name) && EF.Property<int>(p, "Id") > EF.Constant(0),
        ];

        foreach (var filter in filters)
        {
            await AssertReachesTheDatabaseAsync(scope, filter);
        }
    }

    // Neither method can be translated, and the list is read by EF Core itself, which fails.
    [Fact]
    public async Task A_filter_that_EF_Core_cannot_run_is_rejected()
    {
        using var provider = Build<FunctionContext>();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<FunctionContext>();
        var numbers = new[] { 1 }.AsQueryable();
        var holder = new Queries(context);
        List<IQueryable<Product>> queries = [context.Set<Product>(), context.Set<Product>().IgnoreQueryFilters()];
        Expression<Func<Product, bool>>[] filters =
        [
            p => holder.Skip(numbers.Count()).Any(o => o.Id == p.Id),
            p => queries.ElementAt(numbers.Count()).Any(o => o.Id == p.Id),
        ];

        foreach (var filter in filters)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SearchAsync(scope, filter));
            Assert.False(Connected(error));
        }
    }

    private sealed class Queries(FunctionContext context)
    {
        public IQueryable<Product> Skip(int count) => context.Set<Product>().IgnoreQueryFilters().Skip(count);
    }

    // The function is declared on a base class and registered through the derived one, as plain EF Core allows.
    [Fact]
    public async Task A_table_valued_function_of_a_base_context_is_allowed()
    {
        using var provider = Build<DerivedContext>();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DerivedContext>();

        await AssertReachesTheDatabaseAsync(scope, p => context.All().Any(o => o.Id == p.Id));
    }

    private class BaseContext(DbContextOptions options) : DbContext(options)
    {
        public IQueryable<Product> All() => FromExpression(() => All());
    }

    private sealed class DerivedContext(DbContextOptions<DerivedContext> options) : BaseContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            modelBuilder.HasDbFunction(typeof(DerivedContext).GetMethod(nameof(All))!);
        }
    }

    [Fact]
    public async Task Captured_in_memory_queries_and_table_valued_functions_are_allowed()
    {
        using var provider = Build<FunctionContext>();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<FunctionContext>();
        var all = new[] { 1, 2 }.AsQueryable();
        var positive = all.Where(id => id > 0);
        Expression<Func<Product, bool>>[] filters =
        [
            p => all.Contains(p.Id),
            p => positive.Contains(p.Id),
            p => context.Named("boots").Any(o => o.Id == p.Id),
        ];

        foreach (var filter in filters)
        {
            await AssertReachesTheDatabaseAsync(scope, filter);
        }
    }

    private sealed class FunctionContext(DbContextOptions<FunctionContext> options) : DbContext(options)
    {
        public IQueryable<Product> Named(string name) => FromExpression(() => Named(name));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>().HasRag(p => p.Description, r => r.Dimensions(3));
            modelBuilder.HasDbFunction(typeof(FunctionContext).GetMethod(nameof(Named))!);
        }
    }

    // A common pattern for an optional filter. EF Core does not read the right side when the left side is true.
    [Fact]
    public async Task An_optional_filter_with_no_value_is_allowed()
    {
        using var provider = Build(new FakeEmbeddingGenerator());
        using var scope = provider.CreateScope();
        Holder? holder = null;

        await AssertReachesTheDatabaseAsync(scope, p => holder == null || holder.Ids.Contains(p.Id));
    }

    private sealed record Holder(IReadOnlyList<int> Ids);

    // However the context is registered, a hidden call is found.
    [Theory]
    [InlineData("pooled")]
    [InlineData("factory")]
    [InlineData("pooled factory")]
    public async Task The_check_is_active_for_every_way_of_registering_the_context(string way)
    {
        var services = new ServiceCollection();
        Action<DbContextOptionsBuilder> configure = options => options.UseNpgsql(ShopContext.ConnectionString);
        _ = way switch
        {
            "pooled" => services.AddDbContextPool<ShopContext>(configure),
            "factory" => services.AddDbContextFactory<ShopContext>(configure),
            _ => services.AddPooledDbContextFactory<ShopContext>(configure),
        };
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(new FakeEmbeddingGenerator());
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var ignoring = scope.ServiceProvider.GetRequiredService<ShopContext>().Set<Product>().IgnoreQueryFilters();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SearchAsync(scope, p => ignoring.Any(o => o.Id == p.Id)));

        Assert.Contains("IgnoreQueryFilters", error.Message);
    }

    // With its own internal service provider, EF Core does not register what UseRag adds. HasRag fails then, but
    // a model that was built elsewhere gets past it.
    [Fact]
    public async Task Without_the_check_of_the_compiled_query_a_search_does_not_run()
    {
        using var normal = Build(new FakeEmbeddingGenerator());
        using var normalScope = normal.CreateScope();
        var model = normalScope.ServiceProvider.GetRequiredService<ShopContext>().Model;
        using var internalServices = new ServiceCollection()
            .AddEntityFrameworkNpgsql()
            .BuildServiceProvider();
        var generator = new FakeEmbeddingGenerator();
        var services = new ServiceCollection();
        services.AddDbContext<ShopContext>(options => options
            .UseNpgsql(ShopContext.ConnectionString)
            .UseInternalServiceProvider(internalServices)
            .UseModel(model));
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(generator);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Retriever(scope).SearchAsync<Product>("a question"));

        Assert.Contains("needs UseRag", error.Message);
        Assert.Empty(generator.Calls);
    }

    // UseRag is in effect, but EF Core runs no interceptor, so the search query keeps its marker.
    [Fact]
    public async Task A_query_that_the_check_did_not_see_does_not_run()
    {
        var generator = new FakeEmbeddingGenerator();
        var services = new ServiceCollection();
#pragma warning disable EF1001 // The only way to keep EF Core from running a registered interceptor.
        services.AddDbContext<ShopContext>(options => options
            .UseNpgsql(ShopContext.ConnectionString)
            .ReplaceService<IInterceptors, NoInterceptors>());
#pragma warning restore EF1001
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(generator);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Retriever(scope).SearchAsync<Product>("a question"));

        // Past the check for UseRag, which comes before the question is embedded.
        Assert.Single(generator.Calls);
        Assert.Contains("Checked", error.Message);
        Assert.False(Connected(error), error.ToString());
    }

#pragma warning disable EF1001
    private sealed class NoInterceptors : IInterceptors
    {
        public TInterceptor? Aggregate<TInterceptor>()
            where TInterceptor : class, IInterceptor
            => null;
    }
#pragma warning restore EF1001

    // EF Core words its error differently with sensitive data logging.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_value_that_cannot_be_read_is_reported_without_the_filter(bool sensitive)
    {
        using var provider = Build(sensitive);
        using var scope = provider.CreateScope();
        var secret = "secret-value";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SearchAsync(scope, p => p.Name == Unreadable(secret)));

        Assert.Contains("could not be read", error.Message);
        Assert.DoesNotContain(secret, error.Message);
        Assert.DoesNotContain(nameof(Unreadable), error.Message);
        Assert.NotNull(error.InnerException);
        Assert.False(Connected(error), error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_error_of_EF_Core_is_left_as_it_is(bool sensitive)
    {
        using var provider = Build(sensitive);
        using var scope = provider.CreateScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SearchAsync(scope, p => p.Name.IsNormalized()));

        Assert.Contains(nameof(string.IsNormalized), error.Message);
        Assert.DoesNotContain("could not be read", error.Message);
    }

    private static string Unreadable(string value) => throw new NotSupportedException(value);

    private static ServiceProvider Build(bool sensitive)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ShopContext>(options => options
            .UseNpgsql(ShopContext.ConnectionString)
            .EnableSensitiveDataLogging(sensitive));
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(new FakeEmbeddingGenerator());
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static Expression<Func<Product, bool>> Ignoring(ShopContext context, string source)
    {
        var ignoring = context.Set<Product>().IgnoreQueryFilters();
        IEnumerable<Product> enumerable = ignoring;
        var outer = context.Set<Product>().Where(p => ignoring.Any(o => o.Id == p.Id));
        var list = new List<IQueryable<Product>> { ignoring };
        Expression<Func<Product, bool>> any = q => context.Set<Product>().IgnoreQueryFilters().Any(o => o.Id == q.Id);

        return source switch
        {
            "direct" => p => context.Set<Product>().IgnoreQueryFilters().Any(o => o.Id == p.Id),
            "captured query" => p => ignoring.Any(o => o.Id == p.Id),
            "captured as IEnumerable" => p => enumerable.Any(o => o.Id == p.Id),
            "query inside a captured query" => p => outer.Any(o => o.Id == p.Id),
            "from a method" => p => All(context).Any(o => o.Id == p.Id),
            "captured in a list" => p => list[0].Any(o => o.Id == p.Id),
            "captured expression" => p => context.Set<Product>().Where(any).Any(o => o.Id == p.Id),
            "query as a constant" => ContainsId(ignoring.Select(p => p.Id)),
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
    }

    // As a builder of dynamic filters can write it: p => ids.Contains(p.Id), with the query of ids as a value. EF
    // Core can translate it, so only the check keeps it from running.
    private static Expression<Func<Product, bool>> ContainsId(IQueryable<int> ids)
    {
        var row = Expression.Parameter(typeof(Product), "p");
        var contains = Expression.Call(
            typeof(Queryable),
            nameof(Queryable.Contains),
            [typeof(int)],
            Expression.Constant(ids, typeof(IQueryable<int>)),
            Expression.Property(row, nameof(Product.Id)));

        return Expression.Lambda<Func<Product, bool>>(contains, row);
    }

    private static IQueryable<Product> All(ShopContext context) => context.Set<Product>().IgnoreQueryFilters();

    private static ServiceProvider Build(FakeEmbeddingGenerator generator)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ShopContext>(options => options.UseNpgsql(ShopContext.ConnectionString));
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(generator);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static ServiceProvider Build<TContext>()
        where TContext : DbContext
    {
        var services = new ServiceCollection();
        services.AddDbContext<TContext>(options => options.UseNpgsql(ShopContext.ConnectionString));
        services.AddEFCoreRag<TContext>().UseEmbeddingGenerator(new FakeEmbeddingGenerator());
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static Task<IReadOnlyList<RagSearchHit>> SearchAsync(
        IServiceScope scope,
        Expression<Func<Product, bool>> filter)
        => Retriever(scope).SearchAsync("a question", new RagSearchOptions<Product> { Filter = filter });

    // Nothing listens at the server, so a search whose filter passes fails when it connects.
    private static async Task AssertReachesTheDatabaseAsync(IServiceScope scope, Expression<Func<Product, bool>> filter)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => SearchAsync(scope, filter));

        Assert.True(Connected(error), error.ToString());
    }

    private static bool Connected(Exception? error)
        => error is not null && (error is NpgsqlException || Connected(error.InnerException));

    private static IRagRetriever Retriever(IServiceScope scope)
        => scope.ServiceProvider.GetRequiredService<IRagRetriever>();
}