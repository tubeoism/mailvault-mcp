using System.Security.Cryptography;
using MailVault.Core.Attachments;

namespace MailVault.Tests.Attachments;

public class BoundedCaptureTests
{
    [Fact]
    public void Keeps_bytes_within_the_limit_and_only_the_hash_beyond_it()
    {
        var data = RandomNumberGenerator.GetBytes(10_000);
        using var small = new BoundedCapture(10_000);
        small.Write(data, 0, data.Length);
        Assert.Equal(data, small.Bytes()!.Value.ToArray());

        using var hashOnly = new BoundedCapture(10_000, keep: false);   // a type whose text is never read
        hashOnly.Write(data, 0, data.Length);
        Assert.Null(hashOnly.Bytes());
        Assert.Equal((10_000L, small.Sha256()), (hashOnly.Length, hashOnly.Sha256()));

        using var big = new BoundedCapture(9_999);
        foreach (var chunk in data.Chunk(4096)) big.Write(chunk);
        Assert.Null(big.Bytes());
        Assert.Equal(10_000, big.Length);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), big.Sha256());
    }
}
