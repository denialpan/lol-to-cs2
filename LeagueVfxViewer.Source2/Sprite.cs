using System.Numerics;

namespace LeagueVfxViewer.Source2;

public sealed record ModelRenderer(string Path, IReadOnlyList<(float Time, Vector3 Scale)> Keys, bool Translucent,
    int Frames, IReadOnlyList<(float Min, float Max)> Rotation)
{
    public const string FrameAttribute = "$FRAME";

    internal string FrameOperator => Frames == 0 ? "" : $$"""
        { _class = "C_OP_SetFloat" m_nOutputField = 18
          m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_InputValue = {{Sprite.AgeCurve([(0f, 0f), (1f, Frames - 1)])}} },
        """;

    internal string Fields()
    {
        string Axis(int axis) => Sprite.AgeCurve(Keys.Select(k => (k.Time, k.Scale[axis])).ToArray());
        string Angle(int axis)
        {
            var (min, max) = Rotation[axis];
            return min == max ? Sprite.AgeCurve([(0, min)]) : Sprite.UniformInput(min, max, 31 + axis);
        }
        var orientation = Rotation.Count == 0 ? "" : $$"""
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
            m_bIgnoreNormal = true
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
public sealed record Sprite(SpawnDistribution Spawn, Vector3 Gravity, Vector4 Color, float Radius, bool Additive)
{
    public ModelRenderer? Model { get; init; }
    public string Texture { get; init; } = "materials/particle/particle_glow_01.vtex";
    public SpriteTexture? BaseLayer { get; init; }
    public SpriteTexture? MultLayer { get; init; }
    public bool AnimatedSheet { get; init; }
    public int SequenceCount { get; init; } = 1;
    public bool DarkeningMask { get; init; }
    public bool Premultiplied { get; init; }
    public (float Start, float End)? ReleaseWindow { get; init; }
    public bool GroundHeading { get; init; }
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
    public float AlphaRef { get; init; }
    public bool AgeErosion { get; init; }
    public float Softness { get; init; }
    // A null normal denotes a camera-facing billboard. World normals are Z-up.
    public float Refraction { get; init; }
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

    private string RadiusInitializer()
    {
        if (RadiusMultipliers.Count == 0) return "";
        // Use actual world-space radii at birth. A normalized 0..1 input
        // leaves sub-unit sprites if the editor drops the random remap.
        var maximum = Radius * RadiusMultipliers.Max(k => k.Scale);
        var input = UniformInput(Radius * RadiusMultipliers.Min(k => k.Scale), maximum, 3);
        if (Ray != null && RadiusMultipliers.Count > 2 && maximum > 0)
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
        Gravity = Gravity / (factor * factor),
        WorldGravity = WorldGravity / (factor * factor),
        Drag = Drag / factor,
        VelocityStretch = VelocityStretch * factor,
        SpinDegrees = (SpinDegrees.Min / factor, SpinDegrees.Max / factor),
        Spawn = Spawn with
        {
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
              m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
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
        float Slope(int i) => (keys[i+1].Scale - keys[i].Scale) / (keys[i+1].Time - keys[i].Time);
        for (var i = 0; i < keys.Count; i++)
        {
            var (time, scale) = keys[i];
            var incoming = Slope(Math.Max(0, i - 1));
            var outgoing = Slope(Math.Min(i, keys.Count - 2));
            points.Add(FormattableString.Invariant($"{{ x = {time:R} y = {scale:R} m_flSlopeIncoming = {incoming:R} m_flSlopeOutgoing = {outgoing:R} }}"));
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

    internal string Fields(string lifetime, string decay)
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
        var axisDrag = Streak.Count > 0 && (Drag.X != Drag.Y || Drag.Y != Drag.Z) &&
            (Drag.X != Drag.Y || Spawn.VelocityMin.Z != 0 || Spawn.VelocityMax.Z != 0 ||
             Spawn.Geometry == SpawnGeometry.Sphere || Gravity.Z + WorldGravity.Z != 0);
        var damping = axisDrag ? 0 : MovementDrag();
        var forces = "";
        var drag = damping > 0 ? FormattableString.Invariant($" m_fDrag = {1 - MathF.Exp(-damping / 30f):R}") : "";
        var movement = $$"""{ _class = "C_OP_BasicMovement" m_Gravity = {{Vector(Gravity + WorldGravity)}}{{drag}} }""";
        var initializers = Spawn.Initializers(flatRing: NativeRing, local: LocalPlacement);
        var operators = movement;
        var renderer = $$"""
            _class = "C_OP_RenderSprites"
                        m_nOrientationType = "{{Orientation}}"
            """;
        if (AnchoredTrailLimit > 0)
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
            if (axisDrag)
            {
                // Cache velocity in scratch vector 9 before integration. The force
                // reads it with component-wise scaling, leaving position to Basic Movement.
                movement = $$"""
                    { _class = "C_OP_SetVec" m_nOutputField = 9 m_bNormalizedOutput = false
                      m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
                      m_InputValue = { m_nType = "PVEC_TYPE_PARTICLE_VELOCITY" } },
                    {{movement}}
                    """;
                forces = $$"""
                    m_ForceGenerators = [
                        { _class = "C_OP_PerParticleForce" m_nCP = -1 m_flForceScale = 1
                          m_vForce = { m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 9
                            m_vVectorAttributeScale = {{Vector(-Drag)}} } }
                    ]
                    """ + "\n    ";
            }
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
        if (BirthRoll is {} roll)
            initializers += ",\n" + FormattableString.Invariant($$"""
                { _class = "C_INIT_RandomRotation" m_nFieldOutput = 4 m_flDegrees = 0
                  m_flDegreesMin = {{roll.Min:R}} m_flDegreesMax = {{roll.Max:R}} m_bRandomlyFlipDirection = false }
                """);
        if (SpinDegrees != default)
        {
            initializers += ",\n" + FormattableString.Invariant($$"""
                { _class = "C_INIT_RandomRotationSpeed" m_nFieldOutput = 5 m_flDegrees = 0
                  m_flDegreesMin = {{SpinDegrees.Min:R}} m_flDegreesMax = {{SpinDegrees.Max:R}} m_bRandomlyFlipDirection = false }
                """);
            operators += ",\n" + """{ _class = "C_OP_SpinUpdate" }""";
            renderer += "\nm_flRollScale = 1";
        }
        if ((LocalPlacement || Spawn.WorldAxes) && Normal is {} plane && plane != Vector3.UnitZ &&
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
        if (GroundHeading && FollowRotation)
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
                  {{release}}
                  m_bLockRot = {{(FollowRotation ? "true" : "false")}} m_flPrevPosScale = 1 }
                """;
        var renderFields = Model?.Fields() ?? $$"""
                        {{renderer}}
                        m_nOutputBlendMode = "PARTICLE_OUTPUT_BLEND_MODE_{{(Premultiplied ? "BLEND_ADD" : Additive ? "ADD" : "ALPHA")}}"
                        {{alpha}}
                        {{(Refraction > 0 ? FormattableString.Invariant($"m_bRefract = true m_flRefractAmount = {Refraction:R}") : "")}}
                        {{(AnimatedSheet ? "m_nAnimationType = \"ANIMATION_TYPE_FIT_LIFETIME\" m_flAnimationRate = 1 m_bBlendFramesSeq0 = true" : "")}}
                        m_vecTexturesInput = [ {{inputs}} ]
            """;
        return FormattableString.Invariant($$"""
            m_flConstantRadius = {{Radius:R}}
                m_ConstantNormal = {{Vector(Normal ?? Vector3.UnitZ)}}
                m_flConstantRotation = {{RotationDegrees:R}}
                m_ConstantColor = [ {{Channel(Color.X)}}, {{Channel(Color.Y)}}, {{Channel(Color.Z)}}, {{Channel(Color.W)}} ]
                m_Initializers = [
                    {{RadiusInitializer()}}
                    {{(SequenceCount > 1 ? $"{{ _class = \"C_INIT_RandomSequence\" m_nSequenceMin = 0 m_nSequenceMax = {SequenceCount - 1} }}," : "")}}
                    {{(lifetime.Length == 0 ? "" : lifetime + ",")}}
                    {{initializers}}
                ]
                m_Operators = [
                    { _class = "{{decay}}" },
                    {{Model?.FrameOperator}}
                    {{ScaleOperator(3, RadiusKeys)}}
                    {{ScaleOperator(7, AlphaKeys)}}
                    {{TintOperator()}}{{operators}}
                ]
                {{Spawn.PreEmission(UsesStationaryTrail && Ray is { HasSampledAxis: false }, NativeRing)}}{{forces}}m_Renderers = [
                    {
            {{renderFields}}
                    }
                    {{(OrientToScreenVelocity ? """, { _class = "C_OP_RenderScreenVelocityRotate" m_flForwardDegrees = 0 }""" : "")}}
                ]
            """);
    }
}
