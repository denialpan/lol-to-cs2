using System.IO;
using System.Text;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public static class LeagueAssetDetector
{
    public static AssetKind FromPath(string? path)
    {
        var extension = Path.GetExtension(path)?.ToLowerInvariant();
        return extension switch
        {
            ".skn" => AssetKind.SkinnedMesh,
            ".skl" => AssetKind.Skeleton,
            ".anm" => AssetKind.Animation,
            ".tex" or ".dds" => AssetKind.Texture,
            ".bin" => AssetKind.PropertyBin,
            _ => AssetKind.Unknown
        };
    }

    public static AssetKind FromHeader(ReadOnlySpan<byte> header)
    {
        if (StartsWithAscii(header, "PROP") || StartsWithAscii(header, "PTCH"))
        {
            return AssetKind.PropertyBin;
        }

        if (StartsWithAscii(header, "r3d2sklt"))
        {
            return AssetKind.Skeleton;
        }

        if (StartsWithAscii(header, "r3d2anmd") || StartsWithAscii(header, "r3d2canm"))
        {
            return AssetKind.Animation;
        }

        if (StartsWithAscii(header, "DDS ") || StartsWithAscii(header, "TEX\0"))
        {
            return AssetKind.Texture;
        }

        // Simple Skin files begin with the little-endian 0x00112233 signature.
        if (header.Length >= 4 && header[0] == 0x33 && header[1] == 0x22 &&
            header[2] == 0x11 && header[3] == 0x00)
        {
            return AssetKind.SkinnedMesh;
        }

        return AssetKind.Unknown;
    }

    private static bool StartsWithAscii(ReadOnlySpan<byte> bytes, string value) =>
        bytes.StartsWith(Encoding.ASCII.GetBytes(value));
}
