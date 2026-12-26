using System.Text.RegularExpressions;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public sealed record ParticleSoundChoice(string Event, string? Clip);

internal sealed record ParticleSound(string Name, string Skin, bool Direct, AudioClip[] Clips)
{
    public string Label => Name.StartsWith("Play_sfx_", StringComparison.OrdinalIgnoreCase) ? Name[9..] : Name;

    public static ParticleSound[] Match(ParticleSystemDefinition system, IReadOnlyList<AudioClip> clips)
    {
        var name = system.Name.ToLowerInvariant();
        var skinMatch = Regex.Match(name, @"(?:^|_)skin(\d+)(?:_|$)");
        var skin = int.TryParse(skinMatch.Groups[1].Value, out int n) && n > 0 ? $"Skin {n}" : "Base";
        var slot = Regex.Match(name, @"(?:^|_)(q|w|e|r|p|passive|basicattack|critattack|aa)([123]?)(?:_|$)");
        string ability = slot.Groups[1].Value switch
        {
            "p" or "passive" => "Passive",
            "aa" or "basicattack" or "critattack" => "Basic Attack",
            var key => key.ToUpperInvariant()
        };
        bool Has(string pattern) => Regex.IsMatch(name, @"(?:^|_)(?:" + pattern + @")\d*(?:_|$)");
        var scenario = Has("impact|hit|explosion|tar|target|dmg") ? "Hit" :
            Has("cas|cast|start") ? "Cast" : Has("dash") ? "Dash" :
            Has("mis|missile|launch") ? "Launch" : Has("buff|activate|debuff") ? "Activate" :
            Has("heal") ? "Heal" : Has("loop") ? "Loop" : "";
        var action = new[] { "Recall", "Death", "Respawn", "Idle", "Dance", "Taunt", "Joke", "Laugh" }
            .FirstOrDefault(a => Has(a.ToLowerInvariant()));
        bool area = Has("aoe|explosion|ground");
        int Score(AudioEvent evt)
        {
            if (system.SoundEvents.Contains(evt.Name, StringComparer.OrdinalIgnoreCase)) return 100;
            if (ability.Length == 0 && action == null) return 0;
            if (ability.Length > 0 && !evt.Abilities.Contains(ability)) return 0;
            if (action != null && !evt.Actions.Contains(action)) return 0;
            int score = 1;
            if (evt.Scenarios.Contains(scenario)) score += 20;
            if (area && evt.Name.Contains("HitLocation", StringComparison.OrdinalIgnoreCase)) score += 10;
            if (area && evt.Name.EndsWith("OnHitLocation", StringComparison.OrdinalIgnoreCase)) score += 2;
            if (slot.Groups[2].Value is { Length: 1 } stage && ability.Length == 1 &&
                (evt.Name.Contains(ability + stage, StringComparison.OrdinalIgnoreCase) ||
                 evt.Name.Contains(ability + (stage == "1" ? "One" : stage == "2" ? "Two" : "Three"), StringComparison.OrdinalIgnoreCase)))
                score += 5;
            return score;
        }

        // An event may exist in several banks. Never mix clips from different skins.
        var candidates = clips.Where(c => c.Skin == skin || c.Skin == "Base")
            .SelectMany(c => c.Events.Where(e => e.Name.StartsWith("Play_sfx_", StringComparison.OrdinalIgnoreCase))
                .Select(e => (Clip: c, Event: e)))
            .GroupBy(pair => (pair.Event.Name, pair.Clip.Skin))
            .Select(g => (Group: g, Score: Score(g.First().Event)))
            .Where(x => x.Score > 0).ToArray();
        bool hasSkin = candidates.Any(x => x.Group.Key.Skin == skin);
        return candidates.Where(x => !hasSkin || x.Group.Key.Skin == skin || x.Score == 100)
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Group.Key.Skin == skin)
            .ThenBy(x => x.Group.Key.Name, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(x => x.Group.Key.Name)
            .Select(x => new ParticleSound(x.Group.Key.Name, x.Group.Key.Skin, x.Score == 100,
                x.Group.Select(p => p.Clip).ToArray())).ToArray();
    }
}
