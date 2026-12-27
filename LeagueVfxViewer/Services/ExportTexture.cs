using LeagueVfxViewer.Source2;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

internal static class ExportTexture
{
    // Limit the selected cell, not the whole input atlas. Keep small sources intact.
    internal static ParticleTextureData Limit(ParticleTextureData image)
    {
        var longest = Math.Max(image.Width, image.Height);
        if (longest <= Vtex.MaxDimension) return image;
        int Fit(int n) => Math.Max(1, (int)Math.Round((double)n * Vtex.MaxDimension / longest));
        var width = Fit(image.Width);
        var height = Fit(image.Height);
        using var pixels = SixLabors.ImageSharp.Image.LoadPixelData<Rgba32>(image.RgbaPixels, image.Width, image.Height);
        pixels.Mutate(context => context.Resize(new ResizeOptions
        {
            Size = new(width, height), Mode = ResizeMode.Stretch,
            Sampler = KnownResamplers.Box, PremultiplyAlpha = false, Compand = true
        }));
        var rgba = new byte[width * height * 4];
        pixels.CopyPixelDataTo(rgba);
        return new(width, height, rgba);
    }

    // Particle textures are sRGB, including lookup ramps. Opacity and drive
    // masks are data. Convert only color channels, before bilinear filtering.
    private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i =>
    {
        var s = i / 255f;
        return s <= .04045f ? s / 12.92f : MathF.Pow((s + .055f) / 1.055f, 2.4f);
    }).ToArray();

    private static float ToSrgb(float v) =>
        v <= .0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - .055f;

    private static readonly byte[] Srgb = Enumerable.Range(0, 65536)
        .Select(i => (byte)MathF.Round(255 * ToSrgb(i / 65535f))).ToArray();

    internal static float Decode(byte value) => Linear[value];
    internal static byte Encode(float value) => Srgb[(int)MathF.Round(Math.Clamp(value, 0, 1) * 65535)];

    // Encode opacity in the light contributed by additive sprites. For a
    // glow stored as white RGB with an alpha mask, make the baked result
    // opaque so texture compilation cannot fill the dark edges with white.
    private static readonly Lazy<byte[]> Intensity = new(() =>
    {
        var table = new byte[256 * 256];
        for (int c = 0; c < 256; c++)
        for (int a = 0; a < 256; a++)
        {
            table[(a << 8) | c] = Encode(Decode((byte)c) * (a / 255f));
        }
        return table;
    });

    internal static bool WhiteMask(ParticleTextureData image)
    {
        var pixels = image.RgbaPixels;
        bool clear = false, bright = false;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i+3] <= 4) { clear = true; continue; }
            if (pixels[i+3] >= 128) bright = true;
            if (pixels[i] < 245 || pixels[i+1] < 245 || pixels[i+2] < 245) return false;
        }
        return clear && bright;
    }

    internal static ParticleTextureData Additive(ParticleTextureData image, bool opaque)
    {
        var bytes = (byte[])image.RgbaPixels.Clone();
        var table = Intensity.Value;
        for (int i = 0; i < bytes.Length; i += 4)
        {
            var row = bytes[i+3] << 8;
            for (int j = i; j < i+3; j++) bytes[j] = table[row | bytes[j]];
            if (opaque) bytes[i+3] = 255;
        }
        return new(image.Width, image.Height, bytes);
    }

    // A static sprite must sample one cell, never the entire atlas.
    internal static ParticleTextureData? Frame(ParticleEmitterDefinition emitter)
    {
        var texture = emitter.Texture;
        if (texture == null || texture.Width < 1 || texture.Height < 1 ||
            texture.RgbaPixels.LongLength != (long)texture.Width * texture.Height * 4) return null;
        var columns = emitter.AtlasColumns;
        var rows = emitter.AtlasRows;
        if (columns == 1 && rows == 1) return texture;
        if (columns < 1 || rows < 1 || columns > texture.Width || rows > texture.Height) return null;
        var frame = Math.Max(0, emitter.StartFrame) % Math.Clamp(emitter.FrameCount, 1, columns * rows);
        var x = frame % columns * texture.Width / columns;
        var y = frame / columns * texture.Height / rows;
        var width = texture.Width / columns;
        var height = texture.Height / rows;
        var rgba = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(texture.RgbaPixels, ((y + row) * texture.Width + x) * 4, rgba, row * width * 4, width * 4);
        return new(width, height, rgba);
    }

    internal static BitmapSource Bitmap(ParticleTextureData texture)
    {
        var bgra = (byte[])texture.RgbaPixels.Clone();
        for (var i = 0; i < bgra.Length; i += 4)
            (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
        var image = BitmapSource.Create(texture.Width, texture.Height, 96, 96, PixelFormats.Bgra32,
            null, bgra, texture.Width * 4);
        image.Freeze();
        return image;
    }
}
