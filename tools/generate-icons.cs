#:package System.Drawing.Common@11.0.1
#:property NoWarn=CA1416

// Generates the AiProvider Router application icons (PNG + multi-size ICO).
// Usage: dotnet run --file tools/generate-icons.cs

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

try
{
    var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourcePath())!, ".."));
    var assets = Path.Combine(root, "src", "AiProviderRouter.App", "Assets");
    Directory.CreateDirectory(assets);

    int[] icoSizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
    WriteIco(Path.Combine(assets, "AppIcon.ico"), icoSizes, "#3B82F6", "#0D9488");
    WriteIco(Path.Combine(assets, "AppIconStopped.ico"), icoSizes, "#64748B", "#334155");

    using (var big = NewIconBitmap(256, "#3B82F6", "#0D9488"))
    {
        big.Save(Path.Combine(assets, "AppIcon.png"), ImageFormat.Png);
    }

    foreach (var file in new DirectoryInfo(assets).GetFiles().OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
    {
        Console.WriteLine($"{file.Name,-24} {file.Length,8} bytes");
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    Environment.ExitCode = 1;
}

static string SourcePath([CallerFilePath] string path = "") => path;

static GraphicsPath NewRoundedRectPath(float x, float y, float w, float h, float r)
{
    var path = new GraphicsPath();
    var d = 2 * r;
    path.AddArc(x, y, d, d, 180, 90);
    path.AddArc(x + w - d, y, d, d, 270, 90);
    path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
    path.AddArc(x, y + h - d, d, d, 90, 90);
    path.CloseFigure();
    return path;
}

static Bitmap NewIconBitmap(int size, string topColor, string bottomColor)
{
    var top = ColorTranslator.FromHtml(topColor);
    var bottom = ColorTranslator.FromHtml(bottomColor);

    var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using var graphics = Graphics.FromImage(bitmap);
    graphics.SmoothingMode = SmoothingMode.AntiAlias;
    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
    graphics.CompositingQuality = CompositingQuality.HighQuality;
    graphics.Clear(Color.Transparent);

    var pad = size * 0.045f;
    using (var rect = NewRoundedRectPath(pad, pad, size - 2 * pad, size - 2 * pad, size * 0.22f))
    using (var gradient = new LinearGradientBrush(
        new PointF(0, 0),
        new PointF(size, size),
        top,
        bottom))
    {
        graphics.FillPath(gradient, rect);
    }

    // Soft top highlight for depth.
    using (var highlightRect = NewRoundedRectPath(
        pad * 1.5f,
        pad * 1.5f,
        size - 3 * pad,
        (size - 3 * pad) * 0.48f,
        size * 0.18f))
    using (var highlight = new SolidBrush(Color.FromArgb(26, 255, 255, 255)))
    {
        graphics.FillPath(highlight, highlightRect);
    }

    // Route glyph: two inputs merge into one output.
    var penWidth = Math.Max(1.15f, size * 0.068f);
    using var pen = new Pen(Color.White, penWidth)
    {
        StartCap = LineCap.Round,
        EndCap = LineCap.Round,
        LineJoin = LineJoin.Round,
    };

    var ax = size * 0.265f;
    var ay = size * 0.335f;
    var bx = size * 0.265f;
    var by = size * 0.665f;
    var mx = size * 0.435f;
    var jx = size * 0.585f;
    var jy = size * 0.5f;
    var ox = size * 0.715f;
    var oy = size * 0.5f;

    graphics.DrawLine(pen, ax, ay, mx, ay);
    graphics.DrawLine(pen, mx, ay, jx, jy);
    graphics.DrawLine(pen, bx, by, mx, by);
    graphics.DrawLine(pen, mx, by, jx, jy);
    graphics.DrawLine(pen, jx, jy, ox, oy);

    using var white = new SolidBrush(Color.White);
    var inputRadius = size * 0.068f;
    graphics.FillEllipse(white, ax - inputRadius, ay - inputRadius, 2 * inputRadius, 2 * inputRadius);
    graphics.FillEllipse(white, bx - inputRadius, by - inputRadius, 2 * inputRadius, 2 * inputRadius);

    var outputRadius = size * 0.105f;
    graphics.FillEllipse(white, ox - outputRadius, oy - outputRadius, 2 * outputRadius, 2 * outputRadius);

    using var innerBrush = new SolidBrush(top);
    var innerRadius = size * 0.045f;
    graphics.FillEllipse(innerBrush, ox - innerRadius, oy - innerRadius, 2 * innerRadius, 2 * innerRadius);

    return bitmap;
}

static void WriteIco(string path, int[] sizes, string topColor, string bottomColor)
{
    var frames = new List<(int Size, byte[] Png)>();
    foreach (var size in sizes)
    {
        using var bitmap = NewIconBitmap(size, topColor, bottomColor);
        using var memory = new MemoryStream();
        bitmap.Save(memory, ImageFormat.Png);
        frames.Add((size, memory.ToArray()));
    }

    using var stream = File.Create(path);
    using var writer = new BinaryWriter(stream);
    writer.Write((ushort)0); // reserved
    writer.Write((ushort)1); // icon
    writer.Write((ushort)frames.Count);

    var offset = 6 + 16 * frames.Count;
    foreach (var frame in frames)
    {
        writer.Write((byte)(frame.Size >= 256 ? 0 : frame.Size));
        writer.Write((byte)(frame.Size >= 256 ? 0 : frame.Size));
        writer.Write((byte)0); // palette count
        writer.Write((byte)0); // reserved
        writer.Write((ushort)1); // color planes
        writer.Write((ushort)32); // bits per pixel
        writer.Write((uint)frame.Png.Length);
        writer.Write((uint)offset);
        offset += frame.Png.Length;
    }

    foreach (var frame in frames)
    {
        writer.Write(frame.Png);
    }
}
