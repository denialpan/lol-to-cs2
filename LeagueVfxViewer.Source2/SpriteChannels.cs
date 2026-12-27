using System.Numerics;

namespace LeagueVfxViewer.Source2;

// Values are inverse-CDF samples. Use a stable stream per channel so a
// particle keeps its launch parameters when a renderer evaluates it again.
public sealed record Distribution(IReadOnlyList<(float Time, float Scale)> Keys)
{
    internal string Input(int seed) => Sprite.Curve(Keys,
        $$"""m_nType = "PF_TYPE_RANDOM_UNIFORM" m_nRandomMode = "PF_RANDOM_MODE_CONSTANT" m_nRandomSeed = {{seed}} m_flRandomMin = 0 m_flRandomMax = 1""");
}

public sealed partial record Sprite
{
    public bool Ribbon { get; init; }
    public int RibbonSmoothing { get; init; }
    public float RibbonRepeat { get; init; }
    public bool RibbonWake { get; init; }
    public float RibbonCutoff { get; init; }
    public int RibbonPointLimit { get; init; }
    public int? Endpoint { get; init; }
    public float BindStrength { get; init; } = 1;
    public bool TintRelative { get; init; }
    public IReadOnlyList<(float Time, Vector4 Color)> BirthColors { get; init; } = [];
    public Distribution[] BirthTint { get; init; } = [];
    public Distribution[] RandomAcceleration { get; init; } = [];
    public Distribution[] RandomWorldAcceleration { get; init; } = [];
    public Distribution[] DragFactors { get; init; } = [];
    public IReadOnlyList<(float Time, float Scale)> RollDistribution { get; init; } = [];
    public IReadOnlyList<(float Time, float Scale)> SpinDistribution { get; init; } = [];
    public IReadOnlyList<(float Time, float Scale)> RollKeys { get; init; } = [];

    private static string RandomAngle(int field, IReadOnlyList<(float Time, float Scale)> keys) => $$"""
        { _class = "C_INIT_InitFloat" m_nOutputField = {{field}} m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_InputValue = {{new Distribution(keys).Input(field)}} }
        """;

    private static string Components(Distribution[] values, int seed) => $$"""
        { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
          m_FloatComponentX = {{values[0].Input(seed)}}
          m_FloatComponentY = {{values[1].Input(seed+1)}}
          m_FloatComponentZ = {{values[2].Input(seed+2)}} }
        """;

    private string EmitterColorInputs()
    {
        if (BirthColors.Count == 0) return "";
        string Channel(int i) => Curve(BirthColors.Select(k => (k.Time, k.Color[i])).ToArray(),
            """m_nType = "PF_TYPE_COLLECTION_AGE" """);
        var rgb = BirthColors.All(k => k.Color.X == 1 && k.Color.Y == 1 && k.Color.Z == 1) ? "" : $$"""
            { _class = "C_INIT_InitVec" m_nOutputField = 6 m_bNormalizedOutput = false
              m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
              m_InputValue = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Channel(0)}} m_FloatComponentY = {{Channel(1)}} m_FloatComponentZ = {{Channel(2)}} } },
            """;
        if (BirthColors.All(k => k.Color.W == 1)) return rgb;
        return rgb + $$"""
            { _class = "C_INIT_InitFloat" m_nOutputField = 7 m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
              m_InputValue = {{Channel(3)}} },
            """;
    }

    private string BirthInputs()
    {
        if (BirthTint.Length == 0) return "";
        var rgb = !TintRelative ? "" : $$"""
            { _class = "C_INIT_InitVec" m_nOutputField = 6 m_bNormalizedOutput = false
              m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE" m_InputValue = {{Components(BirthTint, 40)}} },
            """;
        if (BirthTint[3].Keys.All(k => k.Scale == 1)) return rgb;
        return rgb + $$"""
            { _class = "C_INIT_InitFloat" m_nOutputField = 7 m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
              m_InputValue = {{BirthTint[3].Input(43)}} },
            """;
    }

    private bool UsesAxisDrag()
    {
        if (Ray != null || AnchoredTrailLimit > 0 || Endpoint != null || NativeRing) return false;
        if (DragFactors.Length != 0) return true;
        if (Drag.X == Drag.Y && Drag.Y == Drag.Z) return false;
        // One active direction needs only BasicMovement's scalar coefficient.
        var v = Vector3.Abs(Spawn.VelocityMin) + Vector3.Abs(Spawn.VelocityMax) + Vector3.Abs(Gravity + WorldGravity);
        if (Spawn.SpeedMin != 0 || Spawn.SpeedMax != 0)
            v += Spawn.Geometry == SpawnGeometry.Ring && Spawn.RingAngles == null ? new Vector3(1,1,0) : Vector3.One;
        return RandomAcceleration.Length != 0 || RandomWorldAcceleration.Length != 0 || v.X > 0 && v.Y > 0 && Drag.X != Drag.Y ||
            v.Z > 0 && (v.X > 0 && Drag.X != Drag.Z || v.Y > 0 && Drag.Y != Drag.Z);
    }
}
