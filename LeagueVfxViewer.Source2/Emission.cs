using System.Globalization;

namespace LeagueVfxViewer.Source2;

/// <summary>One emission schedule. Lifetimes are sampled once at particle birth.</summary>
public sealed record Emission(int Burst, float Rate, float Delay, float Duration, float Lifespan)
{
    public bool Persistent { get; init; }
    public float Restart { get; init; }
    public string? ParentEvent { get; init; }
    public int ParentCapacity { get; init; } = 1;
    public IReadOnlyList<string> Children { get; init; } = [];
    public float Period { get; init; }
    public float MaxLifespan { get; init; } = Lifespan;
    public IReadOnlyList<(float Time, float Scale)> LifetimeSeconds { get; init; } = [];
    public IReadOnlyList<(float Time, float Scale)> LifetimeDistribution { get; init; } = [];

    public Emission Stretch(float factor) => factor == 1 ? this : this with
    {
        Restart = Restart * factor, Period = Period * factor, Rate = Rate / factor, Delay = Delay * factor, Duration = Duration * factor,
        Lifespan = Lifespan * factor, MaxLifespan = MaxLifespan * factor,
        LifetimeSeconds = LifetimeSeconds.Select(k => (k.Time * factor, k.Scale * factor)).ToArray(),
        // With a time curve the distribution holds dimensionless multipliers.
        LifetimeDistribution = LifetimeSeconds.Count > 0 ? LifetimeDistribution :
            LifetimeDistribution.Select(k => (k.Time, k.Scale * factor)).ToArray()
    };

    private string LifetimeInitializers()
    {
        static string Init(string input, string method) => $$"""
            { _class = "C_INIT_InitFloat" m_nOutputField = 1 m_nSetMethod = "PARTICLE_SET_{{method}}" m_InputValue = {{input}} }
            """;
        var parts = new List<string>();
        if (LifetimeSeconds.Count > 0)
            parts.Add(Init(Sprite.Curve(LifetimeSeconds, """m_nType = "PF_TYPE_COLLECTION_AGE" """), "REPLACE_VALUE"));
        if (LifetimeDistribution.Count > 0)
            parts.Add(Init(Sprite.Curve(LifetimeDistribution,
                """m_nType = "PF_TYPE_RANDOM_UNIFORM" m_flRandomMin = 0 m_flRandomMax = 1 m_nRandomSeed = 1"""),
                parts.Count == 0 ? "REPLACE_VALUE" : "SCALE_CURRENT_VALUE"));
        if (parts.Count > 0) return string.Join(",\n", parts);
        return MaxLifespan > Lifespan ? Init(Sprite.UniformInput(Lifespan, MaxLifespan, 1), "REPLACE_VALUE") : "";
    }
    public string Sources => (Burst > 0, Rate > 0) switch
    {
        (true, true) => "C_OP_InstantaneousEmitter + C_OP_ContinuousEmitter",
        (true, false) => "C_OP_InstantaneousEmitter",
        (false, true) => "C_OP_ContinuousEmitter",
        _ => "No emission"
    };

    public const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:vpcf66:version{dd571be4-586e-4f41-8b2d-5bbc969e1c53} -->";

    // Sample a moving attachment at least once per point, with a bounded
    // simulation cost for very dense ribbons.
    public static string RibbonStep(float rate) =>
        FormattableString.Invariant($"\n    m_flMaximumTimeStep = {1f / Math.Clamp(rate, 120f, 240f):R}");

    public string ToVpcf(Sprite? sprite = null, int? renderPass = null, bool background = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Burst);
        foreach (var value in new[] { Rate, Delay, Duration, Lifespan, MaxLifespan })
            if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        if (Lifespan == 0 || MaxLifespan < Lifespan || (Burst == 0 && Rate == 0))
            throw new InvalidOperationException("A positive lifespan and an emission source are required.");

        static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);
        if (Persistent && (Rate != 0 || Period != 0) || Period != 0 &&
            (!float.IsFinite(Period) || Duration <= 0 || Duration >= Period || Delay != 0 || Burst != 0))
            throw new InvalidOperationException("Unsupported persistent or periodic schedule.");
        // Keep normalized age near zero so CP locking remains at full strength until stop.
        var decay = Persistent ? "C_OP_EndCapDecay" : "C_OP_Decay";
        // Positive bias sorts a translucent system farther from the camera.
        // Separate background masks without changing the actual particle depth.
        var bias = -(renderPass ?? 0) / 100m;
        if (background) bias = Math.Max(20m, bias);
        var sort = renderPass.HasValue ? FormattableString.Invariant($$"""

                m_bShouldSort = true
                m_nSortOverridePositionCP = 0
                m_flDepthSortBias = {{bias:0.##}}
            """) : "";
        var lifetime = LifetimeInitializers();
        var restart = Restart > 0 ? $$"""
            , { _class = "C_OP_RestartAfterDuration" m_flDurationMin = {{Number(Restart)}} m_flDurationMax = {{Number(Restart)}} m_bOnlyChildren = false }
            """ : "";
        var fields = sprite?.Fields(lifetime, decay, restart, ParentEvent) ?? (lifetime.Length == 0 ? "" : $"m_Initializers = [ {lifetime} ]\n    ") +
            $$"""m_Operators = [ { _class = "{{decay}}" }{{restart}} ]""";
        var children = Children.Count == 0 ? "" : "\n    m_Children = [ " +
            string.Join(",\n        ", Children.Select(path => $$"""{ m_ChildRef = resource:"{{path}}" }""")) + " ]";
        var parent = ParentEvent == null ? "" : $$"""
            m_flInitFromKilledParentParticles = {{Burst}} m_nEventType = "{{ParentEvent}}"
            """;
        var sources = new List<string>();
        var limit = sprite is { Ribbon: true, RibbonPointLimit: > 0 } ? sprite.RibbonPointLimit : 0;
        var liveTime = Period == 0 && Duration > 0 ? Math.Min(Duration, MaxLifespan) : MaxLifespan;
        var capacity = Math.Clamp((double)Burst * ParentCapacity + Math.Ceiling((double)Rate * liveTime) + 1, 1, 65535);
        if (Burst > 0)
            sources.Add($$"""
                {
                    _class = "C_OP_InstantaneousEmitter"
                    m_nParticlesToEmit = {{Burst.ToString(CultureInfo.InvariantCulture)}}
                    {{(limit > 0 ? $"m_nMaxEmittedPerFrame = {limit}" : "")}}
                    {{parent}}
                    m_flStartTime = {{Number(Delay)}}
                }
                """);
        // Source normalizes fade times to the oscillation period. A step at
        // the duty fraction leaves existing particles alive during the gap.
        var gate = Period == 0 ? "" : FormattableString.Invariant($$"""

                    m_flOpFadeOscillatePeriod = {{Period:R}}
                    m_flOpStartFadeOutTime = {{Duration / Period:R}}
                    m_flOpEndFadeOutTime = {{Duration / Period:R}}
                    m_bForceEmitOnFirstUpdate = false
            """);
        if (Rate > 0)
            sources.Add($$"""
                {
                    _class = "C_OP_ContinuousEmitter"
                    m_flEmitRate = {{Number(Rate)}}
                    {{(limit > 0 ? $"m_nLimitPerUpdate = {limit}" : "")}}
                    m_flStartTime = {{Number(Delay)}}
                    m_flEmissionDuration = {{Number(Period > 0 ? 0 : Duration)}}{{gate}}
                }
                """);
        var step = sprite is { Ribbon: true } && Rate > 0 ? RibbonStep(Rate) : "";
        return $$"""
            {{Header}}
            {
                _class = "CParticleSystemDefinition"
                m_nBehaviorVersion = 12{{step}}{{sort}}{{children}}
                m_nMaxParticles = {{capacity.ToString(CultureInfo.InvariantCulture)}}
                m_flConstantLifespan = {{(Persistent ? "1000000000" : Number(Lifespan))}}
                m_Emitters = [
            {{string.Join(",\n", sources)}}
                ]
                {{fields}}
            }
            """;
    }
}
