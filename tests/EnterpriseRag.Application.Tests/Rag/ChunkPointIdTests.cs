using EnterpriseRag.Application.Rag;

namespace EnterpriseRag.Application.Tests.Rag;

public sealed class ChunkPointIdTests
{
    [Fact]
    public void ChunkPointId_IsStable_AndDistinctPerIndexAndVersion()
    {
        var version = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var other = Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7");

        Assert.Equal(ChunkPointId.For(version, 0), ChunkPointId.For(version, 0));
        Assert.NotEqual(ChunkPointId.For(version, 0), ChunkPointId.For(version, 1));
        Assert.NotEqual(ChunkPointId.For(version, 0), ChunkPointId.For(other, 0));
        Assert.NotEqual(Guid.Empty, ChunkPointId.For(version, 0));

        var ids = Enumerable.Range(0, 5000).Select(i => ChunkPointId.For(version, i)).ToHashSet();
        Assert.Equal(5000, ids.Count);
    }

    [Fact]
    public void ChunkPointId_IsFirst16BytesOfSha256_OfVersionBytesThenLittleEndianIndex()
    {
        var version = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var input = version.ToByteArray().Concat(BitConverter.GetBytes(258).Select(b => b)).ToArray();
        if (!BitConverter.IsLittleEndian)
        {
            input = version.ToByteArray().Concat(BitConverter.GetBytes(258).Reverse()).ToArray();
        }

        var expected = new Guid(System.Security.Cryptography.SHA256.HashData(input).AsSpan(0, 16));

        Assert.Equal(expected, ChunkPointId.For(version, 258));
    }

    [Fact]
    public void ChunkPointId_RejectsNegativeIndex()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ChunkPointId.For(Guid.NewGuid(), -1));
    }
}
