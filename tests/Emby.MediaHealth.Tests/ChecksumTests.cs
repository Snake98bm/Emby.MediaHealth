using System.Text;
using Emby.MediaHealth.Core;
using Xunit;

namespace Emby.MediaHealth.Tests;

public class ChecksumTests
{
    private static string Xxh(byte[] data, int pieces = 1)
    {
        var h = new XxHash64();
        var size = Math.Max(1, data.Length / pieces);
        for (var i = 0; i < data.Length; i += size) h.Append(data, i, Math.Min(size, data.Length - i));
        return XxHash64.Hex(h.Digest());
    }

    [Theory]
    [InlineData("", "ef46db3751d8e999")]
    [InlineData("a", "d24ec4f1a98c6e5b")]
    [InlineData("abc", "44bc2cf5ad770999")]
    [InlineData("Nobody inspects the spammish repetition", "fbcea83c8a378bf1")]
    public void Matches_the_reference_xxh64(string text, string expected) => Assert.Equal(expected, Xxh(Encoding.ASCII.GetBytes(text)));

    [Fact]
    public void Same_hash_however_the_data_is_split()
    {
        var data = new byte[1_000_003];
        new Random(3).NextBytes(data);
        var whole = Xxh(data);
        Assert.Equal(whole, Xxh(data, 7));
        Assert.Equal(whole, Xxh(data, 1000));
        data[500_000] ^= 1;
        Assert.NotEqual(whole, Xxh(data));
    }

    [Fact]
    public void Full_pass_finds_every_zero_run_of_a_mebibyte_or_more()
    {
        const long M = ZeroScan.MiB;
        var data = new byte[30 * M + 1234];
        new Random(4).NextBytes(data);
        Array.Clear(data, (int)(5 * M), (int)(2 * M));          // 2 MiB: found
        Array.Clear(data, (int)(12 * M), 64 * 1024);           // 64 KiB padding: ignored
        Array.Clear(data, (int)(20 * M) + 100, (int)(3 * M));  // not on a chunk edge: found, a bit shorter
        using var s = new MemoryStream(data);
        var (hash, zeros) = FullPass.Read(s, null, CancellationToken.None);
        Assert.Equal(Xxh(data), hash);
        Assert.Equal(2, zeros.Count);
        Assert.Equal((5 * M, 7 * M), zeros[0]);
        Assert.InRange(zeros[1].End - zeros[1].Start, 2 * M, 3 * M);
        Assert.NotNull(ZeroScan.Judge(zeros, data.Length));
    }

    [Fact]
    public void A_file_with_no_zeros_has_no_runs()
    {
        var data = new byte[5 * ZeroScan.MiB];
        new Random(5).NextBytes(data);
        using var s = new MemoryStream(data);
        Assert.Empty(FullPass.Read(s, null, CancellationToken.None).Zeros);
    }
}
