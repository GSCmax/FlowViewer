using FlowViewer.Core.Decoding;

namespace FlowViewer.Core.Tests;

public sealed class SizeProbeTests
{
    [Fact]
    public void PngDimensionsComeFromIhdrAndProbeRestoresStreamPosition()
    {
        byte[] bytes = [
            137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82,
            0, 0, 0x0F, 0xA0, 0, 0, 0x17, 0x70
        ];
        using var stream = new MemoryStream(bytes);
        Assert.Equal(new ImageSize(4000, 6000), SizeProbe.Probe(stream));
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void JpegReadsTheOrientationFromExifAndSwapsDimensions()
    {
        byte[] jpeg = [
            0xFF, 0xD8,
            0xFF, 0xE1, 0, 34, 69, 120, 105, 102, 0, 0,
            73, 73, 42, 0, 8, 0, 0, 0,
            1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0,
            0xFF, 0xC0, 0, 7, 8, 0, 90, 0, 160,
            0xFF, 0xDA, 0, 0
        ];
        using var stream = new MemoryStream(jpeg);
        Assert.Equal((new ImageSize(160, 90), 6), SizeProbe.Read(stream));
        Assert.Equal(new ImageSize(90, 160), SizeProbe.Probe(stream));
    }

    [Fact]
    public void WebpVp8xUsesTwentyFourBitDimensions()
    {
        byte[] webp = new byte[32];
        "RIFF"u8.CopyTo(webp);
        "WEBPVP8X"u8.CopyTo(webp.AsSpan(8));
        webp[24] = 0x8f;
        webp[25] = 1;
        webp[27] = 0x57;
        webp[28] = 2;
        using var stream = new MemoryStream(webp);
        Assert.Equal(new ImageSize(400, 600), SizeProbe.Probe(stream));
    }
}
