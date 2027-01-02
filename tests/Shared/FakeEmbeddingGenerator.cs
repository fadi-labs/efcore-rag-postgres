using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.AI;

namespace EFCore.Rag.Postgres.TestSupport;

// A deterministic generator: the same text always gets the same vector. It records every call.
public sealed class FakeEmbeddingGenerator(int dimensions = 3, string? modelId = "fake-model")
    : IEmbeddingGenerator<string, Embedding<float>>
{
    // The fixed word that the size check embeds. Its calls are not document calls.
    private const string Probe = "dimensions";

    private readonly Lock _lock = new();
    private readonly List<(string[] Inputs, EmbeddingGenerationOptions? Options)> _calls = [];

    public IReadOnlyList<(string[] Inputs, EmbeddingGenerationOptions? Options)> Calls => _calls;

    public IEnumerable<string[]> DocumentCalls
        => _calls.Where(call => !IsProbe(call.Inputs)).Select(call => call.Inputs);

    public IEnumerable<string> DocumentInputs => DocumentCalls.SelectMany(inputs => inputs);

    public int ProbeCalls => _calls.Count(call => IsProbe(call.Inputs));

    // Set to a size other than the configured one to act as the wrong model, for documents only.
    public int? DocumentDimensions { get; set; }

    // Runs before a document call returns, for example to change a row or to fail.
    public Func<string[], Task>? OnDocuments { get; set; }

    // Set to act as a provider that cannot be reached.
    public Exception? Failure { get; set; }

    // Set to a task to make every call wait for it, ignoring cancellation.
    public Task? Gate { get; set; }

    public CancellationToken LastToken { get; private set; }

    // Vectors for given texts, padded with zeros to the size. Other texts get the hashed vector.
    public Dictionary<string, float[]> Known { get; } = [];

    public void Clear() => _calls.Clear();

    public static float[] Vector(string text, int dimensions)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        // Small multiples of 1/256 are exact in both vector and halfvec.
        return [.. Enumerable.Range(0, dimensions).Select(i => (hash[i % hash.Length] + 1) / 256f)];
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values.ToArray();
        lock (_lock)
        {
            _calls.Add((inputs, options));
        }

        LastToken = cancellationToken;
        if (Gate is not null)
        {
            await Gate;
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        var size = dimensions;
        if (!IsProbe(inputs))
        {
            size = DocumentDimensions ?? dimensions;
            if (OnDocuments is not null)
            {
                await OnDocuments(inputs);
            }
        }

        return new GeneratedEmbeddings<Embedding<float>>(
            inputs.Select(text => new Embedding<float>(
                Known.TryGetValue(text, out var known)
                    ? [.. known, .. new float[size - known.Length]]
                    : Vector(text, size))));
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(EmbeddingGeneratorMetadata)
            ? new EmbeddingGeneratorMetadata("fake", defaultModelId: modelId)
            : null;

    public void Dispose()
    {
    }

    private static bool IsProbe(string[] inputs) => inputs is [Probe];
}