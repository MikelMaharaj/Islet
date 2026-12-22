using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Islet;

public class Clip : INotifyPropertyChanged
{
    public string? Text { get; init; }
    public List<string>? Files { get; init; }
    /// Pictures are kept as PNG bytes plus a small preview: a raw 1440p screenshot is 14 MB, its PNG is often under 1 MB.
    public byte[]? Picture { get; init; }
    public BitmapSource? Thumb { get; init; }
    public string? Png { get; set; }
    int _w, _h;
    string _hash = "";
    public DateTime At { get; set; } = DateTime.Now;
    bool _pinned;
    public bool Pinned { get => _pinned; set { _pinned = value; PropertyChanged?.Invoke(this, new(null)); } }
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Preview =>
        Files is { Count: 1 } ? Path.GetFileName(Files[0].TrimEnd('\\')) :
        Files != null ? $"{Files.Count} files, {Path.GetFileName(Files[0].TrimEnd('\\'))} and more" :
        Picture != null ? $"Picture, {_w} × {_h}" :
        string.Join(' ', Text![..Math.Min(Text!.Length, 300)].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public Visibility ThumbVis => Picture == null ? Visibility.Collapsed : Visibility.Visible;
    public string PinGlyph => Pinned ? "\uE77A" : "\uE718";
    public string PinTip => Pinned ? "Unpin" : "Pin";
    public string Age => Pinned ? "Pinned" : (DateTime.Now - At) switch
    {
        { TotalMinutes: < 1 } => "now", { TotalHours: < 1 } t => $"{(int)t.TotalMinutes} min", { TotalDays: < 1 } t => $"{(int)t.TotalHours} h", _ => At.ToString("M")
    };

    public bool Same(Clip o) =>
        Text != null ? Text == o.Text :
        Files != null ? o.Files != null && Files.SequenceEqual(o.Files) :
        o.Picture != null && _hash == o._hash;

    /// Safe to call from any thread with a frozen bitmap.
    public static Clip FromImage(BitmapSource image, byte[]? png = null)
    {
        var src = new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        // Hash in strips so a big picture never needs a second full-size copy.
        var row = new byte[src.PixelWidth * 4 * 64];
        for (var y = 0; y < src.PixelHeight; y += 64)
        {
            var n = Math.Min(64, src.PixelHeight - y);
            src.CopyPixels(new Int32Rect(0, y, src.PixelWidth, n), row, src.PixelWidth * 4, 0);
            sha.AppendData(row, 0, n * src.PixelWidth * 4);
        }
        if (png == null)
        {
            using var ms = new MemoryStream();
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            enc.Save(ms);
            png = ms.ToArray();
        }
        var k = Math.Min(1, Math.Min(220.0 / src.PixelWidth, 112.0 / src.PixelHeight)); // twice the display size, for sharp high-DPI
        var small = new WriteableBitmap(new TransformedBitmap(src, new ScaleTransform(k, k)));
        small.Freeze();
        return new() { Picture = png, Thumb = small, _w = src.PixelWidth, _h = src.PixelHeight, _hash = Convert.ToHexString(sha.GetHashAndReset()) };
    }

    public static BitmapSource Decode(byte[] png)
    {
        var f = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        f.Freeze();
        return f;
    }
}

public class ShelfItem(string path)
{
    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path;
    public ImageSource? Icon { get; } = Native.FileIcon(path);
}
