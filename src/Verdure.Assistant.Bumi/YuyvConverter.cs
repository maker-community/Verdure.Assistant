namespace Verdure.Assistant.Bumi;

/// <summary>
/// 把机器人摄像头的裸 YUYV422 帧转成 BGRA8888。
/// </summary>
/// <remarks>
/// 脱敏流是 640×480 / 30 fps / YUYV422（每帧 614,400 字节，见 docs/verification.md）。
/// 这里用 BT.601 有限范围（Y 16–235）的定点公式，避免每像素浮点运算。
/// </remarks>
public static class YuyvConverter
{
    /// <summary>YUYV422 每两个像素占 4 个字节，所以一行的字节数必须满足这个换算。</summary>
    public static int GetExpectedLength(int width, int height) => width * height * 2;

    /// <summary>转换一个完整帧；<paramref name="bgra"/> 需要 width*height*4 字节。</summary>
    public static void ToBgra(ReadOnlySpan<byte> yuyv, int width, int height, Span<byte> bgra)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "宽高必须为正数");
        }

        if ((width & 1) != 0)
        {
            throw new ArgumentException("YUYV422 的宽度必须是偶数", nameof(width));
        }

        var required = GetExpectedLength(width, height);
        if (yuyv.Length < required)
        {
            throw new ArgumentException($"YUYV 数据不足：需要 {required} 字节，实际 {yuyv.Length}", nameof(yuyv));
        }

        var requiredBgra = width * height * 4;
        if (bgra.Length < requiredBgra)
        {
            throw new ArgumentException($"BGRA 缓冲区不足：需要 {requiredBgra} 字节，实际 {bgra.Length}", nameof(bgra));
        }

        var src = 0;
        var dst = 0;
        var pixels = width * height;
        for (var i = 0; i < pixels; i += 2)
        {
            var y0 = yuyv[src];
            var u = yuyv[src + 1] - 128;
            var y1 = yuyv[src + 2];
            var v = yuyv[src + 3] - 128;
            src += 4;

            WritePixel(y0, u, v, bgra, dst);
            WritePixel(y1, u, v, bgra, dst + 4);
            dst += 8;
        }
    }

    private static void WritePixel(int y, int u, int v, Span<byte> bgra, int offset)
    {
        var c = y - 16;
        if (c < 0)
        {
            c = 0;
        }

        var b = (298 * c + 516 * u + 128) >> 8;
        var g = (298 * c - 100 * u - 208 * v + 128) >> 8;
        var r = (298 * c + 409 * v + 128) >> 8;

        bgra[offset] = ClipToByte(b);
        bgra[offset + 1] = ClipToByte(g);
        bgra[offset + 2] = ClipToByte(r);
        bgra[offset + 3] = 255;
    }

    private static byte ClipToByte(int value) => value switch
    {
        < 0 => 0,
        > 255 => 255,
        _ => (byte)value,
    };
}
