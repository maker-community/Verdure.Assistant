using Verdure.Assistant.Bumi;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class YuyvConverterTests
{
    private static byte[] ConvertPixelPair(params byte[] yuyv)
    {
        var bgra = new byte[8];
        YuyvConverter.ToBgra(yuyv, 2, 1, bgra);
        return bgra;
    }

    [Fact]
    public void Neutral_chroma_maps_to_grayscale()
    {
        var pixel = ConvertPixelPair(128, 128, 128, 128);

        Assert.Equal((int)pixel[0], (int)pixel[1]);
        Assert.Equal((int)pixel[1], (int)pixel[2]);
        Assert.InRange((int)pixel[0], 125, 135);
        Assert.Equal(255, (int)pixel[3]);
    }

    [Fact]
    public void Full_luma_maps_to_white_and_minimum_luma_to_black()
    {
        var white = ConvertPixelPair(235, 128, 235, 128);
        var black = ConvertPixelPair(16, 128, 16, 128);

        Assert.Equal(new byte[] { 255, 255, 255, 255 }, white[..4]);
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, black[..4]);
    }

    [Fact]
    public void Blue_chroma_raises_the_blue_channel()
    {
        var pixel = ConvertPixelPair(128, 255, 128, 128);

        Assert.Equal(255, pixel[0]); // B
        Assert.True(pixel[2] < pixel[0]); // R < B
        Assert.True(pixel[1] < pixel[0]); // G < B
    }

    [Fact]
    public void Rejects_odd_width()
    {
        var bgra = new byte[8];
        Assert.Throws<ArgumentException>(() => YuyvConverter.ToBgra(new byte[8], 3, 1, bgra));
    }

    [Fact]
    public void Rejects_short_source()
    {
        var bgra = new byte[16];
        Assert.Throws<ArgumentException>(() => YuyvConverter.ToBgra(new byte[4], 4, 1, bgra));
    }

    [Fact]
    public void Expected_length_matches_the_measured_frame_size()
    {
        // 实测脱敏流每帧 614,400 字节 = 640×480×2。
        Assert.Equal(614_400, YuyvConverter.GetExpectedLength(640, 480));
    }
}
