using System.Security.Cryptography;
using System.Text;
using Core.Rag.Domain;

namespace Core.Rag.Application;

/// <summary>Offline, reproducible 768-dimension hashing embedder (signed bag of words, L2 normalized).</summary>
public sealed class DeterministicEmbedder : IEmbedder
{
    public const int EmbeddingDimensions = 768;

    public int Dimensions => EmbeddingDimensions;

    public float[] Embed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var vector = new float[EmbeddingDimensions];
        foreach (var token in Tokenizer.Tokenize(text))
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var bucket = (int)(BitConverter.ToUInt32(hash, 0) % EmbeddingDimensions);
            vector[bucket] += (hash[4] & 1) == 0 ? 1f : -1f;
        }

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm > 0)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] /= norm;
            }
        }

        return vector;
    }
}

public static class Tokenizer
{
    public static IReadOnlyList<string> Tokenize(string text) =>
        text.ToLowerInvariant()
            .Split([' ', '\n', '\r', '\t', '.', ',', ';', ':', '!', '?', '(', ')', '"', '\''], StringSplitOptions.RemoveEmptyEntries);
}
