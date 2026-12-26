using System.Numerics;

namespace LeagueVfxViewer.Source2;

// Stationary beams use previous position for direction. Moving rays need a
// separate endpoint because Basic Movement owns their previous position.
public sealed record RayGeometry(Vector3 Axis, IReadOnlyList<(float Time, Vector3 Size)> Keys)
{
    // A full-sphere trail can sample its direction and unscaled length
    // together at birth, leaving field 10 for the authored growth curve.
    public (float Base, float Min, float Max)? BirthLength { get; init; }
    public RayAngleCurves? Angles { get; init; }
    public bool HasSampledAxis => Angles != null || Hemisphere != 0;
    public int Hemisphere { get; init; }
    public IReadOnlyList<(float Time, float Scale)> LengthMultipliers { get; init; } = [];
    public bool AllDirections { get; init; }
    public float PitchSpreadDegrees { get; init; }
    public bool RandomDirection => HasSampledAxis || AllDirections || PitchSpreadDegrees > 0;

    // Width can animate independently of both endpoints (e.g. FocusCone).
    private bool FixedEndpoints => Keys.All(k => k.Size.Y == Keys[0].Size.Y && k.Size.Z == Keys[0].Size.Z);

    internal SpawnDistribution TrailSpawn(SpawnDistribution spawn)
    {
        if (!FixedEndpoints) return spawn;
        var tip = Axis * (Keys[0].Size.Z + Keys[0].Size.Y);
        return spawn with { PositionMin = spawn.PositionMin + tip, PositionMax = spawn.PositionMax + tip };
    }

    internal const string Trail = """{ _class = "C_INIT_RandomTrailLength" m_flMinLength = 1 m_flMaxLength = 1 }""";

    // A stationary ray can use a fixed direction and scalar trail length.
    // Fit the anchor and forward shift at the shortest and longest keys.
    // Sign-changing rays must retain independently animated endpoints.
    internal bool NativeTrail => HasSampledAxis || (Keys.Any(k => k.Size.Y != Keys[0].Size.Y) || FixedEndpoints) &&
        (Keys.All(k => k.Size.Y >= 0) || Keys.All(k => k.Size.Y <= 0));

    internal (string Initializers, string Operators, string Renderer) StationaryTrail(SpawnDistribution spawn, bool local)
    {
        if (HasSampledAxis) return SampledTrail(spawn, local);
        var longest = Keys.MaxBy(k => Math.Abs(k.Size.Y)).Size;
        var shortest = Keys.MinBy(k => Math.Abs(k.Size.Y)).Size;
        var range = longest.Y - shortest.Y;
        var slope = range == 0 ? 0 : (longest.Z - shortest.Z) / range;
        var anchor = Axis * (shortest.Z - slope * shortest.Y);
        var placement = spawn with { PositionMin = spawn.PositionMin + anchor, PositionMax = spawn.PositionMax + anchor };
        var length = Math.Abs(longest.Y);
        var denominator = BirthLength?.Base ?? length;
        var initializers = placement.Initializers(local: local) + ",\n" + $$"""
            { _class = "C_INIT_VelocityRandom"{{spawn.VelocityFrame}} m_bIgnoreDT = true
              {{DirectionFields(longest.Y)}} },
            {{Trail}}
            """;
        var scale = Sprite.AgeCurve(Keys.Select(k => (k.Time, denominator == 0 ? 0 : Math.Abs(k.Size.Y) / denominator)).ToArray());
        var op = $$"""
            { _class = "C_OP_SetFloat" m_nOutputField = 10 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE" m_InputValue = {{scale}} }
            """;
        var maximum = BirthLength is {} birth ? length / birth.Base * birth.Max : length;
        return (initializers, op, TrailRenderer(range == 0 && BirthLength == null ? length : 0, maximum, 2, true, 1 + slope));
    }

    private (string Initializers, string Operators, string Renderer) SampledTrail(SpawnDistribution spawn, bool local)
    {
        // Sample direction and length once. The normal survives even when the
        // initial ray has zero length, so the first nonzero frame can use it.
        var length = LengthMultipliers.Count == 0 ? """{ m_nType = "PF_TYPE_LITERAL" m_flLiteralValue = 1 }""" :
            Sprite.Curve(LengthMultipliers, """m_nType = "PF_TYPE_RANDOM_UNIFORM" m_flRandomMin = 0 m_flRandomMax = 1 m_nRandomSeed = 13""");
        var direction = Angles?.Initializers() ?? $$"""
            { _class = "C_INIT_InitVec" m_nOutputField = 21 m_bNormalizedOutput = true
              m_InputValue = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Sprite.UniformInput(-1, 1, 14)}}
                m_FloatComponentY = {{Sprite.UniformInput(-1, 1, 15)}}
                m_FloatComponentZ = {{Sprite.UniformInput(Math.Min(0, Hemisphere), Math.Max(0, Hemisphere), 16)}} } }
            """;
        var initializers = spawn.Initializers(local: local) + ",\n" + $$"""
            {{direction}},
            { _class = "C_INIT_InitFloat" m_nOutputField = 10 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
              m_InputValue = {{length}} }
            """;
        // Base = initial spawn + unit direction * gap(age). A one-unit
        // previous-point separation lets trail length carry the exact size.
        var gap = Sprite.AgeCurve(Keys.Select(k => (k.Time, k.Size.Z)).ToArray());
        var growth = Sprite.AgeCurve(Keys.Select(k => (k.Time, k.Size.Y)).ToArray());
        const string normal = """{ m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 21 }""";
        var operators = $$"""
            { _class = "C_OP_SetVectorAttributeToVectorExpression" m_nOutputField = 0
              m_nExpression = "VECTOR_EXPRESSION_MUL" m_nSetMethod = "PARTICLE_SET_ADD_TO_INITIAL_VALUE"
              m_bNormalizedOutput = false m_vInput1 = {{normal}}
              m_vInput2 = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{gap}} m_FloatComponentY = {{gap}} m_FloatComponentZ = {{gap}} } },
            { _class = "C_OP_SetVectorAttributeToVectorExpression" m_nOutputField = 2
              m_nExpression = "VECTOR_EXPRESSION_SUBTRACT" m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
              m_bNormalizedOutput = false
              m_vInput1 = { m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 0 }
              m_vInput2 = {{normal}} },
            { _class = "C_OP_SetFloat" m_nOutputField = 10 m_nSetMethod = "PARTICLE_SET_SCALE_INITIAL_VALUE"
              m_InputValue = {{growth}} }
            """;
        var maximum = Keys.Max(k => k.Size.Y) * LengthMultipliers.Select(k => k.Scale).DefaultIfEmpty(1).Max();
        return (initializers, operators, TrailRenderer(0, maximum, 2, true, 1));
    }

    private string DirectionFields(float span)
    {
        // With no movement operator, velocity sets the trail direction once.
        // Random speed samples a sphere, while local speed ranges form a fan.
        if (BirthLength is {} birth)
            return FormattableString.Invariant($"m_fSpeedMin = {birth.Min:R} m_fSpeedMax = {birth.Max:R}");
        if (AllDirections)
            return FormattableString.Invariant($"m_fSpeedMin = {Math.Abs(span):R} m_fSpeedMax = {Math.Abs(span):R}");

        static string V(Vector3 v) => FormattableString.Invariant($"[ {v.X:R}, {v.Y:R}, {v.Z:R} ]");
        var center = Axis * span;
        var side = Vector3.Zero;
        if (PitchSpreadDegrees > 0)
        {
            var radians = PitchSpreadDegrees * MathF.PI / 180;
            center *= MathF.Cos(radians);
            side = Vector3.UnitY * (Math.Abs(span) * MathF.Sin(radians));
        }
        return $"m_LocalCoordinateSystemSpeedMin = {V(center - side)} m_LocalCoordinateSystemSpeedMax = {V(center + side)}";
    }

    public string Initializers(bool moving)
    {
        if (FixedEndpoints) return Trail;
        var value = moving ? """{ m_nType = "PVEC_TYPE_LITERAL" m_vLiteralValue = [ 0, 0, 0 ] }"""
            : """{ m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 0 }""";
        return Trail + ",\n" + $$"""
            { _class = "C_INIT_InitVec" m_nOutputField = 9 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
              m_bNormalizedOutput = false m_bWritePreviousPosition = false m_InputValue = {{value}} }
            """;
    }

    internal string Offset(bool tip)
    {
        string Component(float axis) => Sprite.AgeCurve(Keys.Select(k =>
            (k.Time, axis * (k.Size.Z + (tip ? k.Size.Y : 0)))).ToArray());
        return $$"""
            {
                m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Component(Axis.X)}}
                m_FloatComponentY = {{Component(Axis.Y)}}
                m_FloatComponentZ = {{Component(Axis.Z)}}
            }
            """;
    }

    public string Operators(string? movement)
    {
        // Save the tip displacement in the unused hitbox offset (9). Undo it before
        // each simulation step so changing length never accelerates the particle.
        const string position = """{ m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 0 }""";
        const string displacement = """{ m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 9 }""";
        static string Set(int field, string expression, string first, string second) => $$"""
            {
                _class = "C_OP_SetVectorAttributeToVectorExpression"
                m_nExpression = "VECTOR_EXPRESSION_{{expression}}"
                m_vInput1 = {{first}}
                m_vInput2 = {{second}}
                m_nOutputField = {{field}}
                m_bNormalizedOutput = false
            }
            """;
        if (FixedEndpoints)
        {
            // Translate the tip directly and derive the base from the fixed span.
            var span = Axis * Keys[0].Size.Y;
            var delta = FormattableString.Invariant($$"""{ m_nType = "PVEC_TYPE_LITERAL" m_vLiteralValue = [ {{span.X:R}}, {{span.Y:R}}, {{span.Z:R}} ] }""");
            var endpoint = Set(21, "SUBTRACT", position, delta);
            return movement == null ? endpoint : movement + ",\n" + endpoint;
        }
        if (movement == null)
        {
            // Anchor both ends to the immutable spawn point, even at zero length.
            const string origin = """{ m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 9 }""";
            return string.Join(",\n", Set(21, "ADD", origin, Offset(false)), Set(0, "ADD", origin, Offset(true)));
        }
        return string.Join(",\n", Set(0, "SUBTRACT", position, displacement), movement,
            Set(21, "ADD", position, Offset(false)),
            Set(9, "INPUT_1", Offset(true), position),
            Set(0, "ADD", position, displacement));
    }

    public string Renderer => TrailRenderer(FixedEndpoints ? Math.Abs(Keys[0].Size.Y) : 0, Keys.Max(k => Math.Abs(k.Size.Y)));

    internal static string TrailRenderer(float minLength, float maxLength,
        int source = 21, bool ignoreDt = true, float shift = 0) => FormattableString.Invariant($$"""
        _class = "C_OP_RenderTrails"
        m_nPrevPntSource = {{source}}
        m_bIgnoreDT = {{(ignoreDt ? "true" : "false")}}
        m_flMinLength = {{minLength:R}}
        m_flMaxLength = {{Math.Max(1, maxLength):R}}
        m_flLengthScale = 1
        m_flLengthFadeInTime = 0
        m_flConstrainRadiusToLengthRatio = 100000
        m_flRadiusHeadTaper = 1
        m_flRadiusTaper = 1
        m_flForwardShift = {{shift:R}}
        m_bEnableFadingAndClamping = false
        """);
}
