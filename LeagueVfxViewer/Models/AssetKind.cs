namespace LeagueVfxViewer.Models;

public enum AssetKind
{
    Unknown,
    SkinnedMesh,
    Skeleton,
    Animation,
    Texture,
    PropertyBin
}

public static class AssetKindExtensions
{
    public static string ToDisplayName(this AssetKind kind) => kind switch
    {
        AssetKind.SkinnedMesh => "Skinned mesh",
        AssetKind.Skeleton => "Skeleton",
        AssetKind.Animation => "Animation",
        AssetKind.Texture => "Texture",
        AssetKind.PropertyBin => "Property bin",
        _ => "Unknown"
    };
}
