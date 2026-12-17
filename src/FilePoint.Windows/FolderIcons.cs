using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FilePoint.Windows;

internal sealed class FolderIcons
{
    private readonly string assetPath = Path.Combine(AppContext.BaseDirectory, "Assets");
    private readonly Dictionary<string, int> codePoints;
    private readonly ConcurrentDictionary<string, byte[]> material = new();
    private readonly Lazy<byte[]> defaultFolder;
    private sealed record CachedIcon(DateTimeOffset Expires, Lazy<byte[]> Bytes);
    private readonly ConcurrentDictionary<string, CachedIcon> remote = new();
    private readonly IconDiskCache disk;

    internal FolderIcons(string? cacheDirectory = null)
    {
        disk = new IconDiskCache(cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilePoint", "IconCache-v2"));
        codePoints = File.ReadLines(Path.Combine(assetPath, "MaterialSymbolsOutlined.codepoints"))
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => int.Parse(group.First()[1], NumberStyles.HexNumber));
        defaultFolder = new Lazy<byte[]>(() =>
            disk.Load(MaterialKey("folder"), true, () => RenderMaterial(codePoints["folder"])));
    }

    internal static string FileName(IconChoice choice)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(choice.Material is { } symbol ? "content-v2-dpi\n" + symbol : choice.Url ?? ""));
        return $".filepoint-icon-{Convert.ToHexStringLower(hash.AsSpan(0, 8))}.ico";
    }

    private static string MaterialKey(string name) => "material-v3-dpi\n" + name;
    private static string RemoteKey(FilePointApi api, string url) => api.IconCacheScope + "\n" + url;
    private static bool Versioned(string url) =>
        url.Contains("?v=", StringComparison.Ordinal) || url.Contains("&v=", StringComparison.Ordinal);

    internal string? LocalResource(IconChoice choice, FilePointApi api, bool offline)
    {
        // Tabs can resolve a relative resource from different Shell namespaces.
        // Share one absolute ICO across them without downloading artwork on a
        // desktop.ini probe. A cold remote icon is still opened by virtual name.
        if (choice.Material is { } name && codePoints.ContainsKey(name))
        {
            Load(choice, api);
            return disk.LocalResource(MaterialKey(name), true);
        }
        return choice.Url is { } url ? disk.LocalResource(RemoteKey(api, url), offline || Versioned(url)) : null;
    }

    internal static byte[] DesktopIni(IconChoice choice, string? localResource = null) =>
        [.. Encoding.Unicode.GetPreamble(),
         .. Encoding.Unicode.GetBytes($"[.ShellClassInfo]\r\nIconResource={localResource ?? FileName(choice)},0\r\nIconFile={FileName(choice)}\r\nIconIndex=0\r\n")];

    internal byte[] Load(IconChoice choice, FilePointApi api, bool offline = false)
    {
        // Render or read the default blue folder only once per mount.
        if (choice.Material == "folder")
            return defaultFolder.Value;
        if (choice.Material is { } name && codePoints.TryGetValue(name, out int codePoint))
            return material.GetOrAdd(name, _ => disk.Load(MaterialKey(name), true, () => RenderMaterial(codePoint)));

        if (choice.Url is not { } url)
            throw new FileNotFoundException("FilePoint does not recognize this folder icon.");

        // The URL includes the server's icon version. Explorer requests the same
        // icon through many handles; share both the download and conversion.
        if (remote.Count >= 512)
            foreach (var entry in remote.OrderBy(pair => pair.Value.Expires).Take(64))
                remote.TryRemove(entry);
        var now = DateTimeOffset.UtcNow;
        string key = RemoteKey(api, url);
        var cached = remote.AddOrUpdate(key, _ => NewIcon(), (_, previous) =>
            offline || previous.Expires > now ? previous : NewIcon());
        try { return cached.Bytes.Value; }
        catch
        {
            remote.TryRemove(new KeyValuePair<string, CachedIcon>(key, cached));
            throw;
        }

        CachedIcon NewIcon() => new(now.AddMinutes(Versioned(url) ? 60 : 1),
            new Lazy<byte[]>(() => disk.Load(key, offline || Versioned(url), () => offline
                ? throw new FileNotFoundException("This icon is not cached.") : LoadRemote(url, api))));
    }

    private byte[] LoadRemote(string url, FilePointApi api)
    {
        var image = api.GetIcon(url);
        if (image.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0 }))
            return image;

        using var data = new MemoryStream(image);
        var frame = BitmapDecoder.Create(data, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        if (frame.PixelWidth > 2048 || frame.PixelHeight > 2048)
            throw new InvalidDataException("The folder icon dimensions are too large.");
        return WriteIcon(size => Render(size, drawing =>
        {
            double scale = size / (double)Math.Max(frame.PixelWidth, frame.PixelHeight);
            double width = frame.PixelWidth * scale, height = frame.PixelHeight * scale;
            drawing.DrawImage(frame, new Rect((size - width) / 2, (size - height) / 2, width, height));
        }));
    }

    private byte[] RenderMaterial(int codePoint)
    {
        var typeface = new GlyphTypeface(new Uri(Path.Combine(assetPath, "MaterialSymbolsFilled.ttf")));
        if (!typeface.CharacterToGlyphMap.TryGetValue(codePoint, out ushort glyph))
            throw new FileNotFoundException("The bundled font does not contain this symbol.");

        return WriteIcon(size => Render(size, drawing =>
        {
            var geometry = typeface.GetGlyphOutline(glyph, 100, 100);
            Rect bounds = geometry.Bounds;
            double scale = size * .82 / Math.Max(bounds.Width, bounds.Height);
            drawing.PushTransform(new TranslateTransform((size - bounds.Width * scale) / 2 - bounds.X * scale,
                (size - bounds.Height * scale) / 2 - bounds.Y * scale));
            drawing.PushTransform(new ScaleTransform(scale, scale));
            drawing.DrawGeometry(new SolidColorBrush(Color.FromRgb(33, 150, 243)), null, geometry);
            drawing.Pop();
            drawing.Pop();
        }));
    }

    private static byte[] Render(int size, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            draw(drawing);
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] WriteIcon(Func<int, byte[]> makeImage)
    {
        // Explorer's tab strip can request the small system icon at 125%,
        // 150%, 175% or 250% scaling. Supply native frames rather than making
        // the Shell enlarge a cached 16px frame in subsequent tabs.
        int[] sizes = [16, 20, 24, 28, 32, 40, 48, 64, 96, 128, 256];
        byte[][] images = sizes.Select(makeImage).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)sizes.Length);
        int offset = 6 + sizes.Length * 16;
        for (int index = 0; index < sizes.Length; index++)
        {
            writer.Write(unchecked((byte)sizes[index]));
            writer.Write(unchecked((byte)sizes[index]));
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(images[index].Length);
            writer.Write(offset);
            offset += images[index].Length;
        }
        foreach (var image in images)
            writer.Write(image);
        return stream.ToArray();
    }
}
