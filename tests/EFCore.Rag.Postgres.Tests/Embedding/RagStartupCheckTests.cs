using EFCore.Rag.Postgres.Internal.Embedding;
using EFCore.Rag.Postgres.TestSupport;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EFCore.Rag.Postgres.Tests;

// No database: the size check needs only the model, and these tests stop before the indexer reads any row.
public class RagStartupCheckTests
{
    [Fact]
    public async Task A_wrong_vector_size_stops_startup_and_names_both_sizes()
    {
        using var host = Build(new FakeEmbeddingGenerator(dimensions: 4));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains("4 dimensions", error.Message);
        Assert.Contains("Dimensions(3)", error.Message);
        Assert.Contains("'Product'", error.Message);
    }

    [Fact]
    public async Task The_right_vector_size_lets_the_host_start_after_one_call()
    {
        var generator = new FakeEmbeddingGenerator();
        using var host = Build(generator);

        await host.StartAsync();

        Assert.Single(generator.Calls);
        await host.StopAsync();
    }

    [Fact]
    public async Task An_unreachable_provider_logs_a_warning_and_the_first_index_call_checks()
    {
        var generator = new FakeEmbeddingGenerator(dimensions: 4) { Failure = new HttpRequestException("down") };
        var logs = new ListLoggerProvider();
        using var host = Build(generator, logs: logs);

        await host.StartAsync();

        var warning = Assert.Single(logs.Entries, e => e.Category.Contains("RagStartupCheck"));
        Assert.Equal(LogLevel.Warning, warning.Level);

        generator.Failure = null;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.Services.GetRequiredService<IRagIndexer>().IndexAsync());

        Assert.Contains("4 dimensions", error.Message);
        Assert.Contains("Dimensions(3)", error.Message);
    }

    [Fact]
    public async Task Without_a_host_the_first_index_call_checks()
    {
        var services = new ServiceCollection();
        services.AddDbContext<ShopContext>(o => o.UseNpgsql(ShopContext.ConnectionString));
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(new FakeEmbeddingGenerator(dimensions: 4));
        await using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.GetRequiredService<IRagIndexer>().IndexAsync<Product>());

        Assert.Contains("4 dimensions", error.Message);
        Assert.Contains("Dimensions(3)", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Entities_with_different_dimensions_are_an_error_before_the_provider_is_called(bool withHost)
    {
        var generator = new FakeEmbeddingGenerator();
        var services = new ServiceCollection();
        services.AddDbContext<MixedSizeContext>(o => o.UseNpgsql(ShopContext.ConnectionString));
        services.AddEFCoreRag<MixedSizeContext>().UseEmbeddingGenerator(generator);
        await using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => withHost
            ? provider.GetServices<IHostedService>().Single().StartAsync(default)
            : provider.GetRequiredService<IRagIndexer>().IndexAsync<Product>());

        Assert.Contains("same Dimensions", error.Message);
        Assert.Contains("'Product' has 3", error.Message);
        Assert.Contains("'Article' has 4", error.Message);
        Assert.Empty(generator.Calls);
    }

    // The provider never answers, and ignores cancellation.
    [Fact]
    public async Task A_startup_probe_that_takes_10_seconds_logs_a_warning_and_startup_continues()
    {
        var time = new ManualTimeProvider();
        var logs = new ListLoggerProvider();
        var generator = new FakeEmbeddingGenerator { Gate = new TaskCompletionSource().Task };
        await using var provider = HangingServices(generator, time, logs);

        var start = provider.GetServices<IHostedService>().Single().StartAsync(default);

        Assert.False(start.IsCompleted);
        Assert.Equal(TimeSpan.FromSeconds(10), time.DueTime);
        Assert.Empty(logs.Entries);

        time.Elapse();
        await start.WaitAsync(TimeSpan.FromSeconds(30));

        var warning = Assert.Single(logs.Entries, e => e.Category.Contains("RagStartupCheck"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        // The request is cancelled too.
        Assert.True(generator.LastToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Cancelling_startup_during_the_probe_propagates()
    {
        var logs = new ListLoggerProvider();
        var generator = new FakeEmbeddingGenerator { Gate = new TaskCompletionSource().Task };
        await using var provider = HangingServices(generator, new ManualTimeProvider(), logs);
        using var host = new CancellationTokenSource();

        var start = provider.GetServices<IHostedService>().Single().StartAsync(host.Token);
        await host.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Empty(logs.Entries);
    }

    [Fact]
    public async Task Document_options_reach_the_generator()
    {
        var generator = new FakeEmbeddingGenerator();
        var options = new EmbeddingGenerationOptions
        {
            ModelId = "large-model",
            Dimensions = 3,
            AdditionalProperties = new() { ["input_type"] = "document" },
        };
        using var host = Build(generator, o => o.DocumentOptions(options));

        await host.StartAsync();

        var received = Assert.Single(generator.Calls).Options!;
        Assert.Equal("large-model", received.ModelId);
        Assert.Equal(3, received.Dimensions);
        Assert.Equal("document", received.AdditionalProperties!["input_type"]);
        // A copy, so that a generator cannot change the configured options.
        Assert.NotSame(options, received);
        await host.StopAsync();
    }

    [Fact]
    public async Task A_missing_generator_stops_startup()
    {
        using var host = Build(generator: null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains("UseEmbeddingGenerator", error.Message);
    }

    [Fact]
    public async Task An_unknown_model_name_is_an_error()
    {
        using var host = Build(new FakeEmbeddingGenerator(modelId: null));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.Services.GetRequiredService<IRagIndexer>().IndexAsync());

        Assert.Contains("ModelId", error.Message);
    }

    private static ServiceProvider HangingServices(
        FakeEmbeddingGenerator generator,
        TimeProvider time,
        ListLoggerProvider logs)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddSingleton(time);
        services.AddDbContext<ShopContext>(o => o.UseNpgsql(ShopContext.ConnectionString));
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(generator);

        return services.BuildServiceProvider();
    }

    // Holds the one timer that the code under test creates, until the test lets it elapse.
    private sealed class ManualTimeProvider : TimeProvider
    {
        private Action? _elapse;

        public TimeSpan? DueTime { get; private set; }

        public void Elapse() => _elapse!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DueTime = dueTime;
            _elapse = () => callback(state);
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static IHost Build(
        FakeEmbeddingGenerator? generator,
        Action<RagEmbeddingOptions>? configure = null,
        ListLoggerProvider? logs = null)
        => new HostBuilder()
            .ConfigureLogging(logging =>
            {
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            })
            .ConfigureServices(services =>
            {
                services.AddDbContext<ShopContext>(o => o.UseNpgsql(ShopContext.ConnectionString));
                var rag = services.AddEFCoreRag<ShopContext>();
                if (generator is not null)
                {
                    rag.UseEmbeddingGenerator(generator, configure);
                }
            })
            .Build();

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<(string Category, LogLevel Level)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ListLogger(categoryName, Entries);

        public void Dispose()
        {
        }

        private sealed class ListLogger(string category, List<(string, LogLevel)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Add((category, logLevel));
        }
    }
}