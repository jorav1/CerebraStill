using System.Security.Cryptography;
using System.Text;

namespace CerebraStill.Services.Common;

/// <summary>
/// The single hashing convention of the app: SHA-256, lowercase hex (persistence.md). File identity
/// (BookService/DocumentImportService), stage fingerprints (PipelineOrchestrator), chunk text hashes,
/// image hashes and artifact hashes all use this so any two hashes are directly comparable.
/// </summary>
public static class Hashing
{
    /// <summary>Lowercase hex SHA-256 of raw bytes (imported files, extracted images).</summary>
    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Lowercase hex SHA-256 of a raw byte span (e.g. freshly decompressed image samples).</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Lowercase hex SHA-256 of the UTF-8 encoding of <paramref name="text"/> (fingerprints, chunk text).</summary>
    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    /// <summary>Lowercase hex SHA-256 of a stream's bytes, consumed without buffering the whole stream twice.</summary>
    public static string Sha256Hex(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}