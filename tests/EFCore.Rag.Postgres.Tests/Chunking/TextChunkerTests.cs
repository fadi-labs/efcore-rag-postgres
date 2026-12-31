using EFCore.Rag.Postgres.Internal.Chunking;

using Microsoft.ML.Tokenizers;

namespace EFCore.Rag.Postgres.Tests;

public class TextChunkerTests
{
    private static readonly TiktokenTokenizer Tokenizer = TiktokenTokenizer.CreateForEncoding("cl100k_base");

    [Fact]
    public void Text_within_the_limit_stays_whole()
    {
        const string Text = "  Waterproof hiking boots.\n\nWarm and light.  ";

        Assert.Equal([Text], new TextChunker(Count(Text), 0).Split(Text));
        Assert.Equal([Text], new TextChunker(512, 64).Split(Text));
    }

    [Fact]
    public void Text_one_token_over_the_limit_is_split()
    {
        const string Text = "Waterproof hiking boots. Warm and light.";

        var chunks = new TextChunker(Count(Text) - 1, 0).Split(Text);

        Assert.Equal(["Waterproof hiking boots.", "Warm and light."], chunks);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\n ")]
    public void Text_without_content_has_no_chunks(string? text)
        => Assert.Empty(new TextChunker(512, 64).Split(text));

    [Fact]
    public void Long_text_splits_at_paragraphs_before_sentences()
    {
        const string First = "The tent keeps out rain. It also keeps out wind.";
        const string Second = "The stove burns gas. It boils water quickly.";

        // Room for the first paragraph and one sentence of the second, which must not be taken apart.
        var size = Count(First + "\n\nThe stove burns gas.") + 1;
        var chunks = new TextChunker(size, 0).Split(First + "\n\n" + Second);

        Assert.Equal([First, Second], chunks);
    }

    [Fact]
    public void A_long_paragraph_splits_at_sentences()
    {
        string[] sentences =
        [
            "The tent keeps out heavy rain.", "Does it also keep out wind?", "It certainly does!",
            "The poles are made of aluminium.", "Packing it takes two minutes.",
        ];
        var size = Count(string.Join(' ', sentences[..2]));

        var chunks = new TextChunker(size, 0).Split(string.Join(' ', sentences));

        Assert.True(chunks.Count > 1);
        Assert.Equal(string.Join(' ', sentences), string.Join(' ', chunks));
        Assert.All(chunks, chunk => Assert.Contains(chunk[^1], ".?!"));
        Assert.All(chunks, chunk => Assert.InRange(Count(chunk), 1, size));
    }

    [Theory]
    [InlineData(32, 8)]
    [InlineData(100, 20)]
    [InlineData(512, 64)]
    public void Chunks_overlap_and_stay_within_the_limit(int size, int overlap)
    {
        // Numbered words, so that the repeated part of two chunks is unambiguous.
        var text = string.Join(
            "\n\n",
            Enumerable.Range(0, 30).Select(paragraph => string.Join(
                ' ',
                Enumerable.Range(0, 6).Select(sentence => $"Item {paragraph} has part number {sentence}."))));

        var chunks = new TextChunker(size, overlap).Split(text);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.InRange(Count(chunk), 1, size));
        Assert.All(chunks, chunk => Assert.Contains(chunk, text));
        Assert.StartsWith("Item 0 has part number 0.", chunks[0]);
        Assert.EndsWith("Item 29 has part number 5.", chunks[^1]);
        foreach (var (previous, next) in chunks.Zip(chunks.Skip(1)))
        {
            // The next chunk begins with the end of the previous one, but with no more than the overlap.
            var shared = SharedLength(previous, next);
            Assert.InRange(Count(next[..shared]), overlap / 2, overlap);
            Assert.True(shared < next.Length);
        }
    }

    [Fact]
    public void Without_overlap_chunks_share_no_text()
    {
        var words = Enumerable.Range(0, 300).Select(i => $"w{i}").ToList();

        var chunks = new TextChunker(20, 0).Split(string.Join(' ', words));

        Assert.Equal(words, chunks.SelectMany(chunk => chunk.Split(' ')));
        Assert.All(chunks, chunk => Assert.InRange(Count(chunk), 1, 20));
    }

    [Theory]
    [InlineData(8, 7)]
    [InlineData(2, 1)]
    [InlineData(1, 0)]
    public void Extreme_settings_still_reach_the_end_of_the_text(int size, int overlap)
    {
        var text = string.Join(' ', Enumerable.Range(0, 40).Select(i => $"w{i}"));

        var chunks = new TextChunker(size, overlap).Split(text);

        Assert.All(chunks, chunk => Assert.InRange(Count(chunk), 1, size));
        Assert.EndsWith("9", chunks[^1]);
        Assert.InRange(chunks.Count, 2, text.Length);
    }

    // Characters outside the basic plane are two chars in .NET, and one of them can be several tokens.
    [Theory]
    [InlineData(1, 0)]
    [InlineData(5, 2)]
    [InlineData(16, 4)]
    public void A_surrogate_pair_is_never_split(int size, int overlap)
    {
        var text = string.Concat(Enumerable.Repeat("🥾𠜎🏕", 40));

        var chunks = new TextChunker(size, overlap).Split(text);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk =>
        {
            Assert.False(char.IsLowSurrogate(chunk[0]));
            Assert.False(char.IsHighSurrogate(chunk[^1]));
            // Encoding a lone surrogate would give the replacement character.
            Assert.DoesNotContain('�', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(chunk)));
        });
        if (overlap == 0)
        {
            Assert.Equal(text, string.Concat(chunks));
        }
    }

    [Fact]
    public void Text_without_spaces_or_sentence_breaks_is_split_by_tokens()
    {
        var text = string.Concat(Enumerable.Range(0, 500).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var chunks = new TextChunker(50, 0).Split(text);

        Assert.True(chunks.Count > 1);
        Assert.Equal(text, string.Concat(chunks));
        Assert.All(chunks, chunk => Assert.InRange(Count(chunk), 1, 50));
    }

    // Thai puts no spaces between words or sentences, so only the tokens can split it.
    [Theory]
    [InlineData(512, 64)]
    [InlineData(50, 0)]
    public void Long_thai_text_without_spaces_is_split_within_the_limit(int size, int overlap)
    {
        var text = Thai(5_000);

        var chunks = new TextChunker(size, overlap).Split(text);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.InRange(Count(chunk), 1, size));
        // Ordinal: a chunk can begin with a vowel mark, which a culture comparison would not match.
        Assert.All(chunks, chunk => Assert.Contains(chunk, text, StringComparison.Ordinal));
        Assert.StartsWith(chunks[0], text, StringComparison.Ordinal);
        Assert.EndsWith(chunks[^1], text, StringComparison.Ordinal);
        if (overlap == 0)
        {
            Assert.Equal(text, string.Concat(chunks));
        }
    }

    // Allocations are counted instead of time, which depends on the machine. Text that is read again for
    // every chunk allocates about four times as much when its length doubles.
    [Fact]
    public void The_cost_of_long_text_without_breaks_grows_with_its_length()
    {
        var chunker = new TextChunker(128, 0);
        chunker.Split(Thai(1_000));

        var single = Allocated(Thai(10_000));
        var twice = Allocated(Thai(20_000));

        Assert.InRange((double)twice / single, 1, 3);

        long Allocated(string text)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            chunker.Split(text);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    // Long runs of spaces are one token for many chars, more than the window of a token run holds.
    [Fact]
    public void Text_with_many_chars_per_token_is_still_covered()
    {
        var text = string.Concat(Enumerable.Range(0, 200).Select(i => $"w{i}{new string(' ', 100)}"));

        var chunks = new TextChunker(10, 0).Split(text);

        Assert.All(chunks, chunk => Assert.InRange(Count(chunk), 1, 10));
        Assert.Equal(
            Enumerable.Range(0, 200).Select(i => $"w{i}"),
            chunks.SelectMany(chunk => chunk.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
    }

    [Theory]
    [InlineData("boots")]
    [InlineData(null)]
    public void A_cancelled_split_throws(string? text)
        => Assert.Throws<OperationCanceledException>(
            () => new TextChunker(512, 64).Split(text ?? Thai(5_000), new CancellationToken(canceled: true)));

    // Words put together in a varying order, so that the text does not simply repeat.
    private static string Thai(int words)
    {
        string[] vocabulary = ["รองเท้า", "เดินป่า", "กันน้ำ", "เต็นท์", "น้ำหนัก", "เบา", "ภูเขา", "ฤดูฝน"];
        var random = new Random(1);

        return string.Concat(Enumerable.Range(0, words).Select(_ => vocabulary[random.Next(vocabulary.Length)]));
    }

    private static int Count(string text) => Tokenizer.CountTokens(text);

    // The longest end of the first text that the second one starts with.
    private static int SharedLength(string first, string second)
    {
        for (var length = Math.Min(first.Length, second.Length); length > 0; length--)
        {
            if (first.EndsWith(second[..length], StringComparison.Ordinal))
            {
                return length;
            }
        }

        return 0;
    }
}