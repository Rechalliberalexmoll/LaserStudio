namespace LaserStudio.Core.Job;

/// <summary>1bpp 栅格掩码：true = 出光（黑）。按行 MSB 优先打包，与原软件逐位一致（bit = 0x80 >> (x & 7)）。</summary>
public sealed class RasterMask
{
    public int Width { get; }
    public int Height { get; }
    private readonly bool[] _bits;

    public RasterMask(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException("宽高必须为正");
        if (width > 4096 || height > 4096) throw new ArgumentOutOfRangeException("栅格尺寸过大");
        Width = width;
        Height = height;
        _bits = new bool[width * height];
    }

    public bool this[int x, int y]
    {
        get => _bits[y * Width + x];
        set => _bits[y * Width + x] = value;
    }

    /// <summary>每行字节数 = ceil(width / 8)。</summary>
    public int BytesPerRow => (Width + 7) / 8;
    public int ByteLength => BytesPerRow * Height;

    /// <summary>忠实复刻原实现：按行优先、从 MSB 到 LSB 组字节，<c>位=1</c> 表示要出光。</summary>
    public byte[] Pack()
    {
        var data = new byte[ByteLength];
        var bitMask = new byte[] { 0x80, 0x40, 0x20, 0x10, 0x08, 0x04, 0x02, 0x01 };
        int i = 0;
        for (int y = 0; y < Height; y++)
        {
            for (int bx = 0; bx < BytesPerRow; bx++)
            {
                byte b = 0;
                for (int k = 0; k < 8; k++)
                {
                    int x = bx * 8 + k;
                    if (x >= Width) continue;
                    if (_bits[y * Width + x]) b |= bitMask[k];
                }
                data[i++] = b;
            }
        }
        return data;
    }

    /// <summary>从打包字节还原（测试/调试用）。</summary>
    public static RasterMask Unpack(byte[] data, int width, int height)
    {
        int bpr = (width + 7) / 8;
        if (data.Length < bpr * height) throw new ArgumentException("数据长度不足");
        var m = new RasterMask(width, height);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                m[x, y] = (data[y * bpr + (x >> 3)] & (0x80 >> (x & 7))) != 0;
        return m;
    }
}
