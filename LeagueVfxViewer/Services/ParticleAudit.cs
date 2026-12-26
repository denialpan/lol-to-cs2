using System.Numerics;
using LeagueToolkit.Hashing;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

public enum PortStatus { Disabled, Control, NoFlag, Approximate, Missing, Skipped }

public sealed record ParticleAudit(PortStatus Status, string Renderer, string[] Reasons)
{
    private static readonly Dictionary<uint, string> Primitives = new[]
    {
        "CameraQuad", "CameraUnitQuad", "ArbitraryQuad", "PlanarProjection", "CameraTrail",
        "ArbitraryTrail", "Ray", "Beam", "CameraSegmentBeam", "NonRenderable", "Mesh", "AttachedMesh",
        "ShapedMesh", "SkinnedMesh", "Projection", "CameraFacingQuad", "SegmentBeam", "Ribbon"
    }.ToDictionary(name => Fnv1a.HashLower("VfxPrimitive" + name));

    // Field presence alone does not establish that a non-default value affects rendering.
    public static IReadOnlyDictionary<uint, string> FieldNames { get; } =
        new[]
        {
            "pass", "particleLinger", "disableBackfaceCull", "isGroundLayer", "importance",
            "depthBiasFactors", "meshRenderFlags", "emitterLinger", "isRotationEnabled", "birthOrbitalVelocity",
            "softParticleParams", "reflectionDefinition", "hasPostRotateOrientation", "fieldCollectionDefinition", "paletteDefinition",
            "birthFrameRate", "uvMode", "isFollowingTerrain", "particleColorTexture", "rateByVelocityFunction",
            "linger", "orbitalVelocity", "birthTranslation", "birthTranslation0", "birthScale1",
            "rotation1", "scale1", "birthRotation1", "birthRotationalVelocity1", "flexScaleEmitOffset",
            "flexBirthScale0", "flexBirthVelocity", "flexRate", "flexParticleLifetime", "flexBirthRotation0",
            "excludedKeywords", "includedKeywords", "requiredKeywords", "keywordsIncluded", "keywordsExcluded",
            "keywordsRequired", "disableDepthTest", "disableDepthWrite", "collisionDefinition", "renderFlags",
            "renderPhaseOverride", "textureMult", "textureMultAddressMode", "texturePixelate", "colorLookUpTypeY",
            "particleBindWeight", "pivot0",
        }.ToDictionary(name => Fnv1a.HashLower(name));

    public const string MappingGuide = """
        Property mappings
          Burst count, delay -> C_OP_InstantaneousEmitter (particle count, start time)
          Persistent singles -> one burst with C_OP_EndCapDecay
          Periodic continuous rate -> oscillating emitter strength
          Fully bound camera sprites -> C_OP_PositionLock on CP0, RGB curves and optional aspect sheet
          Rate, duration -> C_OP_ContinuousEmitter (emit rate, emission duration)
          Lifetime -> constant lifespan or C_INIT_InitFloat field 1
          Birth scale -> constant radius or C_INIT_InitFloat field 3
          Scale and opacity curves -> C_OP_SetFloat fields 3 and 7
          SCB mesh -> VMDL when enabled and supported, otherwise sprite projection where available
          Box, ring and sphere -> native placement and launch initializers
          Acceleration and drag -> C_OP_BasicMovement (combined gravity, one drag value)
          Sprite orientation -> C_OP_RenderSprites (orientation type and roll)
          Stationary hemisphere and nonlinear-angle rays -> randomized length, independent base offset and RGB curves
          Rays and pitched streaks -> C_OP_RenderTrails (anchor, length, forward shift)
          Render pass -> stable child order, CP0 sort origin and depth sort bias
          Material animation -> native UV controls or sampled texture sheets
          Child graph -> simultaneous child systems without per-particle triggers
        """;

    public static string FieldName(uint hash) => FieldNames.GetValueOrDefault(hash) ?? $"0x{hash:x8}";

    public static string SourceType(ParticleEmitterDefinition e) => e.SourcePrimitiveHash is uint hash && hash != 0
        ? Primitives.GetValueOrDefault(hash) ?? $"0x{hash:x8}" : e.Primitive.ToString();

    private static bool Randomized<T>(ParticleCurve<T> curve) =>
        curve.Probabilities.Any(p => p.Keys.Count > 1 && p.Keys.Any(k => k.Value != p.Keys[0].Value));

    private static bool Varies<T>(ParticleCurve<T> curve) =>
        curve.Keys.Count > 1 && curve.Keys.Any(k => !EqualityComparer<T>.Default.Equals(k.Value, curve.Keys[0].Value));

    public static ParticleAudit Inspect(ParticleEmitterDefinition e, bool checkTextures = false)
        => Inspect(e, checkTextures, Source2Analysis.Schedule(e, out var problem), problem);

    internal static ParticleAudit Inspect(ParticleEmitterDefinition e, bool checkTextures, Emission? timing, string problem, bool exportTextures = true, bool exportModels = false)
    {
        if (e.Disabled) return new(PortStatus.Disabled, "None", []);
        var reasons = new List<string>();
        var status = PortStatus.NoFlag;
        void Flag(string reason, PortStatus severity = PortStatus.Approximate)
        {
            if (severity > status) status = severity;
            reasons.Add(reason);
        }
        if (e.Children.Length > 0)
            Flag(e.EmitOnDeath ? "Death trigger lost" : "Per-particle birth trigger lost", PortStatus.Missing);
        if (e.Primitive == ParticlePrimitive.NonRenderable)
            return new(reasons.Count == 0 ? PortStatus.Control : status, "None", reasons.ToArray());
        if (e.IsDistortion)
        {
            if (exportTextures && e.CanDistort)
            {
                Flag($"Distortion mode {e.DistortionMode} approximated with masked screen refraction");
                if (e.SingleDistortionPulse) Flag("Short distortion emitter mapped to one pulse at onset");
            }
            else Flag("Distortion omitted", PortStatus.Skipped);
        }
        if (timing == null) Flag(problem, PortStatus.Skipped);
        var type = SourceType(e);
        var native = exportModels && exportTextures && ScbModel.Supports(e);
        if (native)
        {
            if (ScbModel.NeedsAtlas(e.Material)) Flag("VMDL material animation sampled into 32 UV frames");
            if (e.BirthScale.Probabilities.Count > 0) Flag("Mesh birth size sampled at the median per axis");
        }
        else if (exportTextures && e.Mesh != null)
        {
            Flag(e.Mesh.CameraFacing ? "Mesh projected onto a camera sprite with randomized roll" : e.Mesh.Oriented ? "Mesh projected onto its fitted plane with authored scale and yaw" :
                "Mesh projected onto a ground sprite with sampled UVs and yaw");
            if (e.BlackMeshMask) Flag("Black mesh coverage rendered with alpha blending");
        }
        else if (e.Primitive == ParticlePrimitive.CameraQuad && type != "CameraQuad")
            Flag($"{type} falls back to a camera sprite", PortStatus.Missing);
        if (e.Primitive is ParticlePrimitive.Beam or ParticlePrimitive.Trail)
            Flag($"{e.Primitive} geometry replaced by sprites", PortStatus.Missing);
        if (e.GroundPlane) Flag("Projection flattened to ground plane");
        var follow = ParticleExport.FollowsOrigin(e);
        if (ParticleExport.ReleaseWindow(e) != null) Flag("Attachment release mapped to position-lock fade");
        if ((!follow && e.FollowOrientation) || e.JointIndex >= 0 || (!follow && (e.BindWeight.Constant != 0 || Varies(e.BindWeight))))
            Flag("Attachment motion omitted", PortStatus.Missing);
        if (e.BlendMode == ParticleBlendMode.Subtract && e.Texture != null)
            Flag("Subtractive brightness sampled into black alpha masks");
        else if (e.BlendMode == ParticleBlendMode.None && e.Material.AlphaRef > 0 && e.Material.Lookup?.Image != null)
            Flag("Opaque alpha test baked into texture mask");
        else if (e.PreviewBlendMode is not (ParticleBlendMode.Alpha or ParticleBlendMode.Add or ParticleBlendMode.AlphaAdd or ParticleBlendMode.PremultipliedAlpha))
            Flag($"{e.BlendMode} blend replaced by alpha");
        if (checkTextures && e.TextureMaps().Any(m => m.Image == null))
            Flag("Referenced texture unavailable", PortStatus.Missing);
        if (e.Material.Drive != null || e.Material.Lookup != null || e.Material.BaseUv.Complex ||
            e.Material.MultUv.Complex || (e.FrameCount > 1 && e.FrameRate > 0))
            Flag("Material animation sampled or baked");
        var spawn = SpawnConversion.Convert(e, 1);
        var streak = timing != null && ParticleExport.IsStreak(e, spawn);
        var angleCurves = ParticleExport.RayProbabilities(e, spawn) != null;
        var hemisphere = !angleCurves && ParticleExport.HemisphereRay(e, spawn) != 0;
        var sampledAxis = angleCurves || hemisphere;
        var aspect = exportTextures && ParticleExport.HasAspectSheet(e);
        var animatedTint = native || sampledAxis || streak || follow || (aspect && e.DirectionOriented) ||
            (exportTextures && e.Mesh != null && (e.IsGroundLayer || e.Mesh.CameraFacing));
        if (!animatedTint && e.Color.Keys.Any(k => new Vector3(k.Value.X, k.Value.Y, k.Value.Z) !=
            new Vector3(e.Color.Keys[0].Value.X, e.Color.Keys[0].Value.Y, e.Color.Keys[0].Value.Z)) ||
            Varies(e.BirthColor) || Randomized(e.BirthColor) || Randomized(e.Color))
            Flag("Color variation sampled");
        if (hemisphere) Flag("Hemisphere sampled using normalized random directions");
        if (angleCurves) Flag("Birth pitch and yaw probability curves with interpolated direction components");
        var radial = sampledAxis;
        if (e.Primitive == ParticlePrimitive.Ray && timing != null)
        {
            ParticleExport.RayBirthAngles(e.BirthRotation, out var allDirections, out _);
            if (!sampledAxis && allDirections && ParticleExport.RadialRayBirth(e, timing, spawn) is {} birth)
            {
                radial = true;
                Flag("Full pitch and yaw sampled as a sphere");
                if (birth.Drift > 0) Flag("Sub-percent acceleration drift omitted");
            }
        }
        var billboard = ParticleExport.HasBillboardRoll(e);
        if (e.DragField != null && (timing == null || ParticleExport.ContainedDrag(e, spawn, timing, 1) == null))
            Flag("Spatial drag outside supported launch bounds omitted", PortStatus.Missing);
        if (spawn.Geometry == SpawnGeometry.Sphere && e.Primitive == ParticlePrimitive.Ray && e.EmitRotations.Length == 2) Flag("Two-axis spawn offset sampled on a sphere");
        if (spawn.Geometry == SpawnGeometry.Cone) Flag("Tilt distribution approximated by cone sampling");
        if (Varies(e.Rotation) || Varies(e.BirthRotation) || (!billboard && !streak && e.Mesh == null && e.BirthRotationVelocity.Constant != Vector3.Zero) ||
            Varies(e.BirthRotationVelocity))
            Flag("Spin or rotation sampled at midlife");
        if (streak && e.BirthRotationVelocity.Constant.X != 0) Flag("Local pitch spin approximated by trail roll");
        if (streak && (e.BirthRotationVelocity.Constant.Y != 0 || e.BirthRotationVelocity.Constant.Z != 0))
            Flag("Trail yaw or Z spin omitted");
        if (ParticleExport.UprightFan(e)) Flag("Vertical sprite faces the camera around world Z");
        else if (e.Mesh != null && (e.BirthRotationVelocity.Constant.X != 0 || e.BirthRotationVelocity.Constant.Z != 0))
            Flag("Out-of-plane mesh spin omitted");
        else if (!native && e.Mesh == null && !radial && !billboard && Randomized(e.BirthRotation)) Flag("Birth rotation distribution simplified");
        if (e.Primitive == ParticlePrimitive.Ray && e.BirthScale.Probabilities.FirstOrDefault()?.Keys.Any(k => k.Value < 0) == true)
            Flag("Signed width exported as magnitude without UV mirroring");
        if (Varies(e.BirthScale) || e.BirthScale.Probabilities.Skip(sampledAxis ? 2 : e.Primitive == ParticlePrimitive.Ray ? 1 : 0).Any(p => p.Keys.Count > 2))
            Flag("Birth size sampled or made uniform");
        if (Varies(e.Position) || Varies(e.EmitOffset) || Varies(e.BirthVelocity) || Varies(e.Velocity) ||
            Varies(e.Acceleration) || Varies(e.BirthAcceleration) || Varies(e.WorldAcceleration) ||
            Varies(e.BirthDrag) || Varies(e.Drag) || e.EmitRotations.Any(pair => Varies(pair.Angle)))
            Flag("Changing motion sampled at emitter start");
        if (Randomized(e.BirthAcceleration) || Randomized(e.Acceleration) || Randomized(e.BirthDrag) ||
            Randomized(e.Drag) || Randomized(e.WorldAcceleration)) Flag("Random force or drag omitted");
        var drag = e.BirthDrag.Evaluate(0, Vector3.Lerp);
        if (!streak && (drag.X != drag.Y || drag.Y != drag.Z)) Flag("Axis drag reduced to one value");
        if (e.EmitRotations.Length > 0 && spawn.Geometry == SpawnGeometry.Box &&
            (spawn.PositionMin != spawn.PositionMax || spawn.VelocityMin != spawn.VelocityMax))
            Flag("Rotated launch bounded by a box");
        if (e.Shape == ParticleSpawnShape.Box && !e.FillShape) Flag("Box surface replaced by volume");
        if (aspect) Flag("Independent sprite aspect sampled into texture frames");
        else if (!native && e.Mesh == null && e.Primitive != ParticlePrimitive.Ray && !streak && !e.UniformScale &&
            (e.BirthScale.Constant.X != e.BirthScale.Constant.Y || e.Scale.Constant.X != e.Scale.Constant.Y ||
             e.Scale.Keys.Any(k => k.Value.X != k.Value.Y)))
            Flag("Independent width and height reduced to X radius");
        if (!e.UniformScale && e.DirectionOriented && e.DirectionVelocityScale > 0 &&
            e.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad)
            Flag(streak && ParticleExport.SpeedStreak(e) ? "Trail stretch uses world speed and projected direction" :
                "Speed-dependent billboard stretch is preview only");
        if (e.DirectionOriented && e.Primitive == ParticlePrimitive.ArbitraryQuad && !streak)
            Flag(ParticleExport.RotatedDebrisBurst(e, timing) && ParticleExport.OutwardDebris(e) ?
                "Full turns distributed around the ring with bounded tilt and yaw to separate streaks" :
                ParticleExport.RotatedDebrisBurst(e, timing) ? "Emit rotation ranges mapped to RingWave roll, pitch and yaw with approximate rotation order" :
                ParticleExport.DirectedShell(e) ? "Spherical launch with screen velocity alignment" : "Velocity frame replaced by fixed plane");
        if (!sampledAxis && e.Primitive == ParticlePrimitive.Ray && e.BirthScale.Evaluate(0, Vector3.Lerp).Z != 0 &&
            e.Scale.Keys.Any(k => k.Value.Z != e.Scale.Keys[0].Value.Z))
            Flag("Ray offset may be fitted to length");
        if (ParticleExport.AnchoredDebris(e, timing)) Flag("Shared trail base replaces the radial spawn offset");
        if (exportTextures && ParticleExport.OutwardDebris(e))
            Flag("Outward velocity-aligned streak with projected width approximated at 40 percent");
        var renderer = status == PortStatus.Skipped ? "None" : 
            e.Primitive == ParticlePrimitive.Ray || streak || ParticleExport.AnchoredDebris(e, timing) ? "C_OP_RenderTrails" : "C_OP_RenderSprites";
        return new(status, renderer, reasons.ToArray());
    }
}
