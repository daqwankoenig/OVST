using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public sealed class ImageOrientationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_ParsesEveryExifOrientationInBothByteOrders(bool littleEndian)
    {
        for (var value = 1; value <= 8; value++)
        {
            using var stream = new MemoryStream(CreateJpeg(value, littleEndian));

            Assert.Equal((ExifOrientation)value, ImageOrientation.Read(stream));
        }
    }

    [Fact]
    public void Read_ReturnsNormalWhenExifIsMissingOrInvalid()
    {
        var cases = new[]
        {
            new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 },
            CreateJpegWithApp1("Xxif\0\0"u8.ToArray()),
            new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10, 0x45, 0x78 },
            new byte[] { 0x12, 0x34, 0x56, 0x78 },
            [],
            CreateJpeg(9, littleEndian: true),
        };

        foreach (var bytes in cases)
        {
            using var stream = new MemoryStream(bytes);
            Assert.Equal(ExifOrientation.Normal, ImageOrientation.Read(stream));
        }
    }

    [Fact]
    public void Read_StopsAtStartOfScan()
    {
        using var stream = new MemoryStream(
            [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);

        Assert.Equal(ExifOrientation.Normal, ImageOrientation.Read(stream));
    }

    [Fact]
    public void Read_PathDoesNotModifyFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            var original = CreateJpeg(6, littleEndian: true);
            File.WriteAllBytes(path, original);
            var expectedLastWriteTime = DateTime.UtcNow.AddMinutes(-5);
            File.SetLastWriteTimeUtc(path, expectedLastWriteTime);

            Assert.Equal(ExifOrientation.Rotate90, ImageOrientation.Read(path));

            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(expectedLastWriteTime, File.GetLastWriteTimeUtc(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Read_PathThrowsWhenFileIsMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        Assert.Throws<FileNotFoundException>(() => ImageOrientation.Read(path));
    }

    [Theory]
    [InlineData(ExifOrientation.Normal, 0, false, 640, 480)]
    [InlineData(ExifOrientation.MirrorHorizontal, 0, true, 640, 480)]
    [InlineData(ExifOrientation.Rotate180, 180, false, 640, 480)]
    [InlineData(ExifOrientation.MirrorVertical, 180, true, 640, 480)]
    [InlineData(ExifOrientation.Transpose, 90, true, 480, 640)]
    [InlineData(ExifOrientation.Rotate90, 90, false, 480, 640)]
    [InlineData(ExifOrientation.Transverse, 270, true, 480, 640)]
    [InlineData(ExifOrientation.Rotate270, 270, false, 480, 640)]
    [InlineData(ExifOrientation.Unknown, 0, false, 640, 480)]
    public void TransformAndDisplaySize_DescribeUprightImage(
        ExifOrientation orientation,
        int degrees,
        bool flipHorizontal,
        int width,
        int height)
    {
        Assert.Equal((degrees, flipHorizontal), ImageOrientation.TransformFor(orientation));
        Assert.Equal((width, height), ImageOrientation.DisplaySize(640, 480, orientation));
    }

    private static byte[] CreateJpeg(int orientation, bool littleEndian)
    {
        var tiff = new byte[26];
        tiff[0] = littleEndian ? (byte)'I' : (byte)'M';
        tiff[1] = tiff[0];
        WriteUInt16(tiff, 2, 42, littleEndian);
        WriteUInt32(tiff, 4, 8, littleEndian);
        WriteUInt16(tiff, 8, 1, littleEndian);
        WriteUInt16(tiff, 10, 0x0112, littleEndian);
        WriteUInt16(tiff, 12, 3, littleEndian);
        WriteUInt32(tiff, 14, 1, littleEndian);
        WriteUInt16(tiff, 18, orientation, littleEndian);
        WriteUInt32(tiff, 22, 0, littleEndian);
        return CreateJpegWithApp1([.. "Exif\0\0"u8, .. tiff]);
    }

    private static byte[] CreateJpegWithApp1(byte[] payload)
    {
        var length = payload.Length + 2;
        return
        [
            0xFF, 0xD8,
            0xFF, 0xE1, (byte)(length >> 8), (byte)length,
            .. payload,
            0xFF, 0xD9,
        ];
    }

    private static void WriteUInt16(byte[] data, int offset, int value, bool littleEndian)
    {
        if (littleEndian)
        {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
        }
        else
        {
            data[offset] = (byte)(value >> 8);
            data[offset + 1] = (byte)value;
        }
    }

    private static void WriteUInt32(byte[] data, int offset, uint value, bool littleEndian)
    {
        for (var index = 0; index < 4; index++)
        {
            var shift = littleEndian ? index * 8 : (3 - index) * 8;
            data[offset + index] = (byte)(value >> shift);
        }
    }
}
