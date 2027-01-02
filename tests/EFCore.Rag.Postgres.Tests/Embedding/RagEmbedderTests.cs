using EFCore.Rag.Postgres.Internal.Embedding;
using EFCore.Rag.Postgres.TestSupport;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.Tests;

public class RagEmbedderTests
{
    [Fact]
    public async Task Query_options_reach_the_generator()
    {
        var query = new EmbeddingGenerationOptions { AdditionalProperties = new() { ["input_type"] = "query" } };
        var document = new EmbeddingGenerationOptions { AdditionalProperties = new() { ["input_type"] = "document" } };

        var sent = await EmbedQuestionAsync(o => o.DocumentOptions(document).QueryOptions(query));

        Assert.Equal("query", sent!.AdditionalProperties!["input_type"]);
        // A copy, so that the generator cannot change the application's options.
        Assert.NotSame(query, sent);
    }

    [Fact]
    public async Task Without_query_options_or_a_document_model_the_generator_chooses_the_model()
        => Assert.Null(await EmbedQuestionAsync(_ => { }));

    [Fact]
    public async Task A_question_is_embedded_with_the_document_model()
    {
        var sent = await EmbedQuestionAsync(o => o.DocumentOptions(new() { ModelId = "documents" }));

        Assert.Equal("documents", sent!.ModelId);
    }

    [Fact]
    public async Task Query_options_without_a_model_get_the_document_model_on_a_copy()
    {
        var query = new EmbeddingGenerationOptions { AdditionalProperties = new() { ["input_type"] = "query" } };

        var sent = await EmbedQuestionAsync(
            o => o.DocumentOptions(new() { ModelId = "documents" }).QueryOptions(query));

        Assert.Equal("documents", sent!.ModelId);
        Assert.Equal("query", sent.AdditionalProperties!["input_type"]);
        Assert.Null(query.ModelId);
    }

    [Theory]
    [InlineData(null, "fake-model")]
    [InlineData("documents", "documents")]
    public async Task Query_options_may_name_the_model_of_the_documents(string? documentModel, string queryModel)
    {
        var sent = await EmbedQuestionAsync(o => o
            .DocumentOptions(new() { ModelId = documentModel })
            .QueryOptions(new() { ModelId = queryModel }));

        Assert.Equal(queryModel, sent!.ModelId);
    }

    [Theory]
    [InlineData(null, "fake-model")]
    [InlineData("documents", "documents")]
    public async Task Query_options_that_name_another_model_are_an_error(string? documentModel, string expected)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EmbedQuestionAsync(o => o
            .DocumentOptions(new() { ModelId = documentModel })
            .QueryOptions(new() { ModelId = "other" })));

        Assert.Contains("'other'", error.Message);
        Assert.Contains($"'{expected}'", error.Message);
    }

    // The options that the generator got for one question.
    private static async Task<EmbeddingGenerationOptions?> EmbedQuestionAsync(Action<RagEmbeddingOptions> configure)
    {
        var generator = new FakeEmbeddingGenerator();
        var services = new ServiceCollection();
        services.AddEFCoreRag<ShopContext>().UseEmbeddingGenerator(generator, configure);
        using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<RagEmbedder>().EmbedQueryAsync("a question", CancellationToken.None);

        var call = Assert.Single(generator.Calls);
        Assert.Equal(["a question"], call.Inputs);
        return call.Options;
    }
}