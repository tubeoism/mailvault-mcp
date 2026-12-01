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
        Assert.Equal(data, small.Bytes());

        using var big = new BoundedCapture(9_999);
        foreach (var chunk in data.Chunk(4096)) big.Write(chunk);
        Assert.Null(big.Bytes());
        Assert.Equal(10_000, big.Length);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), big.Sha256());
    }
}
