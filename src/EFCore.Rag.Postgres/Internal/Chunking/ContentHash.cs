using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EFCore.Rag.Postgres.Internal.Chunking;

// Everything that decides a row's chunks and vectors, except the model name, which is compared on its own.
// The chunker version is included, so that a changed chunker re-indexes the rows.
// Dimensions are included, because ADR 0002 has users clear the chunks when the vector size changes.
internal static class ContentHash
{
    public static string Compute(string? text, int chunkSize, int chunkOverlap, string tokenizer, int dimensions)
    {
        // The text is last and the other parts contain no line breaks, so no two inputs give the same string.
        var content = string.Create(
            CultureInfo.InvariantCulture,
            $"{TextChunker.Version}\n{chunkSize}\n{chunkOverlap}\n{tokenizer}\n{dimensions}\n{text}");

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }
}