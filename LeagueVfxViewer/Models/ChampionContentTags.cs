namespace LeagueVfxViewer.Models;

[Flags]
public enum ChampionContentTags
{
    None = 0,
    Champion = 1 << 0,
    Model = 1 << 1,
    Texture = 1 << 2,
    Animation = 1 << 3,
    Data = 1 << 4,
    Particle = 1 << 5,
    Ability = 1 << 6,
    Projectile = 1 << 7,
    TargetImpact = 1 << 8,
    VictimEffect = 1 << 9
}

public sealed record ContentFilterOption(string Name, ChampionContentTags AnyTags)
{
    public override string ToString() => Name;
}
