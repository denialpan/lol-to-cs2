using System.Text.RegularExpressions;

namespace LeagueVfxViewer.Services;

public sealed record AudioEvent(string Name, string[] Abilities, string[] Scenarios, string[] Actions, string[] Voices)
{
    // Category labels are inferred from the resolved event name. Always retain
    // the literal name as well so unusual champion-specific triggers are searchable.
    public static AudioEvent Classify(string name, string champion)
    {
        var abilities = new List<string>();
        var scenarios = new List<string>();
        var actions = new List<string>();
        var voices = new List<string>();
        var voice = name.StartsWith("Play_vo_", StringComparison.OrdinalIgnoreCase);
        var body = Regex.Replace(name, @"^Play_(sfx|vo)_[^_]+_", "", RegexOptions.IgnoreCase);
        bool Has(string value) => body.Contains(value, StringComparison.OrdinalIgnoreCase);
        var slot = Regex.Match(body, @"(?:^|_)(?:" + Regex.Escape(champion) + @"|Spell[23]D)([QWERP])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (slot.Success)
        {
            var key = slot.Groups[1].Value.ToUpperInvariant();
            abilities.Add(key == "P" ? "Passive" : key);
        }
        if (Has("Passive") && !abilities.Contains("Passive")) abilities.Add("Passive");
        if (Has("BasicAttack") || Has("CritAttack") || Has("Spell3DBasic")) abilities.Add("Basic Attack");

        if (Has("cast")) scenarios.Add("Cast");
        // OnHit_miss is a miss variant, not an impact. Don't match Missile or MissFortune.
        if (Regex.IsMatch(body, @"(?:^|_|On)miss(?:$|_|[0-9])", RegexOptions.IgnoreCase)) scenarios.Add("Miss");
        else if (Has("hit")) scenarios.Add("Hit");
        if (Has("deactivate")) scenarios.Add("Deactivate");
        else if (Has("activate")) scenarios.Add("Activate");
        if (Has("expire")) scenarios.Add("Expire");
        if (Has("loop")) scenarios.Add("Loop");
        if (Has("launch")) scenarios.Add("Launch");
        if (Has("heal")) scenarios.Add("Heal");
        if (Has("dash")) scenarios.Add("Dash");
        if (Has("enter") && !Has("Encounter")) scenarios.Add("Enter");
        if (Has("exit")) scenarios.Add("Exit");

        foreach (var action in new[] { "Recall", "Death", "Respawn", "Idle", "Dance", "Taunt", "Joke", "Laugh" })
            if (Has(action)) actions.Add(action);
        if (voice)
        {
            if (Has("FirstEncounter")) voices.Add("First Encounter");
            if (Has("Kill")) voices.Add("Kill");
            if (Has("Attack")) voices.Add("Attack");
            if (Has("Move")) voices.Add("Movement");
            if (Has("Ping")) voices.Add("Ping");
            if (Has("Response")) voices.Add("Response");
            if (Has("Spell") || abilities.Count > 0) voices.Add("Ability");
            if (voices.Count == 0) voices.Add("Other voice");
        }
        return new(name, [.. abilities], [.. scenarios], [.. actions], [.. voices]);
    }
}

public sealed record AudioFilter(string? Skin = null, string? Ability = null, string? Scenario = null,
    string? Action = null, string? Voice = null, string? Mapping = null)
{
    public bool Matches(AudioClip clip, string[] terms)
    {
        if (Skin != null && clip.Skin != Skin) return false;
        if (Mapping == "Mapped" && clip.Events.Length == 0 || Mapping == "Unmapped" && clip.Events.Length != 0) return false;
        bool TextMatches(string? name) => terms.All(term => clip.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            clip.Bank.Contains(term, StringComparison.OrdinalIgnoreCase) || name?.Contains(term, StringComparison.OrdinalIgnoreCase) == true);
        if (clip.Events.Length == 0)
            return Ability == null && Scenario == null && Action == null && Voice == null && TextMatches(null);
        // A shared clip must satisfy all selected event filters on the same trigger.
        return clip.Events.Any(evt => (Ability == null || evt.Abilities.Contains(Ability)) &&
            (Scenario == null || evt.Scenarios.Contains(Scenario)) && (Action == null || evt.Actions.Contains(Action)) &&
            (Voice == null || evt.Voices.Contains(Voice)) && TextMatches(evt.Name));
    }
}
