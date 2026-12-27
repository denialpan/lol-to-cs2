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
          Bound particles -> CP0 position lock, constant weight or release window
          Rate, duration -> C_OP_ContinuousEmitter (emit rate, emission duration)
          Lifetime -> constant lifespan or C_INIT_InitFloat field 1
          Birth scale -> constant radius or C_INIT_InitFloat field 3
          Scale and opacity curves -> C_OP_SetFloat fields 3 and 7
          SCB mesh -> VMDL when enabled and supported, otherwise sprite projection where available
          Box, ring and sphere -> native placement and launch initializers
          Acceleration and drag -> BasicMovement with per-axis forces where available
          Sprite orientation -> C_OP_RenderSprites (orientation type and roll)
          Stationary hemisphere and nonlinear-angle rays -> randomized length, independent base offset and RGB curves
          Rays and pitched streaks -> C_OP_RenderTrails (anchor, length, forward shift)
          Render pass -> stable child order, CP0 sort origin and depth sort bias
          Material animation -> native UV controls or sampled texture sheets
          Trails -> ropes or origin-anchored trail. Beams -> CP0 to supplied CP1 target
          Child graph -> spawn/death events for bursts and live parent positions for continuous trails
          Repeating bursts -> layer restart. RGB -> normalized age curves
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
        {
            var eligible = timing != null && ParticleExport.CertainTrigger(e) && e.Children.All(c =>
                c.System != null && c.System.Emitters.Where(child => !child.Disabled).All(child =>
                    Source2Analysis.Schedule(child, out _) is {} t && (ParticleExport.CanReceiveEvent(child, t) ||
                        ParticleExport.CanScheduleDelayedBirth(e, timing, child, t) ||
                        ParticleExport.CanFollowParent(e, timing, child, t))));
            if (eligible) Flag("Parent event, scheduled birth or live parent sampling (graph checked during export)");
            else Flag(e.EmitOnDeath ? "Death trigger lost or unresolved" : "Per-particle birth trigger lost or unresolved", PortStatus.Missing);
        }
        if (timing is { Restart: > 0 }) Flag("Repeating layer restart may truncate overlapping lifetimes");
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
        if (e.SingleGroundPulse) Flag("Short travelling ground layer mapped to one pulse at onset");
        var type = SourceType(e);
        var native = exportModels && exportTextures && ScbModel.Supports(e);
        if (native)
        {
            if (ScbModel.NeedsAtlas(e)) Flag("VMDL material animation sampled into 32 UV frames");
            if (!ScbModel.RandomScale(e) && e.BirthScale.Keys.Count == 0 && e.BirthScale.Probabilities.Count > 0) Flag("Mesh birth size sampled at the median per axis");
        }
        else if (exportTextures && e.Mesh != null)
        {
            Flag(e.Mesh.CameraFacing ? "Mesh projected onto a camera sprite with randomized roll" : e.Mesh.Oriented ? "Mesh projected onto its fitted plane with authored scale and yaw" :
                "Mesh projected onto a ground sprite with sampled UVs and yaw");
            if (e.BlackMeshMask) Flag("Black mesh coverage rendered with alpha blending");
        }
        else if (e.Primitive == ParticlePrimitive.CameraQuad && type != "CameraQuad")
            Flag($"{type} falls back to a camera sprite", PortStatus.Missing);
        if (e.Primitive == ParticlePrimitive.Beam) Flag("Straight beam requires a CP1 target");
        if (e.Primitive == ParticlePrimitive.Trail && timing != null)
            Flag(ParticleExport.Ribbon(e, timing) ? "Ribbon through live particles in spawn order" : "Single trail anchored at CP0");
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
        var groundSpin = ParticleExport.HasGroundSpin(e);
        var yaw = groundSpin ? ParticleExport.SpinRange(e.BirthRotation, 1) : default;
        var bakedYaw = exportTextures && e.Texture != null && yaw.Min != yaw.Max;
        var ballistic = ParticleExport.BallisticPlane(e, timing);
        var sweep = exportTextures && ParticleExport.BakeGroundSweep(e, timing);
        if (sweep) Flag("Ground sweep sampled into 16 headings selected at emission");
        var aspect = sweep || bakedYaw || exportTextures && (ParticleExport.HasAspectSheet(e) || ballistic && !e.UniformScale && e.Texture != null);
        if (bakedYaw) Flag("Ground yaw sampled into 16 starting headings");
        if (ParticleExport.HasSystemRotation(e) && native && Randomized(e.BirthRotation))
            Flag("Mesh rotation ranges centred on transformed heading");
        if (Varies(e.BirthColor) && !ParticleExport.KeyedColor(e, timing)) Flag("Birth tint sampled at emitter start");
        if (Randomized(e.BirthColor) && Randomized(e.Color)) Flag("Birth and life tint probabilities paired by channel");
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
        var billboard = ParticleExport.HasBillboardRoll(e) || ParticleExport.HasPlanarRoll(e);
        var keyedAngle = timing is { Rate: > 0, Period: 0, Restart: 0 } &&
            (billboard || ParticleExport.KeyedGroundRoll(e));
        if (e.DragField != null && (timing == null || ParticleExport.ContainedDrag(e, spawn, timing, 1) == null))
            Flag("Spatial drag outside supported launch bounds omitted", PortStatus.Missing);
        if (spawn.Geometry == SpawnGeometry.Sphere && e.Primitive == ParticlePrimitive.Ray && e.EmitRotations.Length == 2) Flag("Two-axis spawn offset sampled on a sphere");
        if (spawn.Geometry == SpawnGeometry.Cone) Flag("Tilt distribution approximated by cone sampling");
        if (aspect && ParticleExport.GroundQuad(e) && ParticleExport.ProjectGroundPitch(e))
            Flag("Small pitch change projected into ground texture frames");
        else if (!native && !groundSpin && ((!billboard && Varies(e.Rotation)) || !keyedAngle && Varies(e.BirthRotation) || (!billboard && !streak && e.Mesh == null && e.BirthRotationVelocity.Constant != Vector3.Zero) ||
            !keyedAngle && Varies(e.BirthRotationVelocity)))
            Flag("Spin or rotation sampled at midlife");
        if (streak && e.BirthRotationVelocity.Constant.X != 0) Flag("Local pitch spin approximated by trail roll");
        if (streak && (e.BirthRotationVelocity.Constant.Y != 0 || e.BirthRotationVelocity.Constant.Z != 0))
            Flag("Trail yaw or Z spin omitted");
        if (ParticleExport.UprightFan(e)) Flag("Vertical sprite faces the camera around world Z");
        else if (!native && e.Mesh != null && (e.BirthRotationVelocity.Constant.X != 0 || e.BirthRotationVelocity.Constant.Z != 0))
            Flag("Out-of-plane mesh spin omitted");
        else if (!native && e.Mesh == null && !radial && !billboard && !groundSpin && Randomized(e.BirthRotation)) Flag("Birth rotation distribution simplified");
        if (e.Primitive == ParticlePrimitive.Ray && e.BirthScale.Probabilities.FirstOrDefault()?.Keys.Any(k => k.Value < 0) == true)
            Flag(exportTextures && ParticleExport.RayMirrorCount(e) > 0 &&
                !ParticleExport.AnimatedUprightRay(e) && ParticleExport.TaperedRayDirection(e) == 0
                ? "Ray UV sign sampled into mirrored sequences independently of width magnitude"
                : "Signed width exported as magnitude without UV mirroring");
        if (!native && (!ParticleExport.KeyedRadius(e, timing) && Varies(e.BirthScale) ||
            e.BirthScale.Probabilities.Skip(sampledAxis ? 2 : e.Primitive == ParticlePrimitive.Ray ? 1 : 0).Any(p => p.Keys.Count > 2)))
            Flag("Birth size sampled or made uniform");
        var keyedPosition = ParticleExport.KeyedPosition(e, timing, native);
        if (keyedPosition && Randomized(e.EmitOffset)) Flag("Animated offset retains initial random spread");
        var motionCard = ParticleExport.MotionCard(e) && spawn.Geometry == SpawnGeometry.Box;
        var velocityCurve = motionCard && ParticleExport.CanMapVelocity(e, timing);
        if (velocityCurve) Flag("Lifetime velocity slopes translated into per-particle force segments");
        if ((Varies(e.Position) || Varies(e.EmitOffset)) && !keyedPosition ||
            Varies(e.BirthVelocity) && !ParticleExport.KeyedVelocity(e, timing) || Varies(e.Velocity) && !velocityCurve ||
            Varies(e.Acceleration) && (!motionCard || e.Acceleration.Probabilities.Count != 0) || Varies(e.BirthAcceleration) ||
            Varies(e.WorldAcceleration) && (!motionCard || e.WorldAcceleration.Probabilities.Count != 0) ||
            Varies(e.BirthDrag) || Varies(e.Drag) || e.EmitRotations.Any(pair => Varies(pair.Angle)))
            Flag("Changing motion sampled at emitter start");
        var reserved = e.Primitive is ParticlePrimitive.Ray or ParticlePrimitive.Beam ||
            spawn.Geometry == SpawnGeometry.Ring || ParticleExport.AnchoredDebris(e, timing) ||
            e.Primitive == ParticlePrimitive.Trail && timing != null && !ParticleExport.Ribbon(e, timing);
        if (Randomized(e.BirthAcceleration) || Randomized(e.BirthDrag) || Randomized(e.Acceleration) ||
            Randomized(e.Drag) || Randomized(e.WorldAcceleration))
            Flag(reserved ? "Random force or drag omitted" : "Force and drag probability curves sampled per axis at birth");
        var drag = e.BirthDrag.Evaluate(0, Vector3.Lerp);
        if (reserved && (drag.X != drag.Y || drag.Y != drag.Z)) Flag("Axis drag reduced to one value");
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
        if (ballistic) Flag("Normal and roll sampled along ballistic motion");
        else if (e.DirectionOriented && e.Primitive == ParticlePrimitive.ArbitraryQuad && !streak && !ParticleExport.GroundQuad(e) && ParticleExport.StraightFrame(e) == null && !ParticleExport.VelocityPlane(e))
            Flag(SpawnConversion.RadialGroundCard(e) ? "Radial ground heading with sampled spark lengths" :
                ParticleExport.RotatedDebrisBurst(e, timing) && ParticleExport.OutwardDebris(e) ?
                "Full turns distributed around the ring with bounded tilt and yaw to separate streaks" :
                ParticleExport.RotatedDebrisBurst(e, timing) ? "Emit rotation ranges mapped to RingWave roll, pitch and yaw with approximate rotation order" :
                ParticleExport.DirectedShell(e) ? "Spherical launch with screen velocity alignment" : "Velocity frame replaced by fixed plane");
        var uprightRay = exportTextures && (ParticleExport.AnimatedUprightRay(e) || ParticleExport.TaperedRayDirection(e) != 0);
        if (uprightRay) Flag("Vertical ray width and base offset baked into lifetime frames");
        if (!uprightRay && !sampledAxis && e.Primitive == ParticlePrimitive.Ray && e.BirthScale.Evaluate(0, Vector3.Lerp).Z != 0 &&
            e.Scale.Keys.Any(k => k.Value.Z != e.Scale.Keys[0].Value.Z))
            Flag("Ray offset may be fitted to length");
        if (ParticleExport.AnchoredDebris(e, timing)) Flag("Shared trail base replaces the radial spawn offset");
        if (exportTextures && ParticleExport.OutwardDebris(e))
            Flag("Outward velocity-aligned streak with projected width approximated at 40 percent");
        var renderer = status == PortStatus.Skipped ? "None" : 
            native ? "C_OP_RenderModels" : uprightRay ? "C_OP_RenderSprites" : timing != null && ParticleExport.Ribbon(e, timing) ? "C_OP_RenderRopes" :
            e.Primitive is ParticlePrimitive.Ray or ParticlePrimitive.Beam or ParticlePrimitive.Trail ||
            streak || ParticleExport.AnchoredDebris(e, timing) ? "C_OP_RenderTrails" : "C_OP_RenderSprites";
        return new(status, renderer, reasons.ToArray());
    }
}
