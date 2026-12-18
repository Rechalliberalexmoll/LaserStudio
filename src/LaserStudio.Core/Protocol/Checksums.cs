using System.Buffers.Binary;

namespace LaserStudio.Core.Protocol;

public static class Checksums
{
    /// <summary>
    /// 协议帧校验：对不含校验字节的全部前缀字节求和，取低 16 位，大端。
    /// 对应原实现 Quan_ju.jiao_yan / mainJFrame.jiao_yan：把 sum 的 (sum>>8) 和 (sum&0xFF) 写到末尾两字节。
    /// </summary>
    public static ushort PrefixSum16(ReadOnlySpan<byte> prefix)
    {
        int sum = 0;
        for (int i = 0; i < prefix.Length; i++) sum += prefix[i];
        return (ushort)(sum & 0xFFFF);
    }

    public static void WritePrefixSum16(Span<byte> frame)
    {
        ushort sum = PrefixSum16(frame[..^2]);
        frame[^2] = (byte)(sum >> 8);
        frame[^1] = (byte)(sum & 0xFF);
    }

    public static bool VerifyPrefixSum16(ReadOnlySpan<byte> frame) =>
        frame.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(frame[^2..]) == PrefixSum16(frame[..^2]);
}
