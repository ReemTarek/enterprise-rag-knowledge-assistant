using System.Buffers.Binary;
using System.Security.Cryptography;

namespace EnterpriseRag.Application.Rag;

/// <summary>
/// Deterministic vector point id of a chunk: the first 16 bytes of SHA-256(version id bytes followed by the little-endian
/// chunk index). A retried or restarted indexing run therefore overwrites the same points instead of adding duplicates.
/// </summary>
public static class ChunkPointId
{
    public static Guid For(Guid versionId, int chunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chunkIndex);
        Span<byte> input = stackalloc byte[20];
        versionId.TryWriteBytes(input[..16]);
        BinaryPrimitives.WriteInt32LittleEndian(input[16..], chunkIndex);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return new Guid(hash[..16]);
    }
}
