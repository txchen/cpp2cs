using Cpp2Cs.Assets;
using Xunit;

namespace Cpp2Cs.Tests;

public sealed class OggHeaderTests : IDisposable
{
    private readonly string path = Path.GetTempFileName();
    internal static byte[] Mono => Convert.FromHexString("4f676753000200000000000000000000000000000000156924be011e01766f72626973000000000180bb0000000000000000000000000000b801");

    [Fact]
    public void RepairsChecksumWithoutChangingOtherBytes()
    {
        byte[] damaged = Mono;
        damaged[22] ^= 1;
        File.WriteAllBytes(path, damaged);
        Assert.True(OggHeader.Check(path, false));
        Assert.Equal(damaged, File.ReadAllBytes(path));
        Assert.True(OggHeader.Check(path, true));
        Assert.Equal(Mono, File.ReadAllBytes(path));
        Assert.False(OggHeader.Check(path, true));
    }

    internal const string StereoSetup = "4f6767530000000000000000000000000000010000000a10c80f02103403766f7262697300000000000000000105766f72626973004243560100010000000000008000000000010000000000000000000000000000000208000000000000000020";
    private const string AmbiguousSetup = "4f67675300000000000000000000000000000100000028d864c602103403766f7262697300000000000000000105766f72626973004243560100010000000000008000000000010000000000000000000000000000000210000000000000000080";
    const string MonoSetup = "4f6767530000000000000000000000000000010000006aef740e02103303766f7262697300000000000000000105766f726269730042435601000100000000000080000000000100000000000000000000000000000000000000000000000008";
    internal static byte[] ValidClip => [.. Mono, .. Convert.FromHexString(MonoSetup), .. Convert.FromHexString("4f6767530004400000000000000000000000020000003e895140010100")];

    // Each setup has one codebook, floor, residue, mapping and mode. Only coupling differs.
    [Theory]
    [InlineData(StereoSetup, true)]
    [InlineData(AmbiguousSetup, false)]
    [InlineData(MonoSetup, false)]
    public void RepairsOnlyUniqueChannelCount(string setupPage, bool stereo)
    {
        byte[] silentAudioPage = Convert.FromHexString("4f6767530004400000000000000000000000020000003e895140010100");
        byte[] clip = [.. Mono, .. Convert.FromHexString(setupPage), .. silentAudioPage];
        File.WriteAllBytes(path, clip);
        Assert.Equal(stereo || setupPage == AmbiguousSetup, OggHeader.Check(path, false));
        Assert.Equal(clip, File.ReadAllBytes(path));
        Assert.Equal(stereo, OggHeader.Check(path, true));
        byte[] result = File.ReadAllBytes(path);
        Assert.Equal(stereo ? 2 : 1, result[39]);
        Assert.Equal(clip[58..], result[58..]);
        Assert.Equal(setupPage == AmbiguousSetup, OggHeader.Check(path, false));
    }

    [Theory]
    [InlineData(AmbiguousSetup, "28c0519c", 4, "28c0519c")]
    [InlineData(StereoSetup, "00000000", 2, "fef108a0")]
    public void CombinesStoredChecksumWithSetup(string setup, string stored, byte channels, string checksum)
    {
        byte[] clip = [.. Mono, .. Convert.FromHexString(setup)];
        Convert.FromHexString(stored).CopyTo(clip, 22);
        File.WriteAllBytes(path, clip);
        Assert.True(OggHeader.Check(path, false));
        Assert.Equal(clip, File.ReadAllBytes(path));
        Assert.True(OggHeader.Check(path, true));
        Convert.FromHexString(checksum).CopyTo(clip, 22);
        clip[39] = channels;
        Assert.Equal(clip, File.ReadAllBytes(path));
        Assert.False(OggHeader.Check(path, true));
    }

    [Fact]
    public void LeavesTruncatedPageUnchanged()
    {
        byte[] truncated = Mono[..^1];
        File.WriteAllBytes(path, truncated);
        Assert.False(OggHeader.Check(path, true));
        Assert.Equal(truncated, File.ReadAllBytes(path));
    }

    [Fact]
    public void RejectExtraSetupBytesAndNonzeroPadding()
    {
        byte[] page = Convert.FromHexString(StereoSetup);
        byte[] packet = page[page.AsSpan().IndexOf("\x05vorbis"u8)..];
        Assert.Equal((byte)2, VorbisSetup.ResolveChannels(packet, 2, out _));
        Assert.Null(VorbisSetup.ResolveChannels([.. packet, 0], 2, out _));
        packet[^1] |= 0x80;
        Assert.Null(VorbisSetup.ResolveChannels(packet, 2, out _));
    }

    public void Dispose() => File.Delete(path);
}
