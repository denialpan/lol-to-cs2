using System.Text.RegularExpressions;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public static partial class ChampionContentClassifier
{
    public static (string? Champion, ChampionContentTags Tags) Analyze(string? path, AssetKind kind)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, TagsFromKind(kind));
        }

        var normalized = path.Replace('\\', '/').ToLowerInvariant();
        var champion = ExtractChampion(normalized);
        var tags = TagsFromKind(kind);
        if (champion is not null)
        {
            tags |= ChampionContentTags.Champion;
        }

        if (ContainsAny(normalized, "/particles/", "/particle/", "vfx", "_fx", ".troy"))
        {
            tags |= ChampionContentTags.Particle;
        }

        if (ContainsAny(normalized, "/spells/", "/abilities/", "/ability/", "spell", "cast") ||
            AbilityTokenRegex().IsMatch(normalized))
        {
            tags |= ChampionContentTags.Ability;
        }

        if (ContainsAny(normalized, "missile", "projectile", "bolt", "shot", "travel", "trajectory"))
        {
            tags |= ChampionContentTags.Projectile | ChampionContentTags.Ability;
        }

        if (ContainsAny(normalized, "impact", "onhit", "_hit", "hit_", "collision", "explode", "detonate", "burst"))
        {
            tags |= ChampionContentTags.TargetImpact;
        }

        if (ContainsAny(normalized, "victim", "target", "enemy", "debuff", "mark", "stun", "slow", "root", "knockup"))
        {
            tags |= ChampionContentTags.VictimEffect | ChampionContentTags.TargetImpact;
        }

        // Skin and spell BINs commonly own particle-system objects even when the filename is generic.
        if (kind == AssetKind.PropertyBin &&
            (normalized.Contains("/skins/") || normalized.Contains("/spells/") || normalized.Contains("/animations/")))
        {
            tags |= ChampionContentTags.Data;
        }

        return (champion, tags);
    }

    public static string ToContextDisplay(ChampionContentTags tags)
    {
        var labels = new List<string>(3);
        if (tags.HasFlag(ChampionContentTags.VictimEffect)) labels.Add("Victim");
        else if (tags.HasFlag(ChampionContentTags.TargetImpact)) labels.Add("Impact");
        if (tags.HasFlag(ChampionContentTags.Projectile)) labels.Add("Projectile");
        else if (tags.HasFlag(ChampionContentTags.Ability)) labels.Add("Ability");
        if (tags.HasFlag(ChampionContentTags.Particle)) labels.Add("VFX");
        if (labels.Count == 0 && tags.HasFlag(ChampionContentTags.Model)) labels.Add("Model");
        if (labels.Count == 0 && tags.HasFlag(ChampionContentTags.Animation)) labels.Add("Animation");
        if (labels.Count == 0 && tags.HasFlag(ChampionContentTags.Texture)) labels.Add("Texture");
        if (labels.Count == 0 && tags.HasFlag(ChampionContentTags.Data)) labels.Add("Data");
        return labels.Count == 0 ? "Other" : string.Join(" · ", labels);
    }

    public static string? IdentifyAbilitySlot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var match = AbilitySlotRegex().Match(path.Replace('\\', '/'));
        if (!match.Success) return null;
        var slot = match.Groups["slot"].Value.ToUpperInvariant();
        return slot == "ULT" || slot == "ULTIMATE" ? "R" : slot;
    }

    private static ChampionContentTags TagsFromKind(AssetKind kind) => kind switch
    {
        AssetKind.SkinnedMesh or AssetKind.Skeleton => ChampionContentTags.Model,
        AssetKind.Animation => ChampionContentTags.Animation,
        AssetKind.Texture => ChampionContentTags.Texture,
        AssetKind.PropertyBin => ChampionContentTags.Data,
        _ => ChampionContentTags.None
    };

    private static string? ExtractChampion(string path)
    {
        foreach (var marker in new[] { "assets/characters/", "data/characters/" })
        {
            var start = path.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) continue;
            start += marker.Length;
            var end = path.IndexOf('/', start);
            if (end > start)
            {
                return path[start..end];
            }
        }

        return null;
    }

    private static bool ContainsAny(string value, params string[] candidates) =>
        candidates.Any(candidate => value.Contains(candidate, StringComparison.Ordinal));

    [GeneratedRegex(@"(?:^|[/_.-])(?:q|w|e|r|passive|ult|ultimate)(?:[/_.-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AbilityTokenRegex();

    [GeneratedRegex(@"(?:^|[/_.-])(?<slot>q|w|e|r|passive|ult|ultimate)(?:[/_.-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AbilitySlotRegex();
}
