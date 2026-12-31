using System.Text.RegularExpressions;

using Microsoft.ML.Tokenizers;

namespace EFCore.Rag.Postgres.Internal.Chunking;

// Splits text into chunks of at most "size" tokens (CHK-1). The text is first cut into pieces: paragraphs,
// then sentences for a paragraph that is too long, then runs of tokens for such a sentence. A piece is at most
// size - overlap tokens, so that the overlap always has room. Pieces are then packed into chunks.
// Every chunk is a part of the source text, and its token count is taken from its final form.
internal sealed partial class TextChunker(int size, int overlap)
{
    public const string TokenizerName = "cl100k_base";

    // Part of the content hash. Raise it whenever the same text and settings would give different chunks,
    // so that rows that are already indexed are indexed again.
    public const int Version = 1;

    // The longest token of cl100k_base is 128 bytes, and a char is at least one byte.
    private const int MaxTokenLength = 128;

    // How much text a token run is taken from, per token of its limit. Text with more chars per token than
    // this gives shorter runs, which are then packed together.
    private const int WindowCharsPerToken = 8;

    private static readonly TiktokenTokenizer Tokenizer = TiktokenTokenizer.CreateForEncoding(TokenizerName);

    public static int CountTokens(ReadOnlySpan<char> text) => Tokenizer.CountTokens(text);

    public IReadOnlyList<string> Split(string? text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        if (Fits(text, size))
        {
            return [text];
        }

        var pieces = Pieces(text, cancellationToken);
        var chunks = new List<string>();
        var previousStart = 0;
        var previousEnd = 0;

        for (var next = 0; next < pieces.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (start, end) = pieces[next++];

            // The overlap gets smaller only if it does not fit together with the next piece.
            for (var budget = previousEnd == 0 ? 0 : overlap; budget > 0;)
            {
                var overlapStart = OverlapStart(text, previousStart, previousEnd, budget);
                var excess = Count(text, overlapStart, end) - size;
                if (excess <= 0)
                {
                    start = overlapStart;
                    break;
                }

                budget -= excess;
            }

            // Every chunk takes at least one new piece, so the loop always ends.
            while (next < pieces.Count && Fits(text.AsSpan(start, pieces[next].End - start).Trim(), size))
            {
                end = pieces[next++].End;
            }

            var chunk = text[start..end].Trim();
            if (chunk.Length > 0)
            {
                chunks.Add(chunk);
            }

            previousStart = start;
            previousEnd = end;
        }

        return chunks;
    }

    // Text too long to fit whatever it contains is not tokenized.
    private static bool Fits(ReadOnlySpan<char> text, int limit)
        => text.Length <= (long)limit * MaxTokenLength && CountTokens(text) <= limit;

    private static int Count(string text, int start, int end) => CountTokens(text.AsSpan(start, end - start).Trim());

    // Where the last "budget" tokens of the previous chunk begin, moved forward to the start of a word.
    private static int OverlapStart(string text, int previousStart, int previousEnd, int budget)
    {
        // Never the whole previous chunk.
        var from = previousStart + 1;
        var end = previousEnd;
        while (end > from && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        var start = from + Tokenizer.GetIndexByTokenCountFromEnd(text.AsSpan(from, end - from), budget, out _, out _);
        if (start < end && char.IsLowSurrogate(text[start]))
        {
            start++;
        }

        for (var word = start; word < end; word++)
        {
            if (!char.IsWhiteSpace(text[word]) && char.IsWhiteSpace(text[word - 1]))
            {
                return word;
            }
        }

        // No word starts in the range, for example in text without spaces.
        return start;
    }

    // Contiguous ranges that together cover the text.
    private List<(int Start, int End)> Pieces(string text, CancellationToken cancellationToken)
    {
        var limit = size - overlap;
        var pieces = new List<(int Start, int End)>();

        foreach (var paragraph in Cut(text, 0, text.Length, ParagraphBreak()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Fits(text.AsSpan(paragraph.Start, paragraph.End - paragraph.Start).Trim(), limit))
            {
                pieces.Add(paragraph);
                continue;
            }

            foreach (var sentence in Cut(text, paragraph.Start, paragraph.End, SentenceBreak()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Fits(text.AsSpan(sentence.Start, sentence.End - sentence.Start).Trim(), limit))
                {
                    pieces.Add(sentence);
                }
                else
                {
                    AddTokenRuns(text, sentence.Start, sentence.End, limit, pieces, cancellationToken);
                }
            }
        }

        return pieces;
    }

    // Cuts a range after each match of the boundary.
    private static IEnumerable<(int Start, int End)> Cut(string text, int start, int end, Regex boundary)
    {
        var offset = start;
        foreach (Match match in boundary.Matches(text[start..end]))
        {
            var cut = offset + match.Index + match.Length;
            yield return (start, cut);
            start = cut;
        }

        if (start < end)
        {
            yield return (start, end);
        }
    }

    private static void AddTokenRuns(
        string text,
        int start,
        int end,
        int limit,
        List<(int Start, int End)> pieces,
        CancellationToken cancellationToken)
    {
        while (start < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rest = text.AsSpan(start, end - start);

            // The tokenizer reads all the text it is given, so it only gets the start of a long rest. Otherwise
            // the time would grow with the square of the length.
            var window = (int)Math.Min(rest.Length, (long)limit * WindowCharsPerToken);
            if (SplitsPair(rest, window))
            {
                window++;
            }

            var length = Tokenizer.GetIndexByTokenCount(rest[..window], limit, out _, out _);
            if (length < rest.Length)
            {
                // Rather end after a space than inside a word, unless that wastes most of the run.
                var space = length;
                while (space > length / 2 && !char.IsWhiteSpace(rest[space - 1]))
                {
                    space--;
                }

                if (space > length / 2)
                {
                    length = space;
                }

                while (length > 0 && (SplitsPair(rest, length) || CountTokens(rest[..length].Trim()) > limit))
                {
                    length--;
                }

                // One character can be more tokens than the limit. It stays whole, and the loop moves on.
                if (length == 0)
                {
                    length = rest.Length > 1 && char.IsSurrogatePair(rest[0], rest[1]) ? 2 : 1;
                }
            }

            pieces.Add((start, start + length));
            start += length;
        }
    }

    private static bool SplitsPair(ReadOnlySpan<char> text, int index)
        => index < text.Length && char.IsLowSurrogate(text[index]) && char.IsHighSurrogate(text[index - 1]);

    // A blank line.
    [GeneratedRegex(@"\n[^\S\n]*\n\s*")]
    private static partial Regex ParagraphBreak();

    // The end of a sentence, or of a line. Chinese and Japanese sentences have no space after them.
    // The lookbehind starts a match only at the first mark of a run, so that a long run is read once.
    [GeneratedRegex(@"(?<![.!?…])[.!?…]+[""'”’)\]]*\s+|[。！？]+[""'”’」』）)\]]*\s*|\n\s*")]
    private static partial Regex SentenceBreak();
}