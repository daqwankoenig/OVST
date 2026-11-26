// Makes SYNTHETIC drone-style test photos (roof-like texture + noise) for the OVST photo-viewing spike.
// They are not real photographs and contain no inspection data. Output goes to TestData\ (ignored by Git).
//
// Usage (from C:\Dev\OVST):
//   dotnet run --project spikes\PhotoSpike.Generator -c Release -- TestData\PhotoSpike
//   dotnet run --project spikes\PhotoSpike.Generator -c Release -- TestData\PhotoSpike stress
// "baseline" (default): 30 photos, ~9-12 MP, mixed aspect ratios, about 5-8 MB each (like the user's drone).
// "stress": 20 photos at 48 MP (8000 x 6000), headroom test.

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

var outRoot = args.Length > 0 ? args[0] : Path.Combine("TestData", "PhotoSpike");
var set = args.Length > 1 ? args[1].ToLowerInvariant() : "baseline";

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
