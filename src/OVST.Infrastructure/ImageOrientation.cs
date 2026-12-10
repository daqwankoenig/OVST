namespace OVST.Infrastructure;

public enum ExifOrientation
{
    Unknown = 0,
    Normal = 1,
    MirrorHorizontal = 2,
    Rotate180 = 3,
    MirrorVertical = 4,
    Transpose = 5,
    Rotate90 = 6,
    Transverse = 7,
    Rotate270 = 8,
}

/// <summary>Reads JPEG EXIF orientation without changing the source image.</summary>
public static class ImageOrientation
{
    private const int MaxHeaderBytes = 64 * 1024;
    private static ReadOnlySpan<byte> ExifSignature => [0x45, 0x78, 0x69, 0x66, 0x00, 0x00];

    public static ExifOrientation Read(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The JPEG file was not found.", path);

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(stream);
    }

    public static ExifOrientation Read(Stream jpeg)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        var reader = new HeaderReader(jpeg, MaxHeaderBytes);

        try
        {
            if (reader.ReadByte() != 0xFF || reader.ReadByte() != 0xD8) return ExifOrientation.Normal;

            while (true)
            {
                if (reader.ReadByte() != 0xFF) return ExifOrientation.Normal;

                int marker;
                do marker = reader.ReadByte();
                while (marker == 0xFF);

                if (marker < 0 || marker == 0x00 || marker == 0xD9 || marker == 0xDA)
                    return ExifOrientation.Normal;

                if (marker is 0x01 or >= 0xD0 and <= 0xD8) continue;

                var lengthHigh = reader.ReadByte();
                var lengthLow = reader.ReadByte();
                if (lengthHigh < 0 || lengthLow < 0) return ExifOrientation.Normal;

                var segmentLength = (lengthHigh << 8) | lengthLow;
                if (segmentLength < 2) return ExifOrientation.Normal;
                var payloadLength = segmentLength - 2;

                if (marker == 0xE1)
                {
                    var payload = new byte[payloadLength];
                    if (!reader.ReadExactly(payload)) return ExifOrientation.Normal;
                    var orientation = ParseExif(payload);
                    if (orientation.HasValue) return orientation.Value;
                }
                else if (!reader.Skip(payloadLength))
                {
                    return ExifOrientation.Normal;
                }
            }
        }
        catch (IOException)
        {
            return ExifOrientation.Normal;
        }
    }

    /// <summary>
    /// Describes the upright transform. Vertical mirroring is represented as a 180-degree rotation
    /// followed by a horizontal flip; transpose and transverse use the same rotation/flip convention.
    /// </summary>
    public static (int RotationDegrees, bool FlipHorizontal) TransformFor(ExifOrientation orientation) =>
        orientation switch
        {
            ExifOrientation.MirrorHorizontal => (0, true),
            ExifOrientation.Rotate180 => (180, false),
            ExifOrientation.MirrorVertical => (180, true),
            ExifOrientation.Transpose => (90, true),
            ExifOrientation.Rotate90 => (90, false),
            ExifOrientation.Transverse => (270, true),
            ExifOrientation.Rotate270 => (270, false),
            _ => (0, false),
        };

    public static (int Width, int Height) DisplaySize(
        int storedWidth,
        int storedHeight,
        ExifOrientation orientation) =>
        orientation is ExifOrientation.Transpose
            or ExifOrientation.Rotate90
            or ExifOrientation.Transverse
            or ExifOrientation.Rotate270
            ? (storedHeight, storedWidth)
            : (storedWidth, storedHeight);

    private static ExifOrientation? ParseExif(byte[] payload)
    {
        if (payload.Length < ExifSignature.Length + 8
            || !payload.AsSpan(0, ExifSignature.Length).SequenceEqual(ExifSignature))
            return null;

        var tiff = payload.AsSpan(ExifSignature.Length);
        var littleEndian = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
        var bigEndian = tiff[0] == (byte)'M' && tiff[1] == (byte)'M';
        if (!littleEndian && !bigEndian) return null;
        if (ReadUInt16(tiff, 2, littleEndian) != 42) return null;

        var ifdOffset = ReadUInt32(tiff, 4, littleEndian);
        if (ifdOffset > int.MaxValue) return null;
        var ifd = (int)ifdOffset;
        if (ifd > tiff.Length - 2) return null;

        var entryCount = ReadUInt16(tiff, ifd, littleEndian);
        var entriesStart = ifd + 2;
        if (entryCount > (tiff.Length - entriesStart) / 12) return null;

        for (var index = 0; index < entryCount; index++)
        {
            var entry = entriesStart + index * 12;
            if (ReadUInt16(tiff, entry, littleEndian) != 0x0112) continue;
            if (ReadUInt16(tiff, entry + 2, littleEndian) != 3
                || ReadUInt32(tiff, entry + 4, littleEndian) != 1)
                return ExifOrientation.Normal;

            var value = ReadUInt16(tiff, entry + 8, littleEndian);
            return value is >= 1 and <= 8 ? (ExifOrientation)value : ExifOrientation.Normal;
        }

        return null;
    }

    private static int ReadUInt16(ReadOnlySpan<byte> data, int offset, bool littleEndian) =>
        littleEndian
            ? data[offset] | (data[offset + 1] << 8)
            : (data[offset] << 8) | data[offset + 1];

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool littleEndian) =>
        littleEndian
            ? (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24))
            : ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16)
                | ((uint)data[offset + 2] << 8) | data[offset + 3];

    private sealed class HeaderReader(Stream stream, int byteLimit)
    {
        private int _bytesRead;

        public int ReadByte()
        {
            if (_bytesRead >= byteLimit) return -1;
            var value = stream.ReadByte();
            if (value >= 0) _bytesRead++;
            return value;
        }

        public bool ReadExactly(Span<byte> buffer)
        {
            for (var index = 0; index < buffer.Length; index++)
            {
                var value = ReadByte();
                if (value < 0) return false;
                buffer[index] = (byte)value;
            }

            return true;
        }

        public bool Skip(int length)
        {
            for (var index = 0; index < length; index++)
                if (ReadByte() < 0)
                    return false;

            return true;
        }
    }
}
