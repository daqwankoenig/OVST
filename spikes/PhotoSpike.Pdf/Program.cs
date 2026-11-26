// OVST PDF spike. Usage (from C:\Dev\OVST), after making the baseline and exif photo sets:
//   dotnet run --project spikes\PhotoSpike.Pdf -c Release -- TestData\PhotoSpike\baseline TestData\PhotoSpike\exif
// Writes three PDFs to TestData\PhotoSpike\pdf and prints size, time and memory for each:
//   spike-reduced-1up.pdf   one photo per page, photos shrunk to 1600 px (orientation baked in)
//   spike-reduced-4up.pdf   four photos per page, same shrunk photos
//   spike-original-1up.pdf  one photo per page, the ORIGINAL JPEG bytes embedded; orientation applied by the PDF page
// Open the PDFs and check: every exif photo shows "TOP" at the top with the red square at the bottom-left.

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

GlobalFontSettings.UseWindowsFontsUnderWindows = true; // core build needs a font source; Windows fonts for the spike

var folders = args.Where(a => Directory.Exists(a)).ToArray();
if (folders.Length == 0) { Console.WriteLine("Usage: PhotoSpike.Pdf <photo folder> [more folders]"); return 1; }

var photos = folders
    .SelectMany(f => Directory.EnumerateFiles(f, "*.jpg").Order(StringComparer.OrdinalIgnoreCase))
    .ToArray();
var outDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(folders[0].TrimEnd('\\', '/')))!, "pdf");
Directory.CreateDirectory(outDir);
Console.WriteLine($"{photos.Length} photos from {folders.Length} folder(s). Output: {outDir}\n");

Run("spike-reduced-1up.pdf", reduced: true, perPage: 1);
Run("spike-reduced-4up.pdf", reduced: true, perPage: 4);
Run("spike-original-1up.pdf", reduced: false, perPage: 1);
return 0;

void Run(string fileName, bool reduced, int perPage)
{
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var path = Path.Combine(outDir, fileName);
    var total = Stopwatch.StartNew();
    var temps = new List<string>();
    var images = new List<XImage>();
    var prepMs = 0L;
    try
    {
        // 1. Prepare the image each page will use.
        var sw = Stopwatch.StartNew();
        var items = new List<(XImage Image, int Orientation, string Caption)>();
        for (var i = 0; i < photos.Length; i++)
        {
            var orientation = ReadOrientation(photos[i]);
            string source = photos[i];
            if (reduced)
            {
                source = Path.Combine(Path.GetTempPath(), $"ovst-pdf-{Guid.NewGuid():N}.jpg");
                temps.Add(source);
                MakeReducedCopy(photos[i], source, orientation, 1600); // orientation baked into the pixels
                orientation = 1;
            }
            var img = XImage.FromFile(source);
            images.Add(img);
            items.Add((img, orientation, $"Photo {i + 1} of {photos.Length}  -  {Path.GetFileName(photos[i])}"));
        }
        prepMs = sw.ElapsedMilliseconds;

        // 2. Cover/summary page with MigraDoc (flowing text and a table).
        sw.Restart();
        var renderer = new PdfDocumentRenderer { Document = BuildCover(photos.Length, reduced, perPage) };
        renderer.RenderDocument();
        var pdf = renderer.PdfDocument;
        var coverMs = sw.ElapsedMilliseconds;

        // 3. Photo pages with PDFsharp drawing (lets us rotate an embedded JPEG without re-encoding it).
        sw.Restart();
        AddPhotoPages(pdf, items, perPage);
        var pagesMs = sw.ElapsedMilliseconds;

        // 4. Save.
        sw.Restart();
        pdf.Info.Title = "OVST PDF spike (synthetic test photos)";
        var pageCount = pdf.PageCount; // must be read before Save: a saved document can no longer be inspected
        pdf.Save(path);
        var saveMs = sw.ElapsedMilliseconds;

        using var p = Process.GetCurrentProcess();
        p.Refresh();
        Console.WriteLine($"{fileName}");
        Console.WriteLine($"   size {new FileInfo(path).Length / 1_000_000.0:F1} MB, {pageCount} pages");
        Console.WriteLine($"   time: prepare photos {prepMs} ms, cover {coverMs} ms, photo pages {pagesMs} ms, save {saveMs} ms, total {total.ElapsedMilliseconds} ms");
        Console.WriteLine($"   memory: working set {p.WorkingSet64 / 1_048_576} MB, peak so far {p.PeakWorkingSet64 / 1_048_576} MB\n");
    }
    finally
    {
        foreach (var img in images) img.Dispose();
        foreach (var t in temps) { try { File.Delete(t); } catch (IOException) { } }
    }
}

static Document BuildCover(int photoCount, bool reduced, int perPage)
{
    var doc = new Document();
    doc.Styles["Normal"]!.Font.Name = "Arial";
    var sec = doc.AddSection();
    sec.PageSetup.PageFormat = PageFormat.Letter;
    sec.PageSetup.LeftMargin = sec.PageSetup.RightMargin = Unit.FromCentimeter(2);

    var title = sec.AddParagraph("OVST inspection report - layout spike");
    title.Format.Font.Size = 20; title.Format.Font.Bold = true; title.Format.SpaceAfter = 12;
    sec.AddParagraph("Synthetic test photos only. This page tests flowing text and a table; the pages after it test photo layout.");
    sec.AddParagraph().Format.SpaceAfter = 8;

    var table = sec.AddTable();
    table.Borders.Width = 0.5;
    table.AddColumn(Unit.FromCentimeter(5)); table.AddColumn(Unit.FromCentimeter(11));
    void Row(string a, string b) { var r = table.AddRow(); r.Cells[0].AddParagraph(a).Format.Font.Bold = true; r.Cells[1].AddParagraph(b); }
    Row("Photos", photoCount.ToString());
    Row("Photos per page", perPage.ToString());
    Row("Photo handling", reduced ? "Reduced to 1600 px, orientation applied to pixels" : "Original JPEG embedded, orientation applied by the page");
    Row("Generated", DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
    return doc;
}

static void AddPhotoPages(PdfDocument pdf, List<(XImage Image, int Orientation, string Caption)> items, int perPage)
{
    const double margin = 36, captionH = 16, gap = 10;
    var font = new XFont("Arial", 9, XFontStyleEx.Regular);
    var cols = perPage == 4 ? 2 : 1;
    var rows = perPage == 4 ? 2 : 1;

    for (var start = 0; start < items.Count; start += perPage)
    {
        var page = pdf.AddPage();
        page.Size = PageSize.Letter;
        using var gfx = XGraphics.FromPdfPage(page);
        var cellW = (page.Width.Point - 2 * margin - (cols - 1) * gap) / cols;
        var cellH = (page.Height.Point - 2 * margin - (rows - 1) * gap) / rows;

        for (var k = 0; k < perPage && start + k < items.Count; k++)
        {
            var (image, orientation, caption) = items[start + k];
            var x = margin + (k % cols) * (cellW + gap);
            var y = margin + (k / cols) * (cellH + gap);
            gfx.DrawString(caption, font, XBrushes.Black, new XRect(x, y, cellW, captionH), XStringFormats.TopLeft);
            DrawOriented(gfx, image, orientation, new XRect(x, y + captionH, cellW, cellH - captionH));
        }
    }
}

/// <summary>Draws a photo upright inside a box. The stored pixels are rotated/flipped by the page transform, so an embedded JPEG is never re-encoded.</summary>
static void DrawOriented(XGraphics gfx, XImage image, int orientation, XRect box)
{
    double w = image.PixelWidth, h = image.PixelHeight;
    var swap = orientation >= 5;
    var shownW = swap ? h : w;
    var shownH = swap ? w : h;
    var scale = Math.Min(box.Width / shownW, box.Height / shownH);
    double drawW = w * scale, drawH = h * scale; // stored size at this scale

    gfx.Save();
    gfx.TranslateTransform(box.X + box.Width / 2, box.Y + box.Height / 2);
    // Transform calls apply to the picture in reverse order (last call first).
    switch (orientation)
    {
        case 2: gfx.ScaleTransform(-1, 1); break;
        case 3: gfx.RotateTransform(180); break;
        case 4: gfx.ScaleTransform(1, -1); break;
        case 5: gfx.ScaleTransform(-1, 1); gfx.RotateTransform(90); break;
        case 6: gfx.RotateTransform(90); break;
        case 7: gfx.ScaleTransform(-1, 1); gfx.RotateTransform(270); break;
        case 8: gfx.RotateTransform(270); break;
    }
    gfx.DrawImage(image, -drawW / 2, -drawH / 2, drawW, drawH);
    gfx.Restore();
}

/// <summary>Spike-only: shrink so the longest edge is maxEdge and bake the orientation into the pixels (production will use SkiaSharp).</summary>
static void MakeReducedCopy(string source, string target, int orientation, int maxEdge)
{
    using var original = System.Drawing.Image.FromFile(source);
    using var upright = new Bitmap(original);
    upright.RotateFlip(orientation switch
    {
        2 => RotateFlipType.RotateNoneFlipX,
        3 => RotateFlipType.Rotate180FlipNone,
        4 => RotateFlipType.RotateNoneFlipY,
        5 => RotateFlipType.Rotate90FlipX,
        6 => RotateFlipType.Rotate90FlipNone,
        7 => RotateFlipType.Rotate270FlipX,
        8 => RotateFlipType.Rotate270FlipNone,
        _ => RotateFlipType.RotateNoneFlipNone,
    });
    var scale = Math.Min(1.0, maxEdge / (double)Math.Max(upright.Width, upright.Height));
    using var small = new Bitmap(Math.Max(1, (int)(upright.Width * scale)), Math.Max(1, (int)(upright.Height * scale)));
    using (var g = Graphics.FromImage(small))
    {
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(upright, 0, 0, small.Width, small.Height);
    }
    var jpeg = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
    var q = new EncoderParameters(1);
    q.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
    small.Save(target, jpeg, q);
}

/// <summary>Reads only the EXIF Orientation tag (1..8); 1 when absent. Same logic as the viewer spike. Never modifies the file.</summary>
static int ReadOrientation(string path)
{
    try
    {
        var buf = new byte[65536];
        int n;
        using (var f = File.OpenRead(path)) n = f.Read(buf, 0, buf.Length);
        var pos = 2;
        while (pos + 4 < n && buf[pos] == 0xFF)
        {
            var marker = buf[pos + 1];
            var len = (buf[pos + 2] << 8) | buf[pos + 3];
            if (marker == 0xE1 && pos + 10 < n && buf[pos + 4] == 'E' && buf[pos + 5] == 'x' && buf[pos + 6] == 'i' && buf[pos + 7] == 'f')
            {
                var t = pos + 10;
                var big = buf[t] == 'M';
                int U16(int at) => big ? (buf[at] << 8) | buf[at + 1] : buf[at] | (buf[at + 1] << 8);
                int U32(int at) => big ? (buf[at] << 24) | (buf[at + 1] << 16) | (buf[at + 2] << 8) | buf[at + 3]
                                       : buf[at] | (buf[at + 1] << 8) | (buf[at + 2] << 16) | (buf[at + 3] << 24);
                var ifd = t + U32(t + 4);
                var count = U16(ifd);
                for (var e = 0; e < count; e++)
                {
                    var entry = ifd + 2 + e * 12;
                    if (entry + 12 > n) break;
                    if (U16(entry) == 0x0112) { var v = U16(entry + 8); return v is >= 1 and <= 8 ? v : 1; }
                }
                return 1;
            }
            pos += 2 + len;
        }
    }
    catch (Exception ex) when (ex is IOException or IndexOutOfRangeException) { }
    return 1;
}
