using EFCore.Rag.Postgres.Internal.Chunking;

namespace EFCore.Rag.Postgres.Tests;

public class ContentHashTests
{
    private static readonly string Original = ContentHash.Compute("boots", 512, 64, "cl100k_base", 3);

    [Fact]
    public void The_same_input_gives_the_same_sha_256_hash()
    {
        Assert.Equal(Original, ContentHash.Compute("boots", 512, 64, "cl100k_base", 3));
        Assert.Matches("^[0-9A-F]{64}$", Original);
    }

    // Stored hashes must stay valid across releases, so a change here re-indexes every user's rows.
    // The expected value is the SHA-256 of "1\n512\n64\ncl100k_base\n3\nboots", where 1 is the chunker version.
    [Fact]
    public void The_hash_includes_the_chunker_version_and_is_stable()
        => Assert.Equal("E3F28D012D7910A0E5DE07E852B8059BDD72E688089A8401D2BFE8D18C3FE531", Original);

    [Theory]
    [InlineData("Boots", 512, 64, "cl100k_base", 3)]
    [InlineData("boots", 511, 64, "cl100k_base", 3)]
    [InlineData("boots", 512, 63, "cl100k_base", 3)]
    [InlineData("boots", 512, 64, "o200k_base", 3)]
    [InlineData("boots", 512, 64, "cl100k_base", 4)]
    public void Any_changed_input_changes_the_hash(string text, int size, int overlap, string tokenizer, int dimensions)
        => Assert.NotEqual(Original, ContentHash.Compute(text, size, overlap, tokenizer, dimensions));
}