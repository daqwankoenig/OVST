// Makes SYNTHETIC drone-style test photos (roof-like texture + noise) for the OVST photo-viewing spike.
// They are not real photographs and contain no inspection data. Output goes to TestData\ (ignored by Git).
//
// Usage (from C:\Dev\OVST):
//   dotnet run --project spikes\PhotoSpike.Generator -c Release -- TestData\PhotoSpike
//   dotnet run --project spikes\PhotoSpike.Generator -c Release -- TestData\PhotoSpike stress
// "baseline" (default): 30 photos, ~9-12 MP, mixed aspect ratios, about 5-8 MB each (like the user's drone).
// "stress": 20 photos at 48 MP (8000 x 6000), headroom test.
// "exif": 8 smaller photos whose pixels are stored rotated and carry an EXIF Orientation tag (1, 3, 6, 8), like a
//         phone or drone that rotates by tag. A correct viewer shows every one upright with "UPRIGHT" readable.

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

var outRoot = args.Length > 0 ? args[0] : Path.Combine("TestData", "PhotoSpike");
var set = args.Length > 1 ? args[1].ToLowerInvariant() : "baseline";

if (set == "exif") { MakeExifSet(outRoot); return; }

(string Name, int W, int H)[] plan = set switch
{
    "stress" => Enumerable.Range(1, 20).Select(i => ("stress", 8000, 6000)).ToArray(),
    _ => Enumerable.Range(1, 30).Select(i => i switch
    {
        <= 20 => ("16x9", 4000, 2250),   // the user's drone default
        <= 26 => ("4x3", 4000, 3000),
        <= 28 => ("2x1", 4000, 2000),
        _ => ("1x1", 3000, 3000),
    }).ToArray(),
};

var dir = Path.Combine(outRoot, set);
Directory.CreateDirectory(dir);
var jpeg = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
var quality = new EncoderParameters(1);
quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);

long totalBytes = 0;
var clock = Stopwatch.StartNew();
for (var i = 0; i < plan.Length; i++)
{
    var (shape, w, h) = plan[i];
    var path = Path.Combine(dir, $"IMG_{i + 1:000}_{shape}.jpg");
    using (var bmp = Render(w, h, seed: 1000 + i, label: $"{set.ToUpperInvariant()} #{i + 1}  {w}x{h}"))
        bmp.Save(path, jpeg, quality);
    var size = new FileInfo(path).Length;
    totalBytes += size;
    Console.WriteLine($"{Path.GetFileName(path),-26} {w}x{h}  {size / 1_000_000.0:0.0} MB");
}
Console.WriteLine($"Done: {plan.Length} photos, {totalBytes / 1_000_000.0:0} MB total, {clock.Elapsed.TotalSeconds:0}s -> {Path.GetFullPath(dir)}");

static Bitmap Render(int w, int h, int seed, string label)
{
    var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
    var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
    var rng = new Random(seed);
    var row = new byte[Math.Abs(data.Stride)];
    var toneShift = rng.Next(0, 30);
    for (var y = 0; y < h; y++)
    {
        var band = y / 40;
        for (var x = 0; x < w; x++)
        {
            var tile = x / 120;
            var baseTone = 100 + toneShift + ((band * 37 + tile * 91 + (band * tile) % 13 * 7) % 40); // shingle-like tiles
            var o = x * 3;
            row[o + 0] = Clamp(baseTone - 6 + rng.Next(-45, 46)); // B
            row[o + 1] = Clamp(baseTone + rng.Next(-45, 46));     // G
            row[o + 2] = Clamp(baseTone + 8 + rng.Next(-45, 46)); // R
        }
        Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, w * 3);
    }
    bmp.UnlockBits(data);

    using var g = Graphics.FromImage(bmp);
    using var font = new Font("Segoe UI", Math.Max(24, h / 30), FontStyle.Bold, GraphicsUnit.Pixel);
    g.DrawString(label, font, Brushes.Black, 22, 22);
    g.DrawString(label, font, Brushes.White, 20, 20);
    return bmp;

    static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}


static void MakeExifSet(string outRoot)
{
    var dir = Path.Combine(outRoot, "exif");
    Directory.CreateDirectory(dir);
    var jpeg = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
    var quality = new EncoderParameters(1);
    quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);

    var n = 0;
    foreach (var (w, h) in new[] { (4000, 3000), (4000, 2250) })
    foreach (var orientation in new[] { 1, 3, 6, 8 })
    {
        n++;
        // Draw the picture the way it SHOULD look when displayed, then store it rotated the opposite way.
        using var bmp = Render(w, h, seed: 2000 + n, label: $"UPRIGHT  EXIF {orientation}  {w}x{h}");
        using (var g = Graphics.FromImage(bmp))
        using (var big = new Font("Segoe UI", h / 8, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.DrawString("TOP", big, Brushes.Yellow, w / 2 - h / 6, 10);        // must be at the top when shown correctly
            g.FillRectangle(Brushes.Red, 0, h - h / 6, h / 6, h / 6);           // red square = bottom-left corner
        }
        bmp.RotateFlip(orientation switch
        {
            3 => RotateFlipType.Rotate180FlipNone,
            6 => RotateFlipType.Rotate270FlipNone, // viewer must rotate 90 clockwise to undo
            8 => RotateFlipType.Rotate90FlipNone,  // viewer must rotate 90 counter-clockwise to undo
            _ => RotateFlipType.RotateNoneFlipNone,
        });

        using var ms = new MemoryStream();
        bmp.Save(ms, jpeg, quality);
        var path = Path.Combine(dir, $"IMG_{n:000}_exif{orientation}_{w}x{h}.jpg");
        File.WriteAllBytes(path, WithOrientation(ms.ToArray(), orientation));
        Console.WriteLine($"{Path.GetFileName(path),-30} stored {bmp.Width}x{bmp.Height}  orientation tag {orientation}");
    }
    Console.WriteLine($"Done: 8 EXIF test photos -> {Path.GetFullPath(dir)}");
}

/// <summary>Inserts a minimal EXIF block holding only the Orientation tag (big-endian TIFF) right after the JPEG header.</summary>
static byte[] WithOrientation(byte[] jpegBytes, int orientation)
{
    byte[] exif =
    [
        0xFF, 0xE1, 0x00, 0x22,                         // APP1 marker, length 34
        0x45, 0x78, 0x69, 0x66, 0x00, 0x00,             // "Exif\0\0"
        0x4D, 0x4D, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // TIFF header: big-endian, IFD0 at offset 8
        0x00, 0x01,                                     // one entry
        0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, // tag 0x0112 Orientation, SHORT, count 1
        0x00, (byte)orientation, 0x00, 0x00,            // value
        0x00, 0x00, 0x00, 0x00,                         // no next IFD
    ];
    // Put it after an existing JFIF (APP0) segment if there is one, else right after the start-of-image marker.
    var insertAt = 2;
    if (jpegBytes[2] == 0xFF && jpegBytes[3] == 0xE0) insertAt = 4 + ((jpegBytes[4] << 8) | jpegBytes[5]);
    return [.. jpegBytes[..insertAt], .. exif, .. jpegBytes[insertAt..]];
}
