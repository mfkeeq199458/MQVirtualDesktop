using System.Buffers.Binary;
using System.IO.Compression;

namespace MQVirtualDesktop;

/// <summary>验收截图共用尺寸检查。只为自建标记色样本解码一个像素。</summary>
internal static class VerificationImage
{
    public static (int Width, int Height) Size(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504E470D0A1A0A ||
            BinaryPrimitives.ReadInt32BigEndian(png[8..]) != 13 || !png.Slice(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException();
        int width = BinaryPrimitives.ReadInt32BigEndian(png[16..]);
        int height = BinaryPrimitives.ReadInt32BigEndian(png[20..]);
        if (width <= 0 || height <= 0) throw new InvalidDataException();
        return (width, height);
    }

    public static (int R, int G, int B) FirstPixel(ReadOnlySpan<byte> png)
    {
        if (Size(png) != (1, 1) || png[24] != 8 || png[25] is not (2 or 6) || png[26] != 0 || png[27] != 0 || png[28] != 0)
            throw new InvalidDataException();
        using var data = new MemoryStream();
        var chunks = png[33..];
        while (true)
        {
            if (chunks.Length < 12) throw new InvalidDataException();
            int length = BinaryPrimitives.ReadInt32BigEndian(chunks);
            if (length < 0 || length > chunks.Length - 12) throw new InvalidDataException();
            var kind = chunks.Slice(4, 4);
            if (kind.SequenceEqual("IEND"u8))
            {
                if (length != 0 || chunks.Length != 12 || data.Length == 0) throw new InvalidDataException();
                break;
            }
            if (kind.SequenceEqual("IDAT"u8)) data.Write(chunks.Slice(8, length));
            chunks = chunks[(length + 12)..];
        }
        data.Position = 0;
        using var decoded = new ZLibStream(data, CompressionMode.Decompress);
        // 首行首像素的预测值为零，滤波类型不影响该像素。必须正好有一个完整的 RGB 或 RGBA 像素。
        Span<byte> row = stackalloc byte[png[25] == 2 ? 4 : 5];
        decoded.ReadExactly(row);
        if (row[0] > 4 || decoded.ReadByte() != -1) throw new InvalidDataException();
        return (row[1], row[2], row[3]);
    }
}
