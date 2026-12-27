using System.Numerics;

namespace LeagueVfxViewer.Source2;

public sealed record ModelRenderer(string Path, IReadOnlyList<(float Time, Vector3 Scale)> Keys, bool Translucent,
    int Frames, IReadOnlyList<(float Min, float Max)> Rotation)
{
    public IReadOnlyList<(float Time, Vector3 Degrees)> RotationKeys { get; init; } = [];
    public (float Min, float Max)? YawSpeed { get; init; }
    public Distribution[] ScaleDraws { get; init; } = [];
    // Model rendering ignores sprite radius, roll and trail length. Reuse
    // those scalar attributes for independent, stable XYZ scale draws.
    private static int ScaleField(int i) => i switch { 0 => 3, 1 => 4, _ => 10 };
    internal string ScaleInitializers => string.Join("\n", ScaleDraws.Select((draw, i) => $$"""
        { _class = "C_INIT_InitFloat" m_nOutputField = {{ScaleField(i)}} m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_InputValue = {{draw.Input(80 + i)}} },
        """));
    internal string ScaleOperators => string.Join("\n", ScaleDraws.Select((draw, i) => $$"""
        { _class = "C_OP_SetFloat" m_nOutputField = {{ScaleField(i)}} m_nSetMethod = "PARTICLE_SET_SCALE_INITIAL_VALUE"
          m_InputValue = {{Sprite.AgeCurve(Keys.Select(k => (k.Time, k.Scale[i])).ToArray())}} },
        """));
    public bool ScaleFromRadius { get; init; }
    public bool AlignToHeading { get; init; }
    private (float Min, float Max)? BirthYaw => YawSpeed ??
        (RotationKeys.Count == 0 && Rotation.Count == 3 && Rotation[1].Min != Rotation[1].Max ? Rotation[1] : null);

    // Models do not run the sprite roll operator. Use its speed channel to
    // retain one random draw per particle instead of sampling in the renderer.
    internal string YawInitializer => BirthYaw is {} range ? $$"""
        { _class = "C_INIT_InitFloat" m_nOutputField = 5 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_InputValue = {{Sprite.UniformInput(range.Min, range.Max, 32)}} },
        """ : "";
    internal string YawOperators => YawSpeed == null ? "" : $$"""
        { _class = "C_OP_SetFloat" m_nOutputField = 5 m_nSetMethod = "PARTICLE_SET_SCALE_INITIAL_VALUE"
          m_InputValue = { m_nType = "PF_TYPE_PARTICLE_AGE" } },
        { _class = "C_OP_SetFloat" m_nOutputField = 5 m_nSetMethod = "PARTICLE_SET_ADD_TO_CURRENT_VALUE"
          m_InputValue = {{Sprite.AgeCurve(RotationKeys.Select(k => (k.Time, k.Degrees.Y)).ToArray())}} },
        """;
    public const string FrameAttribute = "$FRAME";

    internal string FrameOperator => Frames == 0 ? "" : $$"""
        { _class = "C_OP_SetFloat" m_nOutputField = 18
          m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_InputValue = {{Sprite.AgeCurve([(0f, 0f), (1f, Frames - 1)])}} },
        """;

    internal string Fields()
    {
        string Axis(int axis) => ScaleDraws.Length > 0
            ? $$"""{ m_nType = "PF_TYPE_PARTICLE_FLOAT" m_nScalarAttribute = {{ScaleField(ScaleDraws.Length == 1 ? 0 : axis)}} }"""
            : ScaleFromRadius
            ? """{ m_nType = "PF_TYPE_PARTICLE_FLOAT" m_nScalarAttribute = 3 }"""
            : Sprite.AgeCurve(Keys.Select(k => (k.Time, k.Scale[axis])).ToArray());
        string Angle(int axis)
        {
            if (axis == 1 && BirthYaw != null)
                return """{ m_nType = "PF_TYPE_PARTICLE_FLOAT" m_nScalarAttribute = 5 }""";
            if (RotationKeys.Count > 0)
                return Sprite.AgeCurve(RotationKeys.Select(k => (k.Time, k.Degrees[axis])).ToArray());
            var (min, max) = Rotation[axis];
            return min == max ? Sprite.AgeCurve([(0, min)]) : Sprite.UniformInput(min, max, 31 + axis);
        }
        var orientation = Rotation.Count == 0 && RotationKeys.Count == 0 ? "" : $$"""
            m_vecLocalRotation = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Angle(0)}}
                m_FloatComponentY = {{Angle(1)}}
                m_FloatComponentZ = {{Angle(2)}} }
            """;
        var material = Frames == 0 ? "" : $$"""
            m_MaterialVars = [ { m_strVariable = "{{FrameAttribute}}" m_nVariableField = 18 m_flScale = 1 } ]
            """;
        return $$"""
            _class = "C_OP_RenderModels"
            m_ModelList = [ { m_model = resource:"{{Path}}" m_flRelativeProbabilityOfSpawn = 1 } ]
            m_bIgnoreRadius = true
            {{(AlignToHeading ? "m_bIgnoreNormal = false m_bOrientZ = false" : "m_bIgnoreNormal = true")}}
            m_bCenterOffset = false
            m_bLocalScale = true
            m_bDisableShadows = true
            {{(Translucent ? "m_bDisableDepthPrepass = true m_bForceDrawInterlevedWithSiblings = true" : "")}}
            m_bAnimated = false
            {{material}}
            {{orientation}}
            m_vecComponentScale = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Axis(0)}}
                m_FloatComponentY = {{Axis(1)}}
                m_FloatComponentZ = {{Axis(2)}} }
            """;
    }
}

// Values are already in Source 2 coordinates and units.
public sealed partial record Sprite(SpawnDistribution Spawn, Vector3 Gravity, Vector4 Color, float Radius, bool Additive)
{
    public bool Hidden { get; init; }
    public ModelRenderer? Model { get; init; }
    public string Texture { get; init; } = "materials/particle/particle_glow_01.vtex";
    public SpriteTexture? BaseLayer { get; init; }
    public SpriteTexture? MultLayer { get; init; }
    public IReadOnlyList<(float Time, Vector3 Normal)> NormalKeys { get; init; } = [];
    public bool VelocityNormal { get; init; }
    public bool AnimatedSheet { get; init; }
    public int SequenceCount { get; init; } = 1;
    public (float Start, float Duration)? SequenceWindow { get; init; }
    public IReadOnlyList<(float Time, float Scale)> BirthRadii { get; init; } = [];
    public IReadOnlyList<(float Time, Vector3 Offset)> BirthOffsets { get; init; } = [];
    public bool DarkeningMask { get; init; }
    public bool Premultiplied { get; init; }
    public (float Start, float End)? ReleaseWindow { get; init; }
    public bool GroundHeading { get; init; }
    public bool InvertHeadingRoll { get; init; }
    public bool RadialHeading { get; init; }
    public bool LocalPlacement { get; init; }
    public bool FollowRotation { get; init; }
    public (float Min, float Max)? BirthRoll { get; init; }
    public float VelocityStretch { get; init; }
    public bool FollowOrigin { get; init; }
    public bool AspectSheet { get; init; }
    public bool AlphaInRgb { get; init; }
    public IReadOnlyList<(float Time, float Scale)> AlphaKeys { get; init; } = [];
    public IReadOnlyList<(float Time, Vector3 Tint)> TintKeys { get; init; } = [];
    public (float Min, float Max) HeightRange { get; init; } = (1, 1);
    public (float Min, float Max) SpinDegrees { get; init; }
    public IReadOnlyList<(float Time, Vector3 Local, Vector3 World)> MotionForces { get; init; } = [];
    public IReadOnlyList<(float Time, float Scale)> BirthRollKeys { get; init; } = [];
    public IReadOnlyList<(float Time, float Scale)> BirthSpinKeys { get; init; } = [];
    public float BirthAngleOffset { get; init; }
    public IReadOnlyList<(float Time, float Scale)> BirthSpinFactors { get; init; } = [];
    public float AlphaRef { get; init; }
    public bool AgeErosion { get; init; }
    public float Softness { get; init; }
    // A null normal denotes a camera-facing billboard. World normals are Z-up.
    public float Refraction { get; init; }
    public bool HeatRefraction { get; init; }
    public Vector3? Normal { get; init; }
    public float RotationDegrees { get; init; }
    public bool ScreenZAligned { get; init; }
    public float AnchoredTrailLimit { get; init; }
    public bool OrientToScreenVelocity { get; init; }
    private bool NativeBillboardRing { get; init; }
    public bool NativeRing => NativeBillboardRing || (Spawn.RingAngles == null && Spawn.ParticlesPerOrbit == 0 && OrientToScreenVelocity && Spawn.Geometry == SpawnGeometry.Ring &&
        Spawn.RadiusMin > 0 && Spawn.RadiusMin == Spawn.RadiusMax &&
        Drag.X == Drag.Y && Drag.Y == Drag.Z && Spawn.PositionMin == Vector3.Zero && Spawn.PositionMax == Vector3.Zero &&
        Spawn.VelocityMin.X == 0 && Spawn.VelocityMin.Y == 0 && Spawn.VelocityMax.X == 0 && Spawn.VelocityMax.Y == 0);
    public RayGeometry? Ray { get; init; }
    public Vector3 Drag { get; init; }
    public Vector3 WorldGravity { get; init; }
    public IReadOnlyList<(float Time, Vector3 Size)> Streak { get; init; } = [];
    public string Orientation => AnchoredTrailLimit > 0 ? "Origin-anchored trail" : Streak.Count > 0 ? "Velocity-aligned streak" : Ray != null ? "World-axis trail" :
        VelocityNormal || NormalKeys.Count != 0 ? "PARTICLE_ORIENTATION_ALIGN_TO_PARTICLE_NORMAL" :
        ScreenZAligned ? "PARTICLE_ORIENTATION_SCREEN_Z_ALIGNED" : Normal switch
    {
        null => "PARTICLE_ORIENTATION_SCREEN_ALIGNED",
        { Z: 1 } => "PARTICLE_ORIENTATION_WORLD_Z_ALIGNED",
        _ => "PARTICLE_ORIENTATION_ALIGN_TO_PARTICLE_NORMAL"
    };
    public IReadOnlyList<(float Time, float Scale)> RadiusKeys { get; init; } = [];
    public IReadOnlyList<(float Time, float Scale)> RadiusMultipliers { get; init; } = [];

    // Use the editor's generic float initializer for lifetime and radius.
    // The older dedicated random initializers can disappear on an editor save.
    // Give each attribute a separate random stream, sampled once at birth.
    internal static string UniformInput(float min, float max, int seed) => FormattableString.Invariant($$"""
        { m_nType = "PF_TYPE_RANDOM_UNIFORM" m_nMapType = "PF_MAP_TYPE_DIRECT" m_flRandomMin = {{min:R}} m_flRandomMax = {{max:R}} m_nRandomSeed = {{seed}} }
        """);

    private static string AtBirth(int field, IReadOnlyList<(float Time, float Scale)> keys) => $$"""
        { _class = "C_INIT_InitFloat" m_nOutputField = {{field}} m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_InputValue = {{Curve(keys, """m_nType = "PF_TYPE_COLLECTION_AGE" """)}} },
        """;

    private string SequenceInitializer()
    {
        if (SequenceCount <= 1) return "";
        if (SequenceWindow is not {} window)
            return $"{{ _class = \"C_INIT_RandomSequence\" m_nSequenceMin = 0 m_nSequenceMax = {SequenceCount - 1} }},";
        // Select the nearest authored aspect once, then let the texture
        // sequence advance independently over normalized particle age.
        var keys = new List<(float, float)> { (window.Start, 0) };
        for (int i = 1; i < SequenceCount; i++)
        {
            var t = window.Start + window.Duration * (i - .5f) / (SequenceCount - 1);
            var previous = t - window.Duration * .0001f;
            if (previous > keys[^1].Item1) keys.Add((previous, i - 1));
            if (t > keys[^1].Item1) keys.Add((t, i));
        }
        keys.Add((window.Start + window.Duration, SequenceCount - 1));
        return AtBirth(9, keys);
    }

    private string RadiusInitializer()
    {
        if (BirthRadii.Count > 0)
        {
            var size = AtBirth(3, BirthRadii);
            if (RadiusMultipliers.Count == 0) return size;
            return size + "\n" + $$"""
                { _class = "C_INIT_InitFloat" m_nOutputField = 3 m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
                  m_InputValue = {{UniformInput(RadiusMultipliers.Min(k => k.Scale), RadiusMultipliers.Max(k => k.Scale), 3)}} },
                """;
        }
        if (RadiusMultipliers.Count == 0) return "";
        // Use actual world-space radii at birth. A normalized 0..1 input
        // leaves sub-unit sprites if the editor drops the random remap.
        var maximum = Radius * RadiusMultipliers.Max(k => k.Scale);
        var input = UniformInput(Radius * RadiusMultipliers.Min(k => k.Scale), maximum, 3);
        if (RadiusMultipliers.Count > 2 && maximum > 0)
        {
            // Keep the random input in radius units even if the editor removes
            // the remap. Map the draw through the authored width distribution.
            var radii = RadiusMultipliers.Select(k => (k.Time * maximum, k.Scale * Radius)).ToArray();
            input = Curve(radii, FormattableString.Invariant($"""
                m_nType = "PF_TYPE_RANDOM_UNIFORM" m_flRandomMin = 0 m_flRandomMax = {maximum:R} m_nRandomSeed = 3
                """));
        }
        return $$"""{ _class = "C_INIT_InitFloat" m_nOutputField = 3 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE" m_InputValue = {{input}} },""";
    }

    public Sprite WithBillboardRingMotion(float lifetime)
    {
        if (OrientToScreenVelocity || Normal != null || Ray != null || Streak.Count != 0 ||
            Spawn.Geometry != SpawnGeometry.Ring || Spawn.RadiusMin <= 0 || Spawn.RadiusMin != Spawn.RadiusMax ||
            Drag.X <= 0 || Drag.X != Drag.Y || Drag.Z > Drag.X ||
            Gravity != Vector3.Zero || WorldGravity != Vector3.Zero) return this;

        // Basic Movement has one drag coefficient. Preserve horizontal reach
        // and match the mean rise at a representative age with constant lift.
        static double Travel(double drag, double time) =>
            drag < 1e-6 ? time : (1 - Math.Exp(-drag * time)) / drag;
        var horizontal = Travel(Drag.X, lifetime);
        var vertical = Travel(Drag.Z, lifetime);
        var meanSpeed = (Spawn.VelocityMin.Z + Spawn.VelocityMax.Z) * .5;
        var lift = lifetime > horizontal ? meanSpeed * (vertical - horizontal) * Drag.X / (lifetime - horizontal) : 0;
        return this with
        {
            NativeBillboardRing = true,
            Drag = new Vector3(Drag.X),
            Gravity = new Vector3(0, 0, (float)lift)
        };
    }

    // Basic Movement accepts one coefficient. Weight each axis by its
    // launch speed, including radial velocity on the axes of the spawn shape.
    private float MovementDrag()
    {
        if (Drag.X == Drag.Y && Drag.Y == Drag.Z) return Drag.X;
        var speed = Vector3.Max(Vector3.Abs(Spawn.VelocityMin), Vector3.Abs(Spawn.VelocityMax));
        var radial = Math.Max(Math.Abs(Spawn.SpeedMin), Math.Abs(Spawn.SpeedMax));
        if (Spawn.Geometry == SpawnGeometry.Ring) speed += new Vector3(radial, radial, Spawn.RingAngles == null ? 0 : radial);
        if (Spawn.Geometry == SpawnGeometry.Sphere) speed += new Vector3(radial);
        if (speed == Vector3.Zero) speed = Vector3.Abs(Gravity + WorldGravity);
        var total = speed.X + speed.Y + speed.Z;
        return total > 0 ? Vector3.Dot(speed / total, Drag) : 0;
    }

    public Sprite Stretch(float factor) => factor == 1 ? this : this with
    {
        Model = Model?.YawSpeed is {} speed ? Model with { YawSpeed = (speed.Min / factor, speed.Max / factor) } : Model,
        BirthColors = BirthColors.Select(k => (k.Time * factor, k.Color)).ToArray(),
        BirthRadii = BirthRadii.Select(k => (k.Time * factor, k.Scale)).ToArray(),
        BirthOffsets = BirthOffsets.Select(k => (k.Time * factor, k.Offset)).ToArray(),
        SequenceWindow = SequenceWindow is {} window ? (window.Start * factor, window.Duration * factor) : null,
        Gravity = Gravity / (factor * factor),
        WorldGravity = WorldGravity / (factor * factor),
        Drag = Drag / factor,
        VelocityStretch = VelocityStretch * factor,
        RandomWorldAcceleration = RandomWorldAcceleration.Select(d => new Distribution(d.Keys.Select(k => (k.Time, k.Scale / (factor * factor))).ToArray())).ToArray(),
        RandomAcceleration = RandomAcceleration.Select(d => new Distribution(d.Keys.Select(k => (k.Time, k.Scale / (factor * factor))).ToArray())).ToArray(),
        SpinDegrees = (SpinDegrees.Min / factor, SpinDegrees.Max / factor),
        BirthRollKeys = BirthRollKeys.Select(k => (k.Time * factor, k.Scale)).ToArray(),
        BirthSpinKeys = BirthSpinKeys.Select(k => (k.Time * factor, k.Scale / factor)).ToArray(),
        MotionForces = MotionForces.Select(k => (k.Time, k.Local / (factor * factor), k.World / (factor * factor))).ToArray(),
        BirthSpinFactors = BirthSpinFactors.Select(k => (k.Time * factor, k.Scale)).ToArray(),
        SpinDistribution = BirthSpinKeys.Count > 0 ? SpinDistribution : SpinDistribution.Select(k => (k.Time, k.Scale / factor)).ToArray(),
        Spawn = Spawn with
        {
            VelocityKeys = Spawn.VelocityKeys.Select(k => new LaunchKey(k.Time * factor, k.Min / factor,
                k.Max / factor, k.RadialMin / factor, k.RadialMax / factor)).ToArray(),
            VelocityMin = Spawn.VelocityMin / factor, VelocityMax = Spawn.VelocityMax / factor,
            SpeedMin = Spawn.SpeedMin / factor, SpeedMax = Spawn.SpeedMax / factor
        }
    };

    private static string ScaleOperator(int field, IReadOnlyList<(float Time, float Scale)> keys)
    {
        if (keys.Count == 0) return "";
        // Scale the initial radius (3) or alpha (7), avoiding cumulative changes.
        return $$"""
            {
                        _class = "C_OP_SetFloat"
                        m_nOutputField = {{field}}
                        m_nSetMethod = "PARTICLE_SET_SCALE_INITIAL_VALUE"
                        m_InputValue = {{AgeCurve(keys)}}
                    },
            """;
    }

    private string TintOperator()
    {
        if (TintKeys.Count == 0) return "";
        string Channel(int i) => AgeCurve(TintKeys.Select(k => (k.Time, k.Tint[i])).ToArray());
        return $$"""
            { _class = "C_OP_SetVec" m_nOutputField = 6 m_bNormalizedOutput = false
              m_nSetMethod = "{{(TintRelative ? "PARTICLE_SET_SCALE_INITIAL_VALUE" : "PARTICLE_SET_REPLACE_VALUE")}}"
              m_InputValue = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Channel(0)}}
                m_FloatComponentY = {{Channel(1)}}
                m_FloatComponentZ = {{Channel(2)}} } },
            """ + "\n        ";
    }

    internal static string AgeCurve(IReadOnlyList<(float Time, float Scale)> keys) =>
        Curve(keys, """m_nType = "PF_TYPE_PARTICLE_AGE_NORMALIZED" """);

    internal static string Curve(IReadOnlyList<(float Time, float Scale)> keys, string input)
    {
        if (keys.All(k => k.Scale == keys[0].Scale))
            return FormattableString.Invariant($$"""{ m_nType = "PF_TYPE_LITERAL" m_flLiteralValue = {{keys[0].Scale:R}} }""");
        var points = new List<string>();
        var tangents = new List<string>();
        // KV3 parses integer-looking tokens as integers. A shortest-roundtrip
        // float such as -530706660 is not that exact integer and fails the cast.
        static string SlopeText(float slope) => Math.Abs(slope) >= 16777216
            ? ((double)slope).ToString("R", System.Globalization.CultureInfo.InvariantCulture)
            : slope.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        float Slope(int i) => (keys[i+1].Scale - keys[i].Scale) / (keys[i+1].Time - keys[i].Time);
        for (var i = 0; i < keys.Count; i++)
        {
            var (time, scale) = keys[i];
            var incoming = Slope(Math.Max(0, i - 1));
            var outgoing = Slope(Math.Min(i, keys.Count - 2));
            points.Add(FormattableString.Invariant($"{{ x = {time:R} y = {scale:R} m_flSlopeIncoming = {SlopeText(incoming)} m_flSlopeOutgoing = {SlopeText(outgoing)} }}"));
            tangents.Add("{ m_nIncomingTangent = \"CURVE_TANGENT_LINEAR\" m_nOutgoingTangent = \"CURVE_TANGENT_LINEAR\" }");
        }
        return FormattableString.Invariant($$"""
            {
                {{input}}
                            m_nMapType = "PF_MAP_TYPE_CURVE"
                            m_Curve = {
                                m_spline = [ {{string.Join(",\n                            ", points)}} ]
                                m_tangents = [ {{string.Join(",\n                            ", tangents)}} ]
                                m_vDomainMins = [ {{Math.Min(0, keys[0].Time):R}}, {{Math.Min(0, keys.Min(k => k.Scale)):R}} ]
                                m_vDomainMaxs = [ {{Math.Max(1, keys[^1].Time):R}}, {{Math.Max(1, keys.Max(k => k.Scale)):R}} ]
                            }
                        }
            """);
    }

    private bool Moving => Gravity != Vector3.Zero || WorldGravity != Vector3.Zero || Spawn.VelocityMin != Vector3.Zero ||
        Spawn.VelocityMax != Vector3.Zero || Spawn.SpeedMin != 0 || Spawn.SpeedMax != 0;
    public bool UsesStationaryTrail => Ray is { NativeTrail: true } && !Moving;

    internal string Fields(string lifetime, string decay, string restart, string? parentEvent)
    {
        var inputs = BaseLayer?.Fields(false, AlphaInRgb) ?? $$"""{ m_hTexture = resource:"{{Texture}}" {{(AlphaInRgb ? "m_nTextureChannels = \"SPRITECARD_TEXTURE_CHANNEL_MIX_RGB\"" : "")}} }""";
        if (MultLayer != null) inputs += ",\n                " + MultLayer.Fields(true);
        // Keep black masks independent of scene fog and lighting. A modest
        // opacity gain deepens the falloff while zero coverage stays transparent.
        var alpha = DarkeningMask ? """
            m_nFogType = "PARTICLE_FOG_DISABLED"
                        m_flFogAmount = 0
                        m_flSelfIllumAmount = 1
                        m_flSourceAlphaValueToMapToZero = 0
                        m_flSourceAlphaValueToMapToOne = 0.8
            """ : AgeErosion
            ? FormattableString.Invariant($"m_nPerParticleAlphaReference = \"SPRITECARD_TEXTURE_PP_SCALE_PARTICLE_AGE\" m_flAlphaReferenceSoftness = {Softness:R}")
            : AlphaRef > 0 ? FormattableString.Invariant($"m_flSourceAlphaValueToMapToZero = {AlphaRef:R} m_flSourceAlphaValueToMapToOne = 1") : "";
        static string Vector(Vector3 v) => FormattableString.Invariant($"[ {v.X:R}, {v.Y:R}, {v.Z:R} ]");
        static int Channel(float v) => (int)MathF.Round(255 * Math.Clamp(v, 0, 1));

        // Approximate continuous damping as a fractional loss per 1/30 second.
        var axisDrag = UsesAxisDrag();
        var damping = axisDrag ? 0 : MovementDrag();
        var forces = "";
        var drag = damping > 0 ? FormattableString.Invariant($" m_fDrag = {1 - MathF.Exp(-damping / 30f):R}") : "";
        var movement = $$"""{ _class = "C_OP_BasicMovement" m_Gravity = {{Vector(Gravity + WorldGravity)}}{{drag}} }""";
        var initializers = Spawn.Initializers(flatRing: NativeRing, local: LocalPlacement, parentEvent: parentEvent);
        if (BirthOffsets.Count > 1)
        {
            string Component(int axis) => BirthOffsets.All(k => k.Offset[axis] == 0) ? "0" :
                Curve(BirthOffsets.Select(k => (k.Time, k.Offset[axis])).ToArray(), """m_nType = "PF_TYPE_COLLECTION_AGE" """);
            var offset = $$"""{ m_nType = "PVEC_TYPE_FLOAT_COMPONENTS" m_FloatComponentX = {{Component(0)}} m_FloatComponentY = {{Component(1)}} m_FloatComponentZ = {{Component(2)}} }""";
            initializers += ",\n" + $$"""
                { _class = "C_INIT_PositionOffset" m_bLocalCoords = {{(LocalPlacement ? "true" : "false")}} m_bProportional = false
                  m_OffsetMin = {{offset}} m_OffsetMax = {{offset}} }
                """;
        }
        if (axisDrag)
        {
            // Scratch vector 9 belongs to ray/beam endpoints on other paths.
            var factors = DragFactors.Length == 0 ? "" : $$"""
                { _class = "C_OP_SetVec" m_nOutputField = 9 m_bNormalizedOutput = false
                  m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE" m_InputValue = {{Components(DragFactors, 50)}} },
                """;
            movement = $$"""
                { _class = "C_OP_SetVec" m_nOutputField = 9 m_bNormalizedOutput = false
                  m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
                  m_InputValue = { m_nType = "PVEC_TYPE_PARTICLE_VELOCITY" } },
                {{factors}}{{movement}}
                """;
            forces = $$"""
                { _class = "C_OP_PerParticleForce" m_nCP = -1 m_flForceScale = 1
                      m_vForce = { m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 9
                        m_vVectorAttributeScale = {{Vector(-Drag)}} } }
                """;
        }
        void AddForce(Distribution[] values, int seed)
        {
            if (values.Length == 0) return;
            if (forces.Length != 0) forces += ",\n";
            forces += $$"""
                { _class = "C_OP_PerParticleForce" m_nCP = -1 m_flForceScale = 1
                  m_vForce = {{Components(values, seed)}} }
                """;
        }
        AddForce(RandomAcceleration, 60);
        AddForce(RandomWorldAcceleration, 70);
        if (MotionForces.Count > 0)
        {
            string Axis(int i) => AgeCurve(MotionForces.Select(k => (k.Time, k.Local[i] + k.World[i])).ToArray());
            if (forces.Length != 0) forces += ",\n";
            forces += $$"""
                { _class = "C_OP_PerParticleForce" m_nCP = -1 m_flForceScale = 1
                  m_vForce = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                    m_FloatComponentX = {{Axis(0)}} m_FloatComponentY = {{Axis(1)}} m_FloatComponentZ = {{Axis(2)}} } }
                """;
        }
        if (forces.Length != 0) forces = "m_ForceGenerators = [\n" + forces + "\n    ]\n    ";
        var operators = movement;
        var renderer = $$"""
            _class = "C_OP_RenderSprites"
                        m_nOrientationType = "{{Orientation}}"
            """;
        if (Ribbon)
        {
            if (TrackTurns) initializers += ",\n" + TurnWidth;
            if (TrackRibbonCutoff)
            {
                initializers += ",\n" + RibbonBirth;
                operators += ",\n" + RibbonFade();
            }
            // Source tessellates between live points. It does not implement
            // League's moving average or its turn-dependent width limit.
            var (min, max) = RibbonSmoothing switch { 2 => (6, 32), 1 => (4, 24), _ => (2, 8) };
            renderer = $$"""
                _class = "C_OP_RenderRopes"
                m_nMinTesselation = {{min}} m_nMaxTesselation = {{max}}
                m_flTessScale = 1
                m_bReverseOrder = {{(RibbonSmoothing == 2 ? "false" : "true")}}
                m_bClosedLoop = false
                {{RibbonCoordinates()}}
                """ + (Normal == null ? "" : "\nm_nOrientationType = \"PARTICLE_ORIENTATION_ALIGN_TO_PARTICLE_NORMAL\" m_nVectorFieldForOrientation = 21");
        }
        else if (Endpoint is int cp)
        {
            // The moving particle is one endpoint. The other follows the target
            // live, without borrowing BasicMovement's previous-position field.
            initializers += ",\n" + RayGeometry.Trail;
            operators += ",\n" + $$"""
                { _class = "C_OP_SetVec" m_nOutputField = 9 m_bNormalizedOutput = false
                  m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
                  m_InputValue = { m_nType = "PVEC_TYPE_CP_RELATIVE_POSITION" m_nControlPoint = {{cp}}
                    m_vCPRelativePosition = [ 0, 0, 0 ] } }
                """;
            renderer = RayGeometry.TrailRenderer(0, 65536, 9);
        }
        else if (AnchoredTrailLimit > 0)
        {
            // The particle is the moving tip. Keep field 2 free for BasicMovement
            // and supply the shared base in field 9, in world coordinates.
            initializers += ",\n" + RayGeometry.Trail;
            var baseInput = $$"""
                { m_nType = "PVEC_TYPE_CP_RELATIVE_POSITION" m_nControlPoint = 0
                  m_vCPRelativePosition = {{Vector(Spawn.PositionMin)}} }
                """;
            initializers += ",\n" + $$"""
                { _class = "C_INIT_InitVec" m_nOutputField = 9 m_bNormalizedOutput = false
                  m_bWritePreviousPosition = false m_InputValue = {{baseInput}} }
                """;
            if (FollowOrigin)
                operators += ",\n" + $$"""
                    { _class = "C_OP_SetVec" m_nOutputField = 9 m_bNormalizedOutput = false
                      m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE" m_InputValue = {{baseInput}} }
                    """;
            // A quad's in-plane roll becomes a twist around the trail axis.
            // Keep these ribbons facing the camera even on the first frame.
            renderer = RayGeometry.TrailRenderer(Spawn.RadiusMin, AnchoredTrailLimit, 9) + "\nm_flRollScale = 0";
        }
        else if (NativeRing && OrientToScreenVelocity)
        {
            // Snapshot the launch after sphere placement. Basic Movement owns
            // position and previous position for the rest of the particle's life.
            initializers += ",\n" + ParticleMotion.Initializer + ",\n" + """
                { _class = "C_INIT_InitVec" m_nOutputField = 21
                  m_InputValue = { m_nType = "PVEC_TYPE_PARTICLE_VELOCITY" } }
                """;
        }
        else if (Streak.Count > 0)
        {
            var randomHeight = HeightRange != (1, 1);
            if (randomHeight)
                initializers += ",\n" + $$"""
                    { _class = "C_INIT_InitFloat" m_nOutputField = 10 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
                      m_InputValue = {{UniformInput(HeightRange.Min, HeightRange.Max, 10)}} }
                    """;
            operators = ParticleMotion.StreakOperators(movement, Streak, randomHeight, VelocityStretch);
            var maxLength = 2 * Streak.Max(k => Math.Abs(k.Size.Y)) * HeightRange.Max;
            if (VelocityStretch > 0)
            {
                var maxSpeed = Vector3.Max(Vector3.Abs(Spawn.VelocityMin), Vector3.Abs(Spawn.VelocityMax)).Length()
                    + Math.Max(Math.Abs(Spawn.SpeedMin), Math.Abs(Spawn.SpeedMax));
                foreach (var key in Spawn.VelocityKeys)
                    maxSpeed = Math.Max(maxSpeed, Vector3.Max(Vector3.Abs(key.Min), Vector3.Abs(key.Max)).Length()
                        + Math.Max(Math.Abs(key.RadialMin), Math.Abs(key.RadialMax)));
                maxLength *= Math.Max(1, maxSpeed * VelocityStretch);
            }
            renderer = RayGeometry.TrailRenderer(0, maxLength, 2, false, .5f);
        }
        else if (UsesStationaryTrail)
            (initializers, operators, renderer) = Ray!.StationaryTrail(Spawn, LocalPlacement);
        else if (Ray != null)
        {
            initializers = Ray.TrailSpawn(Spawn).Initializers(local: LocalPlacement) + ",\n" + Ray.Initializers(Moving);
            operators = Ray.Operators(Moving ? movement : null);
            renderer = Ray.Renderer;
        }
        string BirthAngle(int field, IReadOnlyList<(float Time, float Scale)> keys,
            IReadOnlyList<(float Time, float Scale)> factors, float offset)
        {
            var init = AtBirth(field, keys).TrimEnd(',');
            if (factors.Any(k => k.Scale != 1))
                init += ",\n" + $$"""
                    { _class = "C_INIT_InitFloat" m_nOutputField = {{field}} m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
                      m_InputValue = {{new Distribution(factors).Input(field)}} }
                    """;
            if (offset != 0)
                init += ",\n" + FormattableString.Invariant($$"""
                    { _class = "C_INIT_InitFloat" m_nOutputField = {{field}} m_nSetMethod = "PARTICLE_SET_ADD_TO_CURRENT_VALUE"
                      m_InputValue = {{offset:R}} }
                    """);
            return init;
        }
        if (BirthRollKeys.Count > 0)
            initializers += ",\n" + BirthAngle(4, BirthRollKeys, RollDistribution, BirthAngleOffset);
        else if (RollDistribution.Count > 1)
            initializers += ",\n" + RandomAngle(4, RollDistribution);
        else if (BirthRoll is {} roll)
            initializers += ",\n" + FormattableString.Invariant($$"""
                { _class = "C_INIT_RandomRotation" m_nFieldOutput = 4 m_flDegrees = 0
                  m_flDegreesMin = {{roll.Min:R}} m_flDegreesMax = {{roll.Max:R}} m_bRandomlyFlipDirection = false }
                """);
        if (SpinDegrees != default || BirthSpinKeys.Count > 0)
        {
            if (BirthSpinKeys.Count > 0)
                initializers += ",\n" + BirthAngle(5, BirthSpinKeys, SpinDistribution, 0);
            else if (SpinDistribution.Count > 1)
                initializers += ",\n" + RandomAngle(5, SpinDistribution);
            else initializers += ",\n" + FormattableString.Invariant($$"""
                { _class = "C_INIT_RandomRotationSpeed" m_nFieldOutput = 5 m_flDegrees = 0
                  m_flDegreesMin = {{SpinDegrees.Min:R}} m_flDegreesMax = {{SpinDegrees.Max:R}} m_bRandomlyFlipDirection = false }
                """);
            if (BirthSpinFactors.Count > 1)
                initializers += ",\n" + $$"""
                    { _class = "C_INIT_InitFloat" m_nOutputField = 5 m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
                      m_InputValue = {{Curve(BirthSpinFactors, """m_nType = "PF_TYPE_COLLECTION_AGE" """)}} }
                    """;
            if (RollKeys.Count == 0) operators += ",\n" + """{ _class = "C_OP_SpinUpdate" }""";
            if (!InvertHeadingRoll) renderer += "\nm_flRollScale = 1";
        }
        // Convert CP yaw to the sprite's roll convention exactly once, after
        // either the birth initializer or the continuous heading operator.
        if (InvertHeadingRoll) renderer += "\nm_flRollScale = -1";
        if (RollKeys.Count > 0)
            operators += ",\n" + $$"""
                { _class = "C_OP_SetFloat" m_nOutputField = 4 m_nSetMethod = "PARTICLE_SET_ADD_TO_INITIAL_VALUE"
                  m_InputValue = {{AgeCurve(RollKeys)}} }
                """;
        if (RollKeys.Count > 0 && (SpinDegrees != default || BirthSpinKeys.Count > 0))
            operators += ",\n" + """
                { _class = "C_OP_SetFloat" m_nOutputField = 5 m_nSetMethod = "PARTICLE_SET_SCALE_INITIAL_VALUE"
                  m_InputValue = { m_nType = "PF_TYPE_PARTICLE_AGE" } },
                { _class = "C_OP_SetFloat" m_nOutputField = 4 m_nSetMethod = "PARTICLE_SET_ADD_TO_CURRENT_VALUE"
                  m_InputValue = { m_nType = "PF_TYPE_PARTICLE_FLOAT" m_nScalarAttribute = 5 } }
                """;
        if (Model is { AlignToHeading: true })
        {
            const string heading = """{ m_nType = "PVEC_TYPE_CP_RELATIVE_DIR" m_nControlPoint = 0 m_vCPRelativeDir = [ 1, 0, 0 ] }""";
            initializers += ",\n" + $$"""{ _class = "C_INIT_InitVec" m_nOutputField = 21 m_bNormalizedOutput = true m_InputValue = {{heading}} }""";
            if (FollowRotation)
                operators += ",\n" + $$"""{ _class = "C_OP_SetVec" m_nOutputField = 21 m_bNormalizedOutput = true m_InputValue = {{heading}} }""";
        }
        else if (VelocityNormal || NormalKeys.Count != 0)
        {
            string Axis(int i) => AgeCurve(NormalKeys.Select(k => (k.Time, k.Normal[i])).ToArray());
            var input = VelocityNormal ? """{ m_nType = "PVEC_TYPE_PARTICLE_VELOCITY" }""" : $$"""
                { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                  m_FloatComponentX = {{Axis(0)}} m_FloatComponentY = {{Axis(1)}} m_FloatComponentZ = {{Axis(2)}} }
                """;
            renderer += "\nm_nVectorFieldForOrientation = 21";
            operators += ",\n" + $$"""
                { _class = "C_OP_SetVec" m_nOutputField = 21 m_bNormalizedOutput = true
                  m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
                  m_InputValue = {{input}} }
                """;
        }
        else if ((LocalPlacement || Spawn.WorldAxes || FollowRotation) && Normal is {} plane && plane != Vector3.UnitZ &&
            !ScreenZAligned && Ray == null && Streak.Count == 0 && AnchoredTrailLimit == 0)
        {
            // Explicitly initialize the renderer's normal after box placement.
            // A fixed world plane must not inherit the attachment's axes.
            var input = Spawn.WorldAxes ? $$"""
                { m_nType = "PVEC_TYPE_LITERAL" m_vLiteralValue = {{Vector(plane)}} }
                """ : $$"""
                { m_nType = "PVEC_TYPE_CP_RELATIVE_DIR" m_nControlPoint = 0 m_vCPRelativeDir = {{Vector(plane)}} }
                """;
            initializers += ",\n" + $$"""
                { _class = "C_INIT_InitVec" m_nOutputField = 21 m_bNormalizedOutput = true m_InputValue = {{input}} }
                """;
            if (FollowRotation)
                operators += ",\n" + $$"""
                    { _class = "C_OP_SetVec" m_nOutputField = 21 m_bNormalizedOutput = true m_InputValue = {{input}} }
                    """;
        }
        if (RadialHeading)
            initializers += ",\n" + """{ _class = "C_INIT_Orient2DRelToCP" m_nCP = 0 m_nFieldOutput = 4 m_flRotOffset = 0 }""";
        else if (GroundHeading && FollowRotation)
            operators += ",\n" + """{ _class = "C_OP_RemapControlPointOrientationToRotation" m_nCP = 0 m_nFieldOutput = 4 m_nComponent = 1 m_flOffsetRot = 0 }""";
        else if (GroundHeading)
            initializers += ",\n" + """
                { _class = "C_INIT_RemapInitialTransformDirectionToRotation" m_nFieldOutput = 4 m_nComponent = 1
                  m_TransformInput = { m_nType = "PT_TYPE_CONTROL_POINT" m_nControlPoint = 0 m_bUseOrientation = true } }
                """;
        var release = ReleaseWindow is {} window ? FormattableString.Invariant($$"""
                  m_flStartTime_min = {{window.Start:R}} m_flStartTime_max = {{window.Start:R}}
                  m_flEndTime_min = {{window.End:R}} m_flEndTime_max = {{window.End:R}}
            """) : "";
        if (FollowOrigin)
            operators += ",\n" + $$"""
                { _class = "C_OP_PositionLock"
                  m_TransformInput = { m_nType = "PT_TYPE_CONTROL_POINT" m_nControlPoint = 0 }
                  {{release}}{{(BindStrength == 1 ? "" : FormattableString.Invariant($" m_flOpStrength = {BindStrength:R}"))}}
                  m_bLockRot = {{(FollowRotation ? "true" : "false")}} m_flPrevPosScale = 1 }
                """;
        var heat = HeatRefraction ? """
            m_nFogType = "PARTICLE_FOG_DISABLED"
            m_flFogAmount = 0
            m_bTintByGlobalLight = false
            m_bSaturateColorPreAlphaBlend = false
            m_bCannotBeRefracted = true
            m_nRefractBlurRadius = 0
            """ : "";
        var renderFields = Model?.Fields() ?? $$"""
                        {{renderer}}
                        m_nOutputBlendMode = "PARTICLE_OUTPUT_BLEND_MODE_{{OutputBlend}}"{{TrailAlphaScale}}
                        {{alpha}}
                        {{heat}}
                        {{(Refraction > 0 ? FormattableString.Invariant($"m_bRefract = true m_bRefractSolid = false m_bRefract2Passes = false m_flRefractAmount = {Refraction:R}") : "")}}
                        {{(AnimatedSheet ? "m_nAnimationType = \"ANIMATION_TYPE_FIT_LIFETIME\" m_flAnimationRate = 1 m_bBlendFramesSeq0 = true" : "")}}
                        m_vecTexturesInput = [ {{inputs}} ]
            """;
        var renderers = Hidden ? "" : $$"""
            {
            {{renderFields}}
            }
            {{(OrientToScreenVelocity ? """, { _class = "C_OP_RenderScreenVelocityRotate" m_flForwardDegrees = 0 }""" : "")}}
            """;
        return FormattableString.Invariant($$"""
            m_flConstantRadius = {{Radius:R}}
                m_ConstantNormal = {{Vector(Normal ?? Vector3.UnitZ)}}
                m_flConstantRotation = {{RotationDegrees:R}}
                m_ConstantColor = [ {{Channel(Color.X)}}, {{Channel(Color.Y)}}, {{Channel(Color.Z)}}, {{Channel(Color.W)}} ]
                m_Initializers = [
                    {{Model?.YawInitializer}}
                    {{Model?.ScaleInitializers}}
                    {{EmitterColorInputs()}}
                    {{BirthInputs()}}
                    {{RadiusInitializer()}}
                    {{SequenceInitializer()}}
                    {{(lifetime.Length == 0 ? "" : lifetime + ",")}}
                    {{initializers}}
                ]
                m_Operators = [
                    { _class = "{{decay}}" }{{restart}},
                    {{Model?.FrameOperator}}
                    {{Model?.YawOperators}}
                    {{Model?.ScaleOperators}}
                    {{ScaleOperator(3, RadiusKeys)}}
                    {{ScaleOperator(7, AlphaKeys)}}
                    {{TintOperator()}}{{operators}}
                ]
                {{Spawn.PreEmission(UsesStationaryTrail && Ray is { HasSampledAxis: false }, NativeRing, RibbonTracking())}}{{forces}}m_Renderers = [
                    {{renderers}}
                ]
            """);
    }
}
