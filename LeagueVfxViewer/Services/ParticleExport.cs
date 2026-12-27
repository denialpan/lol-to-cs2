using System.IO;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

public sealed partial class ParticleExport
{
    public string ParticleFolder { get; }
    public string TextureFolder { get; }
    public IReadOnlyDictionary<string, string> Files { get; }
    public IReadOnlyDictionary<string, ParticleTextureData> Images { get; }
    public ParticleSystemDefinition Preview { get; }
    public float DurationScale { get; private init; } = 1;
    private readonly Dictionary<string, ParticleSheet> _sheets;
    private readonly Dictionary<string, ParticleSheet> _modelAtlases;
    public int SheetCount => _sheets.Keys.Count(id => Files.ContainsKey(id + ".mks")) + _modelAtlases.Count;
    public int TextureCount => Images.Count + _sheets.Count + 2 * _modelAtlases.Count;
    public IEnumerable<string> SheetFrames => _sheets.SelectMany(pair =>
        Enumerable.Range(0, pair.Value.FrameCount).Select(i => $"{pair.Key}_{i:00}.png"))
        .Concat(_modelAtlases.Keys.SelectMany(id => new[] { id + ".png", id + "_alpha.png" }));

    public ParticleTextureData? PreviewImage(string name)
    {
        if (Images.TryGetValue(name, out var image)) return image;
        if (name.StartsWith("scb_") && name.EndsWith(".png"))
        {
            var alpha = name.EndsWith("_alpha.png");
            if (!_modelAtlases.TryGetValue(alpha ? name[..^10] : name[..^4], out var atlas)) return null;
            var baked = atlas.ModelAtlas();
            return alpha ? ScbModel.Opacity(baked) : baked;
        }
        var split = name.LastIndexOf('_');
        if (split < 0 || !name.EndsWith(".png", StringComparison.Ordinal) ||
            !_sheets.TryGetValue(name[..split], out var sheet) ||
            !int.TryParse(name[(split+1)..^4], out int index) || index < 0 || index >= sheet.FrameCount)
            return null;
        return sheet.Render(index);
    }
    public int Layers => Preview.AllEmitters().Count();
    private readonly string _destination;

    private ParticleExport(string destination, string particleFolder, string textureFolder, Dictionary<string,string> files,
        Dictionary<string, ParticleTextureData> images, Dictionary<string, ParticleSheet> sheets,
        Dictionary<string, ParticleSheet> modelAtlases, ParticleSystemDefinition preview)
    {
        _destination = destination;
        ParticleFolder = particleFolder;
        TextureFolder = textureFolder;
        Files = files.AsReadOnly();
        Images = images.AsReadOnly();
        _sheets = sheets;
        _modelAtlases = modelAtlases;
        Preview = preview;
    }

    private static string Slug(string text) => Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9_]+", "_").Trim('_');

    internal static string EffectFolder(string name)
    {
        var folder = "fx_" + Slug(name);
        return folder.Length > 80 ? folder[..80] : folder;
    }

    internal static void ValidateOptions(float scale, float durationScale, string destination)
    {
        if (!float.IsFinite(durationScale) || durationScale < .25f || durationScale > 4)
            throw new ArgumentException("Enter a duration multiplier from 0.25 to 4.");
        if (!float.IsFinite(scale) || scale <= 0 || scale > 100)
            throw new ArgumentException("Enter a scale above 0 and at most 100.");
        if (destination.Length > 0)
        {
            destination = Path.GetFullPath(destination);
            var parts = Path.TrimEndingDirectorySeparator(destination).Split(Path.DirectorySeparatorChar);
            var index = Array.FindLastIndex(parts, p => p.Equals("csgo_addons", StringComparison.OrdinalIgnoreCase));
            var wrongAddonLevel = index >= 0 && index != parts.Length - 2;
            var compiledRoot = index > 0 && parts[index - 1].Equals("game", StringComparison.OrdinalIgnoreCase);
            var resourceFolder = index < 0 && parts.Any(p => p.Equals("particles", StringComparison.OrdinalIgnoreCase)
                || p.Equals("materials", StringComparison.OrdinalIgnoreCase) || p.Equals("models", StringComparison.OrdinalIgnoreCase));
            if (wrongAddonLevel || compiledRoot || resourceFolder)
                throw new ArgumentException(@"Choose the addon root under content\csgo_addons, for example content\csgo_addons\my_addon.");
        }

    }

    public static ParticleExport Build(ParticleSystemDefinition root, bool children, float scale, string destination,
        bool exportTextures = true, float durationScale = 1, bool exportModels = false, bool translucentModels = true,
        TrailPreviewMotion? trailMotion = null, TrailBlendMode trailBlend = TrailBlendMode.Original,
        TrailOrientation trailOrientation = TrailOrientation.Original, bool narrowTrailTurns = false)
    {
        ValidateOptions(scale, durationScale, destination);
        if (destination.Length > 0) destination = Path.GetFullPath(destination);
        var folder = EffectFolder(root.Name);
        var particleFolder = $"particles/league/{folder}";
        var textureFolder = $"materials/particle/league/{folder}";
        var files = new Dictionary<string, string>();
        var images = new Dictionary<string, ParticleTextureData>();
        var sheets = new Dictionary<string, ParticleSheet>();
        var modelAtlases = new Dictionary<string, ParticleSheet>();
        var textures = new Dictionary<(ParticleTextureData, int, int, int, int, bool, bool), string>();
        var preview = new List<ParticleEmitterDefinition>();
        var liveChildren = new Dictionary<string, Dictionary<ParticleSystemDefinition, List<ParticleEmitterDefinition>>>();
        var layers = new List<(string File, int Pass, bool StackedGlow, Emission Timing, Sprite Sprite,
            ParticleSystemDefinition Owner, ParticleEmitterDefinition Emitter, bool Local, Func<float, int, ParticleEmitterDefinition> Preview)>();
        var origins = new Dictionary<ParticleSystemDefinition, float>();
        var fixedAnchors = new Dictionary<string, Vector3>();
        var notes = new StringBuilder();
        if (trailMotion != null && !(children ? root.AllEmitters() : root.Emitters).Any(e =>
            !e.Disabled && e.Primitive == ParticlePrimitive.Trail && Source2Analysis.Schedule(e, out _) is {} timing && Ribbon(e, timing)))
            trailMotion = null;
        var yForward = trailMotion?.YForward ?? (root.InferTrailAxis() == TrailForwardAxis.Y);
        Vector3 Convert(Vector3 v) => new Vector3(v.X, -v.Z, v.Y) * scale;
        string Texture(ParticleTextureData source, ParticleEmitterDefinition? emitter = null, bool alphaInRgb = false,
            ParticleTextureData? frame = null, bool glow = false)
        {
            var key = (source, emitter?.AtlasColumns ?? 1, emitter?.AtlasRows ?? 1,
                emitter?.FrameCount ?? 1, emitter?.StartFrame ?? 0, alphaInRgb, glow);
            if (textures.TryGetValue(key, out var existing)) return existing;
            // A live editor can retain an older opaque texture when a numbered
            // slot switches between baked RGB and an authored opacity mask.
            var prefix = glow && !alphaInRgb ? "sprite_glow_mask" : "sprite";
            var id = $"{prefix}_{images.Count + 1:000}";
            textures.Add(key, id);
            var image = frame ?? source;
            images.Add(id + ".png", ExportTexture.Limit(alphaInRgb ? ExportTexture.Additive(image, glow) : image));
            files.Add(id + ".vtex", Vtex.FromPng($"{textureFolder}/{id}.png"));
            return id;
        }
        // League forward (+Z) becomes -Y after converting to Z-up. Source
        // control points face +X. Use one heading for the entire local effect,
        // including centered layers, but leave centered bursts and world FX alone.
        // Some strips have their pivot at the near edge in the SCB itself.
        // Their emitter can be centered even though the geometry extends forward.
        static bool ForwardStrip(ParticleEmitterDefinition layer)
        {
            if (layer.Scb is not { Length: > 0 } corners) return false;
            var min = corners[0].Position;
            var max = min;
            foreach (var corner in corners)
            {
                min = Vector3.Min(min, corner.Position);
                max = Vector3.Max(max, corner.Position);
            }
            var span = max - min;
            return span.Z > Math.Max(span.X, span.Y) && (min.Z >= -1e-4f || max.Z <= 1e-4f);
        }
        var localHeadings = new Dictionary<ParticleSystemDefinition, bool>();
        bool HasLocalOffset(ParticleSystemDefinition system)
        {
            if (localHeadings.TryGetValue(system, out var found)) return found;
            return localHeadings[system] = system.Emitters.Any(layer =>
            {
                if (layer.Disabled || layer.Primitive == ParticlePrimitive.NonRenderable) return false;
                // A root that already points local forward vertically has no
                // horizontal heading to remap. Rotating only its local layers
                // would separate them from the rest of the effect.
                var forward = Vector3.Transform(Vector3.UnitZ, layer.SystemRotation);
                if (Math.Abs(forward.Y) > .99999f) return false;
                if ((layer.LocalOrientation || layer.FollowOrientation) && ForwardStrip(layer)) return true;
                if (!layer.LocalOrientation) return false;
                var bounds = SpawnConversion.Convert(layer, 1);
                var sum = Vector3.Transform(bounds.PositionMin + bounds.PositionMax, SourceBasis(layer.SystemRotation));
                return sum.X * sum.X + sum.Y * sum.Y > 1e-6f;
            });
        }
        var analysis = Source2Analysis.Analyze(root, children, (system, e, timing) =>
        {
            var label = system.Name + " / " + e.Name;
            // The warning's swipe should fire with the rest of Dust. Keep the
            // authored 30 ms lead-in when Dust is exported on its own.
            if (!ReferenceEquals(system, root) &&
                system.Name.EndsWith("_R_Cas_Dust", StringComparison.OrdinalIgnoreCase) &&
                e.Name.StartsWith("slice", StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(timing.Delay - .03f) < .0001f && timing.LifetimeSeconds.Count == 0 &&
                root.Emitters.Any(parent => !parent.Disabled && !parent.EmitOnDeath && CertainTrigger(parent) &&
                    parent.Children.Any(link => ReferenceEquals(link.System, system))) &&
                CanReceiveEvent(e, timing with { Delay = 0 }))
            {
                timing = timing with { Delay = 0 };
                notes.AppendLine($"{label} - synchronized swipe with Dust birth (30 ms lead-in removed).");
            }
            if ((e.IsDistortion && (!exportTextures || !e.CanDistort)) ||
                e.Primitive == ParticlePrimitive.NonRenderable && (!children || !e.Children.Any(c => c.System != null)))
            {
                notes.AppendLine($"Skipped {label} (distortion or non-rendering layer)");
                return;
            }

            var birthSize = e.BirthScale.Evaluate(0, Vector3.Lerp) * scale;
            var isRay = e.Primitive == ParticlePrimitive.Ray;
            var native = exportModels && exportTextures && ScbModel.Supports(e);
            if (exportModels && e.Scb != null && !native)
                notes.AppendLine($"{label} - sprite fallback (unsupported mesh transform, material or textures disabled).");
            var groundSpin = HasGroundSpin(e);
            var yawRange = groundSpin ? SpinRange(e.BirthRotation, 1) : default;
            // World-Z cards can show identical initial headings despite a random
            // roll initializer. Store the sampled yaw in the selected sequence.
            var bakeYaw = exportTextures && e.Texture != null && groundSpin && yawRange.Min != yawRange.Max;
            var groundRoll = KeyedGroundRoll(e);
            var bakeSweep = exportTextures && BakeGroundSweep(e, timing);
            var ballistic = BallisticPlane(e, timing);
            var aspect = bakeYaw || bakeSweep || !native && exportTextures && (HasAspectSheet(e) ||
                ballistic && !e.UniformScale && e.Texture != null);
            var planar = aspect && GroundQuad(e);
            var canSampleAspect = planar || aspect && !bakeYaw && KeyedRadius(e, timing) &&
                !HasBillboardRoll(e) && !HasPlanarRoll(e);
            var growth = canSampleAspect ? ParticleSheet.BirthGrowth(e, timing) : null;
            var projectileCard = e.CardFor(system.PathHash);
            var movingLocal = projectileCard != ProjectileCard.None ||
                trailMotion != null && (e.LocalOrientation || e.FollowOrientation);
            var alignForward = !movingLocal && (e.LocalOrientation || e.FollowOrientation && e.Scb != null) && HasLocalOffset(system);
            var envelope = growth?.Envelope ?? (aspect ? ParticleSheet.Envelope(e) : Vector3.One);
            var billboard = HasBillboardRoll(e);
            var planarRoll = HasPlanarRoll(e);
            var rollAxis = planarRoll ? 2 : 0;
            var mesh = !native && exportTextures && e.Texture != null ? e.Mesh : null;
            var fan = UprightFan(e);
            var meshAxis = mesh is { CameraFacing: true } ? 2 : 1;
            var roll = mesh != null ? SpinRange(e.BirthRotation, meshAxis) : billboard || planarRoll ? SpinRange(e.BirthRotation, rollAxis) : default;
            var bakeRoll = bakeYaw || bakeSweep || aspect && !planarRoll && e.BirthRotation.Keys.Count == 0 && e.BirthRotationVelocity.Keys.Count == 0 && roll.Max - roll.Min >= 359.99f &&
                e.BirthRotationVelocity.Constant.X == 0 && e.Rotation.Keys.Count == 0 &&
                e.BirthRotation.Probabilities.FirstOrDefault() is { Keys.Count: <= 2 };
            var subtract = !e.IsDistortion && exportTextures && e.BlendMode == ParticleBlendMode.Subtract && e.Texture != null;
            var radius = aspect ? Math.Max(.1f, ParticleSheet.Extent(birthSize)) : Math.Abs(birthSize.X) * (isRay ? 0.5f : 1f);
            if (mesh is { Oriented: true }) radius = mesh.Extent * scale;
            else if (mesh != null) radius *= mesh.Extent;
            else if (!native && e.Mesh != null) notes.AppendLine($"{label} - ground projection requires texture export.");
            var scaleTimes = e.Scale.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
                .Append(0f).Append(1f).Distinct().Order().ToList();
            if (aspect && !bakeRoll && !planar && !e.UniformScale && e.Primitive == ParticlePrimitive.CameraQuad)
            {
                // The sheet divides by the larger half-extent at each age.
                // Keep the radius linear on each side of a width/height crossover.
                var basisSize = (growth == null ? birthSize : new Vector3(radius)) * envelope;
                foreach (var (a, b) in scaleTimes.Zip(scaleTimes.Skip(1)).ToArray())
                {
                    var first = basisSize * e.Scale.Evaluate(a, Vector3.Lerp);
                    var last = basisSize * e.Scale.Evaluate(b, Vector3.Lerp);
                    foreach (var sign in new[] { -1, 1 })
                    {
                        var x = first.X + sign * first.Y;
                        var y = last.X + sign * last.Y;
                        if (x*y < 0) scaleTimes.Add(float.Lerp(a, b, x / (x-y)));
                    }
                }
            }
            var keys = scaleTimes.Distinct().Order()
                .Select(t => (Time: t, Scale: mesh is { Oriented: true } ? 1f : aspect
                    ? ParticleSheet.FrameExtent(e, (growth == null ? birthSize : new Vector3(radius)) * envelope * e.Scale.Evaluate(t, Vector3.Lerp), bakeRoll) / radius
                    : Math.Abs(e.Scale.Evaluate(t, Vector3.Lerp).X))).ToArray();
            var animated = keys.Any(k => k.Scale != keys[0].Scale);
            if (!animated) radius *= keys[0].Scale;
            var multipliers = aspect || mesh is { Oriented: true } ? [] : WidthMultipliers(e.BirthScale.Probabilities.FirstOrDefault(), isRay);
            // A uniform pulse can put its random multiplier on the lifetime
            // scale instead of birthScale. Keep a single draw for the pulse.
            if (e.Primitive == ParticlePrimitive.CameraQuad && e.UniformScale && !aspect &&
                e.Mesh == null && e.Scb == null && e.BirthScale.Probabilities.Count == 0 &&
                e.Scale.Keys.Count > 1 && e.Scale.Probabilities.FirstOrDefault() is { Keys.Count: > 1 } pulse &&
                pulse.Keys.All(k => k.Value > 0))
                multipliers = WidthMultipliers(pulse, false);
            // With an emitter-age initializer the base supplies only the life
            // curve. Multiplying by the first birth key here would freeze zeros.
            var keyedColor = KeyedColor(e, timing);
            var birthColor = keyedColor ? Vector4.One : e.BirthColor.Evaluate(0, Vector4.Lerp);
            var spawn = SpawnConversion.Convert(e, scale);
            // A fixed camera flash follows CP0 translation without inheriting
            // its orientation. Make the authored world offset explicit.
            if (e.Primitive == ParticlePrimitive.CameraQuad && !e.LocalOrientation && !e.FollowOrientation &&
                FollowsOrigin(e) && spawn.Geometry == SpawnGeometry.Box && spawn.PositionMin == spawn.PositionMax &&
                spawn.PositionMin != Vector3.Zero && spawn.VelocityMin == Vector3.Zero && spawn.VelocityMax == Vector3.Zero &&
                e.Position.Keys.Count == 0 && e.EmitOffset.Keys.Count == 0 && e.BirthVelocity.Keys.Count == 0)
                spawn = spawn with { WorldAxes = true };
            var radialCard = SpawnConversion.RadialGroundCard(e);
            if (radialCard)
                notes.AppendLine($"{label} - ground card facing radial motion, ring radius {spawn.RadiusMin:R}, texture side offset {SpawnConversion.CardSideOffset(e) * scale:R}.");
            var anchored = AnchoredDebris(e, timing);
            if (RotatedDebrisBurst(e, timing))
            {
                // RingWave rotates the spawn offset and radial launch together.
                // A separate vertical velocity would double-count the tilt.
                var anglesAtBirth = SpawnConversion.ShellAngles(e);
                // A zero-radius ring can collapse its radial direction. Give the tip
                // one scaled unit of separation while the base remains at the center.
                if (anchored) spawn = spawn with { RadiusMin = scale, RadiusMax = scale };
                if (OutwardDebris(e))
                {
                    // RingWave already distributes azimuth over a full turn.
                    // Reapplying three unrestricted turns clusters the streaks.
                    // Reserve most of each sector for separation and allow lift.
                    var limit = new Vector3(30, 30, 72f / timing.Burst);
                    var spread = Vector3.Min(limit, (anglesAtBirth.Max - anglesAtBirth.Min) * .5f);
                    anglesAtBirth = (-spread, spread);
                }
                spawn = spawn with
                {
                    Geometry = SpawnGeometry.Ring, ParticlesPerOrbit = timing.Burst,
                    RingAngles = anglesAtBirth
                };
                notes.AppendLine($"{label} - RingWave roll, pitch, yaw in degrees {anglesAtBirth.Min} to {anglesAtBirth.Max}.");
            }
            var streak = IsStreak(e, spawn);
            var follow = FollowsOrigin(e);
            var angleCurves = RayProbabilities(e, spawn);
            var hemisphere = angleCurves == null ? HemisphereRay(e, spawn) : 0;
            var randomColor = !subtract && (e.BirthColor.Probabilities.Count > 0 || e.Color.Probabilities.Count > 0);
            var randomTint = randomColor && e.BirthColor.Probabilities.Take(3).Concat(e.Color.Probabilities.Take(3))
                .Any(p => p.Keys.Count == 0 ? p.Constant != 1 : p.Keys.Any(k => k.Value != 1));
            var color = birthColor * e.Color.Evaluate(0, Vector4.Lerp);
            var relativeTint = randomTint || keyedColor && e.Color.Keys.Count > 0;
            if (relativeTint) color = new Vector4(Vector3.One, color.W);
            var alphaKeys = e.Color.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
                .Append(0f).Append(1f).Distinct().Order()
                .Select(t => (Time: t, Scale: Math.Clamp(birthColor.W * e.Color.Evaluate(t, Vector4.Lerp).W, 0, 1)))
                .ToArray();
            var tints = alphaKeys.Select(k =>
            {
                var c = birthColor * e.Color.Evaluate(k.Time, Vector4.Lerp);
                return (k.Time, Tint: new Vector3(c.X, c.Y, c.Z));
            }).ToArray();
            if (!relativeTint && tints.All(k => k.Tint == tints[0].Tint)) tints = [];
            color.W = alphaKeys.Max(k => k.Scale);
            if (alphaKeys.All(k => k.Scale == color.W)) alphaKeys = [];
            else if (color.W > 0) alphaKeys = alphaKeys.Select(k => (k.Time, k.Scale / color.W)).ToArray();
            // The preview blends subtractive RGB with (Zero, OneMinusSrcColor).
            // Its alpha is only used for rejection, never as a second fade.
            if (subtract)
            {
                color.W = 1;
                alphaKeys = [];
            }
            var birthAngles = FixedBirthAngles(e);
            var allDirections = false;
            var pitchSpread = 0f;
            if (isRay) birthAngles = RayBirthAngles(e.BirthRotation, out allDirections, out pitchSpread);
            var angles = streak || billboard || planarRoll || groundSpin || planar ? birthAngles + e.Rotation.Evaluate(0, Vector3.Lerp) : ExportAngles(e, timing, birthAngles);
            var (normal, rotation, upright) = SpritePlane(e, angles);
            if (mesh is { Oriented: true }) (normal, rotation, upright) = (mesh.Normal, 0, false);
            else if (mesh is { CameraFacing: true }) (normal, rotation, upright) = (null, 0, false);
            else if (mesh != null) (normal, rotation, upright) = (Vector3.UnitZ, roll.Min == roll.Max ? roll.Min : 0, false);
            if (planar) (normal, rotation, upright) = (Vector3.UnitZ, 0, false);
            if (fan) (normal, rotation, upright) = (Vector3.UnitY, 0, true);
            if (billboard || planarRoll)
                rotation = roll.Min == roll.Max ? roll.Min + e.Rotation.Evaluate(0, Vector3.Lerp)[rollAxis] : 0;
            RayGeometry? ray = null;
            if (isRay)
            {
                var r = angles * (MathF.PI / 180);
                var axis = Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(r.Y, r.X, r.Z));
                var direction = MathF.Abs(axis.Y) > 0.9999999f ? Vector3.UnitZ * Math.Sign(axis.Y)
                    : new Vector3(axis.X, -axis.Z, axis.Y);
                ray = new(direction, keys.Select(k =>
                {
                    var size = birthSize * e.Scale.Evaluate(k.Time, Vector3.Lerp);
                    return (k.Time, e.UniformScale ? new Vector3(size.X) : size);
                }).ToArray())
                {
                    Angles = angleCurves, Hemisphere = hemisphere,
                    LengthMultipliers = angleCurves == null && hemisphere == 0 ? [] : WidthMultipliers(e.BirthScale.Probabilities.ElementAtOrDefault(1), true),
                    AllDirections = angleCurves == null && allDirections,
                    PitchSpreadDegrees = direction == Vector3.UnitZ && angles.Y == 0 ? pitchSpread : 0
                };
                rotation = 0;
            }
            var drag = Vector3.Max(Vector3.Zero, e.BirthDrag.Evaluate(0, Vector3.Lerp)) +
                new Vector3(Math.Max(0, e.Drag.Evaluate(0, float.Lerp)));
            if (ContainedDrag(e, spawn, timing, scale) is {} fieldDrag)
            {
                drag += new Vector3(fieldDrag);
                notes.AppendLine($"{label} - launch remains inside drag volume, adding {fieldDrag} to all axes.");
            }
            var height = streak ? WidthMultipliers(e.BirthScale.Probabilities.ElementAtOrDefault(1), false) : [];
            var screenVelocity = !anchored && !streak && e.DirectionOriented &&
                (e.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad || DirectedShell(e));
            var velocityNormal = !anchored && !streak && !screenVelocity && VelocityPlane(e);
            if (screenVelocity) (normal, upright) = (null, false);
            if (velocityNormal)
            {
                // Local +Z follows motion. Texture up is local +X, a quarter
                // turn from the world-up reference around the moving normal.
                (normal, rotation, upright) = (null, -90 + angles.Z, false);
                notes.AppendLine($"{label} - quad normal follows live velocity, preserving local roll.");
            }
            if (e.IsDistortion)
            {
                // Match the scene-sampling preview. Source color controls
                // opacity only and must never tint the displacement vectors.
                color = new(Vector3.One, color.W);
                randomTint = false;
                tints = [];
                notes.AppendLine($"{label} - distortion mode {e.DistortionMode}, refraction only {e.DistortionStrength:R}, no color pass.");
            }
            var sprite = new Sprite(spawn,
                Convert(e.BirthAcceleration.Evaluate(0, Vector3.Lerp) + e.Acceleration.Evaluate(0, Vector3.Lerp)),
                color, Math.Max(0.1f, radius),
                !e.IsDistortion && !e.BlackMeshMask && e.BlendMode is ParticleBlendMode.Add or ParticleBlendMode.AlphaAdd)
                { Ray = ray, Normal = normal, ScreenZAligned = upright, RotationDegrees = anchored || streak || screenVelocity || radialCard ? 0 : rotation, RadiusKeys = animated ? keys : [],
                    RadialHeading = radialCard,
                    OrientToScreenVelocity = screenVelocity, VelocityNormal = velocityNormal,
                    AnchoredTrailLimit = anchored ? spawn.RadiusMax + spawn.SpeedMax * timing.MaxLifespan : 0,
                    Refraction = e.IsDistortion ? e.DistortionStrength : 0,
                    VelocityStretch = streak && SpeedStreak(e) ? e.DirectionVelocityScale / scale : 0,
                    BirthRoll = (mesh != null || billboard || planarRoll) && roll.Min != roll.Max ? roll : null,
                    FollowRotation = (follow || normal != null && !isRay && !streak) && e.FollowOrientation,
                    ReleaseWindow = follow ? ReleaseWindow(e) : null,
                    GroundHeading = planar && (e.LocalOrientation || e.FollowOrientation),
                    LocalPlacement = e.LocalOrientation && (native || planar || mesh != null || follow || e.FollowOrientation),
                    FollowOrigin = follow, AspectSheet = aspect,
                    Premultiplied = !e.IsDistortion && e.BlendMode == ParticleBlendMode.PremultipliedAlpha,
                    TintKeys = tints,
                    HeightRange = height.Length == 0 ? (1, 1) : (height.Min(k => k.Scale), height.Max(k => k.Scale)),
                    SpinDegrees = mesh != null ? SpinRange(e.BirthRotationVelocity, meshAxis) : streak || billboard || planarRoll ? SpinRange(e.BirthRotationVelocity, rollAxis) : default,
                    Drag = new(drag.X, drag.Z, drag.Y), WorldGravity = Convert(e.WorldAcceleration.Evaluate(0, Vector3.Lerp)),
                    Streak = streak ? keys.Select(k => (k.Time, birthSize * e.Scale.Evaluate(k.Time, Vector3.Lerp))).ToArray() : [],
                    RadiusMultipliers = multipliers, AlphaKeys = alphaKeys };
            sprite = Channels(sprite, e, timing, scale, billboard || planarRoll, rollAxis, relativeTint, randomColor);
            if (sprite.Ribbon && e.Trail is {} trail)
            {
                sprite = sprite with { TrailBlend = trailBlend, NarrowTrailTurns = narrowTrailTurns };
                if (trailBlend != TrailBlendMode.Original)
                    notes.AppendLine($"{label} - trail blend: {trailBlend}");
                notes.AppendLine($"{label} - rope smoothing {trail.Smoothing}, repeat {sprite.RibbonRepeat:R} Source units, point limit {trail.MaxAddedPerFrame} (0 unlimited).");
                if (trail.Smoothing > 0 && !narrowTrailTurns) notes.AppendLine("Rope tessellation approximates joint smoothing and does not reproduce corner narrowing.");
                if (trail.Tiling.Keys.Count > 1 || trail.Tiling.Probabilities.Count > 0)
                    notes.AppendLine("Rope repeat uses the first tiling value for the entire ribbon.");
            }
            if (groundRoll && ContinuousBirths(timing))
            {
                // Pitch is fixed at a quarter turn. Yaw and local roll now
                // share the vertical axis and combine into one heading.
                var pitch = Math.Sign(FixedBirthAngles(e).X);
                float Heading(Vector3 v) => (v.Y - pitch * v.Z) * (MathF.PI / 180);
                var phase = BirthPhase(e);
                var headings = e.BirthRotation.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
                    .Append(0f).Append(1f).Distinct().Order().Select(t =>
                        (timing.Delay + phase * t, Heading(e.BirthRotation.Evaluate(t, Vector3.Lerp)))).ToArray();
                sprite = sprite with { Normal = Vector3.UnitZ, RotationDegrees = 0, BirthRollKeys = headings };
            }
            if (groundSpin)
            {
                var axis = e.BirthRotationVelocity.Evaluate(0, Vector3.Lerp).Y != 0 ? 1 : 2;
                var sign = axis == 1 ? 1 : -Math.Sign(angles.X);
                var speed = SpinRange(e.BirthRotationVelocity, axis);
                var initial = e.BirthRotationVelocity.Evaluate(0, Vector3.Lerp)[axis];
                var shift = -Math.Sign(angles.X) * angles.Z;
                var random = yawRange.Min != yawRange.Max;
                sprite = sprite with
                {
                    RotationDegrees = random ? 0 : rotation,
                    BirthRoll = random ? (yawRange.Min + shift, yawRange.Max + shift) : null,
                    SpinDegrees = sign < 0 ? (-speed.Max, -speed.Min) : speed,
                    SpinDistribution = e.BirthRotationVelocity.Probabilities.ElementAtOrDefault(axis) is { Keys.Count: > 2 } distribution
                        ? Samples(distribution, v => v * initial * sign * MathF.PI / 180).Keys : [],
                    BirthSpinFactors = initial == 0 ? [] : e.BirthRotationVelocity.Keys.Select(k =>
                        (timing.Delay + BirthPhase(e) * k.Time, k.Value[axis] / initial)).ToArray()
                };
                notes.AppendLine($"{label} - ground yaw {yawRange.Min:R} to {yawRange.Max:R}, spin {sprite.SpinDegrees} degrees/s.");
            }
            if (sprite.Endpoint == 1) notes.AppendLine($"{label} - supply CP1 for the beam target.");
            if (sprite.Endpoint == 0) notes.AppendLine($"{label} - single trail follows CP0 at its base.");
            if (angleCurves != null)
                notes.AppendLine($"{label} - independent pitch and yaw probability curves sampled at birth, with a fixed direction over life.");
            if (ray is { Hemisphere: not 0 })
                notes.AppendLine($"{label} - hemisphere direction sampled at birth, independent length distribution and axial offset curve.");
            if (ray is { AllDirections: true } && RadialRayBirth(e, timing, spawn) is {} birth)
            {
                sprite = sprite with
                {
                    Ray = ray with { BirthLength = (birth.Base * scale, birth.Min * scale, birth.Max * scale) },
                    Gravity = Vector3.Zero, WorldGravity = Vector3.Zero
                };
                notes.AppendLine($"{label} - random sphere direction, birth length {birth.Min * scale:0.###} to {birth.Max * scale:0.###}, scaled by particle age.");
                if (birth.Drift > 0) notes.AppendLine($"    Ignored up to {birth.Drift * scale:0.###} units of acceleration drift.");
            }
            // Break up a uniform advancing edge without changing the spawn circle
            // or the average speed. Preserve authored ranges when present.
            if (sprite.NativeRing && spawn.SpeedMin > 0 && spawn.SpeedMin == spawn.SpeedMax && spawn.VelocityMin.Z != spawn.VelocityMax.Z)
            {
                var variation = spawn.SpeedMin * .2f;
                sprite = sprite with { Spawn = spawn with { SpeedMin = spawn.SpeedMin - variation, SpeedMax = spawn.SpeedMax + variation } };
            }
            sprite = sprite.WithBillboardRingMotion((timing.Lifespan + timing.MaxLifespan) * .5f);
            if (ray?.Keys.Any(k => !float.IsFinite(k.Size.LengthSquared())) == true || keys.Any(k => !float.IsFinite(k.Scale)) || !float.IsFinite(angles.LengthSquared()) || !float.IsFinite(sprite.Radius) || !float.IsFinite(color.LengthSquared()) ||
                multipliers.Any(k => !float.IsFinite(k.Scale * sprite.Radius)) ||
                !float.IsFinite(sprite.Drag.LengthSquared()) || !float.IsFinite(sprite.WorldGravity.LengthSquared()) ||
                !float.IsFinite(sprite.VelocityStretch + roll.Min + roll.Max) ||
                !float.IsFinite(sprite.HeightRange.Min + sprite.HeightRange.Max + sprite.SpinDegrees.Min + sprite.SpinDegrees.Max) ||
                tints.Any(k => !float.IsFinite(k.Tint.LengthSquared())) ||
                sprite.Streak.Any(k => !float.IsFinite(k.Size.LengthSquared())) ||
                !sprite.Spawn.IsFinite || !float.IsFinite(sprite.Gravity.LengthSquared()))
            {
                notes.AppendLine($"Skipped {label} (invalid numeric values)");
                return;
            }
            var name = Slug(e.Name);
            var file = $"layer_{layers.Count + 1:000}_{name[..Math.Min(48, name.Length)]}.vpcf";
            ParticleTextureData? image = null;
            // A translating vertical ray faces the camera around Z. Keep its
            // base in BasicMovement and bake growth into a bottom-aligned card.
            var stackedGlow = false;
            var uprightSpan = 0f;
            var verticalSign = exportTextures && ray is { RandomDirection: false } ? TaperedRayDirection(e) : 0;
            (float Time, float Scale)[] heatFade = [];
            if (verticalSign != 0)
            {
                uprightSpan = ray!.Keys.Max(k => k.Size.Y * ParticleSheet.Envelope(e).Y + k.Size.Z) / scale;
            }
            else if (exportTextures && alignForward && follow && !e.UniformScale &&
                ray is { RandomDirection: false } && ray.Axis == Vector3.UnitZ &&
                ray.Keys.All(k => k.Size.Z == 0 && k.Size.Y > 0) &&
                spawn.VelocityMin.Z > 0 && e.Texture != null)
            {
                var envelopeSize = ParticleSheet.Envelope(e);
                uprightSpan = ray.Keys.Max(k => Math.Max(Math.Abs(k.Size.X) * envelopeSize.X, k.Size.Y * envelopeSize.Y)) / scale;
            }
            else if (exportTextures && ray is { RandomDirection: false } && AnimatedUprightRay(e))
            {
                // Fit the full source interval [gap, gap + length] in a fixed
                // square. Its lower edge follows the moving particle origin.
                var envelopeSize = ParticleSheet.Envelope(e);
                uprightSpan = ray.Keys.Max(k => Math.Max(Math.Abs(k.Size.X) * envelopeSize.X, k.Size.Y + k.Size.Z)) / scale;
            }
            if (native)
            {
                var id = $"scb_{layers.Count + 1:000}";
                var atlas = ScbModel.NeedsAtlas(e)
                    ? ParticleSheet.ForModel(e, (timing.Lifespan + timing.MaxLifespan) * .5f) : null;
                var model = ScbModel.Write(e, birthSize, alignForward, id, folder, files, images, translucentModels, atlas?.ModelUv,
                    (timing.Lifespan + timing.MaxLifespan) * .5f);
                if (atlas != null)
                {
                    modelAtlases.Add(id, atlas);
                    notes.AppendLine($"{label} - {model.Frames} UV material frames sampled over particle age.");
                }
                var dynamicSize = e.UniformScale && e.BirthScale.Keys.Count > 0;
                if (model.ScaleDraws.Length > 0)
                    notes.AppendLine($"{label} - stable mesh birth scale draws multiplied by XYZ lifetime curves.");
                else if (!dynamicSize && e.BirthScale.Probabilities.Count > 0)
                    notes.AppendLine($"{label} - mesh birth size uses the median of each random scale channel.");
                sprite = sprite with { Model = model with { ScaleFromRadius = dynamicSize }, RadiusKeys = [], RadiusMultipliers = [],
                    RotationDegrees = 0, BirthRoll = null, SpinDegrees = default };
                var phase = BirthPhase(e);
                (float Time, float Scale)[] BirthCurve(ParticleCurve<Vector3> curve, Func<Vector3, float> value) =>
                    curve.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1).Append(0f).Append(1f).Distinct().Order()
                        .Select(t => (timing.Delay + t * phase, value(curve.Evaluate(t, Vector3.Lerp)))).ToArray();
                if (dynamicSize)
                {
                    sprite = sprite with
                    {
                        BirthRadii = BirthCurve(e.BirthScale, v => v.X * scale),
                        RadiusMultipliers = multipliers, RadiusKeys = keys
                    };
                    notes.AppendLine($"{label} - uniform mesh size sampled at emission, then scaled by particle age.");
                }
                image = e.Texture;
                notes.AppendLine($"{label} - {model.Path}, {e.Scb!.Length / 3} triangles, animated XYZ scale and opacity, " +
                    (translucentModels ? $"{e.BlendMode} with depth prepass disabled." : "original mesh material."));
            }
            else if (exportTextures && e.Texture is { } source)
            {
                var m = e.Material;
                foreach (var missing in m.Maps().Where(map => map.Image == null))
                    notes.AppendLine($"{label} · unavailable map {missing.Path ?? missing.Hash.ToString("x16")}");
                var life = (timing.Lifespan + timing.MaxLifespan) * .5f;
                var ageErosion = m.Drive is { Keys.Count: 2 } drive && m.Erosion == null &&
                    drive.Keys[0] == new ParticleKey<float>(0, 0) && drive.Keys[1] == new ParticleKey<float>(1, 1) &&
                    m.Mixer.Keys.Count == 0 && m.Mixer.Constant == Vector4.UnitW && m.Width >= 1;
                static bool Scrolls(ParticleUv uv) => uv.Scroll.Constant != Vector2.Zero || uv.Spin.Constant != 0;
                // Constant erosion keys do not animate the ribbon. A simple longitudinal
                // scroll can run on the transposed texture without a flipbook per point.
                var constantMask = sprite.Ribbon && m.Drive is {} maskDrive &&
                    maskDrive.Keys.All(k => k.Value == maskDrive.Evaluate(0, float.Lerp)) &&
                    m.Mixer.Keys.All(k => k.Value == m.Mixer.Evaluate(0, Vector4.Lerp));
                var scrollV = sprite.Ribbon && sprite.RibbonRepeat > 0 && m.Mult == null && !m.BaseUv.Complex &&
                    m.BaseUv.Scroll.Keys.Count == 0 && m.BaseUv.Scroll.Constant.Y == 0 &&
                    m.BaseUv.Spin.Constant == 0 && m.BaseUv.Scale.Constant == Vector2.One &&
                    m.BaseUv.Rotation.Constant == 0 && m.BaseUv.Address == 0
                        ? m.BaseUv.Scroll.Constant.X * life : 0;
                var animatedTexture = uprightSpan > 0 || mesh is { Animated: true } || subtract ||
                    sprite.Ribbon && (Scrolls(m.BaseUv) && scrollV == 0 || m.Mult != null && Scrolls(m.MultUv) ||
                        e.Trail?.Tiling.Constant.Y > 0 && e.Scale.Keys.Count > 1) ||
                    (aspect && (e.Scale.Keys.Count > 1 && !(bakeYaw && e.UniformScale) || m.Drive != null)) || m.Lookup?.Image != null || (m.Drive != null && !ageErosion && !constantMask) ||
                    m.BaseUv.Complex || (m.Mult?.Image != null && (m.MultUv.Complex || m.MultGrid != Vector2.One)) ||
                    (e.FrameCount > 1 && e.FrameRate > 0);
                var mirrors = uprightSpan == 0 ? RayMirrorCount(e) : 0;
                if (mirrors > 0) notes.AppendLine($"{label} - signed ray width, mirrored UV sequences sampled at birth.");
                var useSheet = sprite.Ribbon || mirrors > 0 || aspect || OutwardDebris(e) || mesh != null || e.IsDistortion || animatedTexture || (e.RandomStartFrame && e.FrameCount > 1);
                var alphaInRgb = sprite.Additive && e.BlendMode == ParticleBlendMode.AlphaAdd &&
                    (useSheet || (m.AlphaRef == 0 && m.Drive == null && m.Mult?.Image == null));
                sprite = sprite with { AlphaInRgb = alphaInRgb };
                if (useSheet)
                {
                    if (alphaInRgb) notes.AppendLine($"{label} · additive coverage encoded in RGB");
                    var id = $"sprite_sheet_{sheets.Count + 1:000}";
                    var sheet = new ParticleSheet(e, life, alphaInRgb, animatedTexture, aspect || uprightSpan > 0, subtract, bakeRoll, anchored, alignForward && planar, uprightSpan, growth)
                    {
                        // The forward conversion maps this -X normal to -Y.
                        // Correct the card's in-plane axes without moving its center.
                        BirthSweep = bakeSweep, MirrorVariants = mirrors, VerticalSign = verticalSign, Rope = sprite.Ribbon,
                        WaveSide = projectileCard == ProjectileCard.SideWave ? Math.Sign(e.BirthVelocity.Constant.X) : 0,
                        ClockwiseMesh = alignForward && mesh is { Oriented: true } &&
                            Vector3.DistanceSquared(mesh.Normal, -Vector3.UnitX) < 1e-10f
                    };
                    if (sheet.ClockwiseMesh)
                        notes.AppendLine($"{label} - XZ mesh projection turned 90 degrees clockwise about its center.");
                    if (e.CanDistort && sprite.AlphaKeys.Count == 0) heatFade = sheet.HeatFade();
                    if (sprite.Ribbon && sheet.FrameCount == 1 && !e.IsDistortion)
                    {
                        // Keep lazy frame generation, but bypass the atlas packer and
                        // its cell borders for a repeating, single-image rope.
                        id = $"sprite_rope_{layers.Count + 1:000}";
                        sheets.Add(id, sheet);
                        files.Add(id + "_00.vtex", Vtex.FromPng($"{textureFolder}/{id}_00.png"));
                        var path = $"{textureFolder}/{id}_00.vtex";
                        sprite = sprite with
                        {
                            Texture = path,
                            BaseLayer = new SpriteTexture(path, Vector2.One, new Vector2(0, scrollV),
                                0, false, scrollV != 0, false, false)
                        };
                        image = source;
                        notes.AppendLine($"{label} - single repeating rope texture with continuous V coordinates.");
                    }
                    else if (heatFade.Length > 0)
                    {
                        id = $"heat_normal_{layers.Count + 1:000}";
                        images.Add(id + ".png", sheet.Render(0, omitLookup: true));
                        files.Add(id + ".vtex", Vtex.FromPng($"{textureFolder}/{id}.png", linear: true));
                        sprite = sprite with { Texture = $"{textureFolder}/{id}.vtex", HeatRefraction = true };
                        image = source;
                        notes.AppendLine($"{label} - static heat normal with particle-age opacity.");
                    }
                    else
                    {
                        sheets.Add(id, sheet);
                        files.Add(id + ".mks", sheet.Manifest(id));
                        files.Add(id + ".vtex", Vtex.FromPng($"{textureFolder}/{id}.mks", linear: e.IsDistortion, atlas: sheet.FrameCount > 1));
                        sprite = sprite with { Texture = $"{textureFolder}/{id}.vtex", AnimatedSheet = animatedTexture,
                            SequenceCount = sheet.Sequences };
                        if (growth != null)
                        {
                            sprite = sprite with
                            {
                                BirthRadii = growth.Radii.Select(k => (k.Time, k.Scale * sprite.Radius)).ToArray(),
                                SequenceWindow = (timing.Delay, timing.Duration)
                            };
                            notes.AppendLine($"{label} - emitter-age radius with {sheet.Sequences} birth aspect samples.");
                        }
                        image = anchored && sheet.FrameCount == 1 ? sheet.Render(0) : source;
                        notes.AppendLine($"{id}.vtex · {sheet.Sequences} sequences × {sheet.FramesPerSequence} frames · {label}");
                    }
                }
                else
                {
                    image = ExportTexture.Frame(e) ?? source;
                    var glow = alphaInRgb && ExportTexture.WhiteMask(image);
                    // Overlapping stationary flashes can saturate a whole card in ADD.
                    // Preserve their authored opacity mask and let alpha compositing
                    // bound the contribution of repeated samples at the same point.
                    stackedGlow = glow && e.Primitive == ParticlePrimitive.CameraQuad &&
                        timing.Rate * life > 1 && spawn.PositionMin == spawn.PositionMax &&
                        spawn.RadiusMax == 0 && spawn.VelocityMin == Vector3.Zero && spawn.VelocityMax == Vector3.Zero &&
                        spawn.SpeedMin == 0 && spawn.SpeedMax == 0 && spawn.VelocityKeys.Count == 0;
                    if (stackedGlow)
                    {
                        alphaInRgb = false;
                        sprite = sprite with { Additive = false };
                        notes.AppendLine($"{label} · overlapping glow with source alpha mask");
                    }
                    else if (alphaInRgb) notes.AppendLine($"{label} · additive coverage encoded in RGB");
                    var id = Texture(source, e, alphaInRgb, image, glow);
                    if (!alphaInRgb) image = images[id + ".png"];
                    var path = $"{textureFolder}/{id}.vtex";
                    var baseLayer = Layer(path, m.BaseUv, life);
                    if (glow && m.BaseUv.Transform(0, life).IsIdentity && !baseLayer.AnimateU && !baseLayer.AnimateV && !baseLayer.AnimateRotation)
                        baseLayer = baseLayer with { Clamp = true };
                    sprite = sprite with { Texture = path, BaseLayer = baseLayer, AlphaInRgb = alphaInRgb && !glow,
                        AlphaRef = m.AlphaRef, AgeErosion = ageErosion, Softness = m.FeatherIn };
                    if (m.Mult?.Image is {} mask)
                    {
                        var mult = $"{textureFolder}/{Texture(mask)}.vtex";
                        sprite = sprite with { MultLayer = Layer(mult, m.MultUv, life) };
                        notes.AppendLine($"{label} · multiply {mult}");
                    }
                    notes.AppendLine($"{id}.vtex · {image.Width}×{image.Height} · {e.TexturePath ?? label}");
                }
            }
            if (image == null) notes.AppendLine($"{label} · stock glow ({(exportTextures ? "missing or invalid texture" : "texture export off")})");
            // Bake in source time. Sheets and curves already follow normalized age.
            sprite = BirthChannels(e, timing, sprite, scale);
            if (sprite.BirthOffsets.Any(k => !float.IsFinite(k.Time) || !float.IsFinite(k.Offset.LengthSquared())) ||
                sprite.BirthRadii.Any(k => !float.IsFinite(k.Time) || !float.IsFinite(k.Scale)))
                throw new InvalidDataException($"{label} has a non-finite birth curve.");
            if (sprite.Spawn.VelocityKeys.Count > 0) notes.AppendLine($"{label} - launch speed ranges sampled at emission.");
            if (sprite.VelocityStretch > 0) notes.AppendLine($"{label} - speed stretch multiplied by the lifetime length curve.");
            if (sprite.BirthColors.Count > 0) notes.AppendLine($"{label} - RGB and opacity sampled at emission before lifetime modulation.");
            if (sprite.BirthOffsets.Count > 0) notes.AppendLine($"{label} - emission-time XYZ offset relative to first key.");
            if (sprite.BirthRadii.Count > 0) notes.AppendLine($"{label} - emission-time radius.");
            if (sprite.MotionForces.Count > 0) notes.AppendLine($"{label} - normalized-age force curve, including eligible velocity slopes.");
            if (sprite.BirthRollKeys.Count > 0 || sprite.BirthSpinKeys.Count > 0)
                notes.AppendLine($"{label} - birth angle or spin evaluated on emitter time.");
            var output = sprite.Stretch(durationScale);
            // The preview samples the original lookup itself.
            if (heatFade.Length > 0) output = output with { AlphaKeys = heatFade };
            if (bakeRoll && image != null)
            {
                // Each sequence carries one fixed angle for its full life.
                output = output with { BirthRoll = null, RollDistribution = [] };
                if (bakeSweep)
                {
                    // Select one heading on the emitter clock. Only the width
                    // and height animation advances during that particle's life.
                    output = output with
                    {
                        BirthRollKeys = [], RotationDegrees = 0,
                        SequenceWindow = (timing.Delay * durationScale, BirthPhase(e) * durationScale)
                    };
                    notes.AppendLine($"{label} - {sprite.SequenceCount} ground headings selected by emission time.");
                }
                else notes.AppendLine($"{label} - {sprite.SequenceCount} angled sequences selected at birth.");
            }
            if (!e.IsDistortion && e.BlendMode == ParticleBlendMode.Subtract)
            {
                output = output with { DarkeningMask = image != null, Color = new(Vector3.Zero, sprite.Color.W), TintKeys = [] };
                if (image == null) sprite = sprite with { Color = output.Color, TintKeys = [] };
                notes.AppendLine($"{label} - black alpha blend with " +
                    (image == null ? "stock glow mask." : "unlit, fog-free darkening mask with full opacity at 80% coverage."));
            }
            if (mesh is { Oriented: true })
            {
                // Only the sprite is recentered. The preview draws the original mesh.
                var delta = mesh.Center * scale;
                output = output with { Spawn = output.Spawn with {
                    PositionMin = output.Spawn.PositionMin + delta, PositionMax = output.Spawn.PositionMax + delta } };
            }
            if (HasSystemRotation(e))
            {
                output = RotateSystem(output, e.SystemRotation);
                notes.AppendLine($"{label} - system rotation {e.SystemRotation} before forward alignment.");
            }
            if (verticalSign != 0 && image != null)
            {
                // The middle of the card is the actual emitter origin. Only
                // one half carries the ray, so radius equals the tip distance.
                var maxY = ParticleSheet.Envelope(e).Y;
                output = output with
                {
                    Ray = null, ScreenZAligned = true, Radius = uprightSpan * scale, RadiusMultipliers = [],
                    RadiusKeys = ray!.Keys.Select(k => (k.Time, (k.Size.Y * maxY + k.Size.Z) / (uprightSpan * scale))).ToArray()
                };
                notes.AppendLine($"{label} - vertical ray with native length curve, anchored at the moving origin, direction {verticalSign}.");
            }
            else if (uprightSpan > 0 && image != null)
            {
                var half = uprightSpan * scale * .5f;
                output = output with
                {
                    Ray = null, ScreenZAligned = true, Radius = half, RadiusKeys = [], RadiusMultipliers = [],
                    Spawn = output.Spawn with {
                        PositionMin = output.Spawn.PositionMin + Vector3.UnitZ * half,
                        PositionMax = output.Spawn.PositionMax + Vector3.UnitZ * half }
                };
                notes.AppendLine($"{label} - upright ray with animated width and length anchored at its moving base.");
            }
            if (movingLocal)
            {
                // At Source +X heading the Y-forward preview maps League XYZ to
                // -Y, +X, +Z. CP0 supplies the instantaneous heading at runtime.
                // The strip uses -Y behind the head, the waves use -Z. Both
                // frames are relative to CP0 even without a preview path.
                var localY = projectileCard == ProjectileCard.Strip ||
                    projectileCard == ProjectileCard.None && yForward;
                var basis = localY ? new Quaternion(-.5f, -.5f, -.5f, .5f)
                    : Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
                output = RotateSystem(output, basis);
                output = output with
                {
                    LocalPlacement = true, FollowRotation = e.FollowOrientation,
                    Spawn = output.Spawn with { WorldAxes = false },
                    Model = output.Model is {} attached ? attached with { AlignToHeading = true } : null
                };
                if (projectileCard != ProjectileCard.None)
                {
                    var strip = projectileCard == ProjectileCard.Strip;
                    output = output with
                    {
                        Normal = Vector3.UnitZ, RotationDegrees = 0, GroundHeading = true, InvertHeadingRoll = true,
                        FollowRotation = strip, FollowOrigin = strip, ScreenZAligned = false
                    };
                    notes.AppendLine(strip
                        ? $"{label} - strip offset and heading follow CP0 continuously."
                        : $"{label} - horizontal wave keeps the CP0 heading sampled at birth.");
                }
                else notes.AppendLine($"{label} - local {(localY ? "Y" : "Z")} follows the CP0 trail heading.");
            }
            if (alignForward)
            {
                output = AlignLocalForward(output, planar || native);
                if (planar && !animated && !origins.ContainsKey(system) &&
                    e == system.Emitters.FirstOrDefault(layer => !layer.Disabled && GroundQuad(layer)) &&
                    sheets.TryGetValue(Path.GetFileNameWithoutExtension(output.Texture), out var ground) &&
                    ground.ForwardStart(output) is {} start)
                {
                    origins.Add(system, start);
                    notes.AppendLine($"{label} - shared local origin at the ground line's near edge (X shift {-start:R}).");
                }
                notes.AppendLine($"{label} - world +X forward, +Z up. CP0 supplies position only.");
            }
            if (ballistic)
            {
                output = WithBallisticPlane(output, e, timing.Lifespan * durationScale);
                if (output.NormalKeys.Count != 0) notes.AppendLine($"{label} - trajectory normal and texture roll sampled along flight.");
            }
            // Resolve the shared origin after all layers, including ones that
            // precede the reference strip. Preview sprites are still Y-up.
            layers.Add((file, e.RenderPass, stackedGlow, timing.Stretch(durationScale), output, system, e, alignForward,
                (start, count) => PreviewEmitter(e, timing with { Burst = count }, Shift(sprite, Vector3.UnitY * start + fixedAnchors.GetValueOrDefault(file)), image, angles, birthSize, scale,
                    liveChildren.GetValueOrDefault(file), trailOrientation, projectileCard)));

            notes.AppendLine($"{file}  ←  {label} · {(native ? "3D model" : output.Orientation)} · {output.Spawn.Geometry} · velocity {output.Spawn.VelocityMin} to {output.Spawn.VelocityMax} · radial {output.Spawn.SpeedMin} to {output.Spawn.SpeedMax} · drag {output.Drag}");
        }, durationScale, exportTextures, exportModels);
        // Keep source indices in filenames. Equal passes use the original order.
        var firstPass = layers.Count == 0 ? 0 : layers.Min(l => l.Pass);
        var sortByPass = layers.Any(l => l.Pass != firstPass);
        // Keep tied layers together. Only strengthen an authored background
        // pass when it contains a darkening mask and has foreground siblings.
        var darkBackground = sortByPass && firstPass < 0 &&
            layers.Any(l => l.Pass == firstPass && l.Sprite.DarkeningMask);
        static Sprite Shift(Sprite sprite, Vector3 delta) => delta == Vector3.Zero ? sprite : sprite with
        {
            Spawn = sprite.Spawn with { PositionMin = sprite.Spawn.PositionMin + delta, PositionMax = sprite.Spawn.PositionMax + delta }
        };
        // A child VPCF may be shared. Only nest unambiguous, acyclic links,
        // so a shared layer never gets two conflicting event modes.
        var parents = new Dictionary<string, string>();
        var schedules = layers.ToDictionary(l => l.File, l => l.Timing);
        var birthOffsets = new Dictionary<string, float>();
        if (children)
        {
            foreach (var layer in layers.Where(l => !ReferenceEquals(l.Owner, root)))
            {
                var sources = layers.Where(l => l.Emitter.Children.Any(c => ReferenceEquals(c.System, layer.Owner))).ToArray();
                if (sources.Length == 1 && ReferenceEquals(sources[0].Owner, root) &&
                    sources[0].Emitter.Primitive != ParticlePrimitive.NonRenderable &&
                    CanFollowParent(sources[0].Emitter, sources[0].Timing, layer.Emitter, layer.Timing) &&
                    layer.Sprite.Spawn.Geometry == SpawnGeometry.Box && layer.Sprite.BirthRadii.Count == 0 &&
                    layer.Sprite.BirthOffsets.Count == 0 && layer.Sprite.SequenceWindow == null)
                {
                    var driver = sources[0];
                    var window = layer.Timing.Duration > 0 ? Math.Min(driver.Timing.Lifespan, layer.Timing.Duration) : driver.Timing.Lifespan;
                    parents.Add(layer.File, driver.File);
                    schedules[layer.File] = layer.Timing with { Delay = driver.Timing.Delay, Duration = window };
                    if (!liveChildren.TryGetValue(driver.File, out var systems))
                        liveChildren[driver.File] = systems = new(ReferenceEqualityComparer.Instance);
                    if (!systems.TryGetValue(layer.Owner, out var nested))
                        systems[layer.Owner] = nested = [];
                    nested.Add(layer.Preview(0, 0));
                    notes.AppendLine($"{layer.File} - continuous births along {driver.File} from {driver.Timing.Delay:R}s for {window:R}s.");
                    continue;
                }
                // Event receivers fire immediately. For a single synchronized burst
                // at CP0 we can instead start the child collection at parent birth.
                // This preserves its own delay and collection-age curves.
                if (sources.Length == 1 && ReferenceEquals(sources[0].Owner, root) &&
                    CanScheduleDelayedBirth(sources[0].Emitter, sources[0].Timing, layer.Emitter, layer.Timing) &&
                    sources[0].Sprite.Spawn is { Geometry: SpawnGeometry.Box } origin &&
                    origin.PositionMin == Vector3.Zero && origin.PositionMax == Vector3.Zero &&
                    (!sources[0].Local || origins.GetValueOrDefault(root) == 0))
                {
                    var trigger = sources[0].Timing;
                    birthOffsets[layer.File] = trigger.Delay;
                    schedules[layer.File] = layer.Timing with { Burst = trigger.Burst * layer.Timing.Burst };
                    notes.AppendLine($"{layer.File} - scheduled from {sources[0].File} at {trigger.Delay:R}s plus {layer.Timing.Delay:R}s child delay.");
                    continue;
                }
                if (sources.Length != 1 || !CanReceiveEvent(layer.Emitter, layer.Timing) ||
                    layer.Sprite.Spawn.Geometry != SpawnGeometry.Box || layer.Sprite.Ray != null ||
                    !CertainTrigger(sources[0].Emitter))
                {
                    notes.AppendLine($"{layer.File} - shared, probabilistic or unsupported child uses system timing.");
                    continue;
                }
                var source = sources[0];
                // A stationary invisible marker with one immediate birth has
                // an exact world offset. Preserve it even in a standalone child
                // VPCF, where there is no parent event to supply the position.
                if (ReferenceEquals(source.Owner, root) && !source.Emitter.EmitOnDeath &&
                    source.Timing is { Burst: 1, Rate: 0, Delay: 0, Restart: 0, Period: 0 } &&
                    source.Sprite.Color.W == 0 && source.Sprite.BirthColors.Count == 0 &&
                    source.Sprite.Spawn is { Geometry: SpawnGeometry.Box } marker &&
                    marker.PositionMin == marker.PositionMax && marker.PositionMin != Vector3.Zero &&
                    marker.VelocityMin == Vector3.Zero && marker.VelocityMax == Vector3.Zero &&
                    source.Sprite.Gravity == Vector3.Zero && source.Sprite.WorldGravity == Vector3.Zero &&
                    !source.Local && !layer.Local && !HasSystemRotation(layer.Emitter) &&
                    layer.Sprite.Spawn.PositionMin == Vector3.Zero && layer.Sprite.Spawn.PositionMax == Vector3.Zero &&
                    layer.Emitter.Children.Length == 0)
                {
                    fixedAnchors[layer.File] = marker.PositionMin;
                    notes.AppendLine($"{layer.File} - fixed birth position {marker.PositionMin} from {source.File}.");
                    continue;
                }
                var ancestor = source.File;
                while (parents.TryGetValue(ancestor, out var next)) ancestor = next;
                if (ancestor == layer.File) continue;
                parents.Add(layer.File, source.File);
                var eventType = source.Emitter.EmitOnDeath ? "PARTICLE_EVENT_TYPE_MASK_KILLED" : "PARTICLE_EVENT_TYPE_MASK_SPAWNED";
                var timing = schedules[source.File];
                // The export preview is flat, so it also needs the start time
                // of live birth events. Only root links use this offset in KV3.
                if (!source.Emitter.EmitOnDeath && timing is { Burst: > 0, Rate: 0, Restart: 0 })
                    birthOffsets[layer.File] = birthOffsets.GetValueOrDefault(source.File) + timing.Delay;
                var budget = Math.Clamp((double)timing.Burst * timing.ParentCapacity +
                    Math.Ceiling(timing.Rate * layer.Timing.MaxLifespan), 1, 65535);
                schedules[layer.File] = layer.Timing with { ParentEvent = eventType, ParentCapacity = (int)budget };
                notes.AppendLine($"{layer.File} - {eventType} from {source.File} at parent position.");
            }
        }
        if (!layers.Any(l => l.Sprite.Ribbon)) trailMotion = null;
        foreach (var layer in layers)
        {
            var background = darkBackground && layer.Pass == firstPass;
            var start = layer.Local ? origins.GetValueOrDefault(layer.Owner) : 0;
            var placed = Shift(layer.Sprite, fixedAnchors.GetValueOrDefault(layer.File) - Vector3.UnitX * start);
            if (fixedAnchors.ContainsKey(layer.File))
                placed = placed with { LocalPlacement = false, Spawn = placed.Spawn with { WorldAxes = true } };
            var schedule = schedules[layer.File] with
            {
                Children = layers.Where(l => parents.GetValueOrDefault(l.File) == layer.File)
                    .OrderBy(l => l.Pass).Select(l => $"{particleFolder}/{l.File}").ToArray()
            };
            if (layer.Emitter.Primitive == ParticlePrimitive.NonRenderable)
                placed = placed with { Hidden = true };
            else if (parents.ContainsKey(layer.File) && schedule.Rate > 0)
                placed = placed with { Spawn = placed.Spawn with { FromLiveParent = true } };
            else
            {
                var previewCount = schedule.ParentEvent != null && birthOffsets.ContainsKey(layer.File)
                    ? (int)Math.Min(65535, (long)schedule.Burst * schedule.ParentCapacity) : schedule.Burst;
                var emitter = layer.Preview(start, previewCount);
                emitter.StartDelay += birthOffsets.GetValueOrDefault(layer.File) / durationScale;
                preview.Add(emitter);
            }
            // Apply the one-time delay to the parent link so restarts don't
            // repeat it or restart before the first burst has even fired.
            if (schedule.Restart > 0 && schedule.Delay > 0)
                schedule = schedule with
                {
                    LifetimeSeconds = schedule.LifetimeSeconds.Select(k => (k.Time - schedule.Delay, k.Scale)).ToArray(),
                    Delay = 0
                };
            // Keep the parent's pass order, but give co-located flashes the same
            // renderer settings as a standalone export. They share one depth.
            var overrideSort = sortByPass && (!layer.StackedGlow || background);
            if (placed.Ribbon)
            {
                // Apply after local heading and system rotations. World Z must
                // stay fixed even when the parent turns with CP0.
                if (trailOrientation != TrailOrientation.Original)
                {
                    placed = placed with
                    {
                        Normal = trailOrientation == TrailOrientation.WorldAligned ? Vector3.UnitZ : null,
                        VelocityNormal = false, NormalKeys = []
                    };
                    notes.AppendLine($"{layer.File} - trail orientation: {trailOrientation}");
                }
                if (placed.NarrowTrailTurns)
                    notes.AppendLine(placed.Spawn.FromLiveParent
                        ? $"{layer.File} - turn narrowing skipped for particle-driven rope."
                        : $"{layer.File} - CP0 turn narrowing at birth, up to 35% (internal CP3 and CP6-8).");
                if (placed.Spawn.FromLiveParent)
                    notes.AppendLine($"{layer.File} - particle-driven rope uses world-size tiling and lifetime instead of CP0 travel.");
                else
                {
                    if (trailMotion != null && schedule.Rate > 0)
                        placed = placed with { RibbonTravelSpeed = trailMotion.TravelSpeed(scale, durationScale) };
                    if (placed.RibbonWake && placed.RibbonRepeat > 0)
                        notes.AppendLine(placed.RibbonTravelSpeed > 0
                            ? $"{layer.File} - world-distance tiling with wake scroll based on {placed.RibbonTravelSpeed:G6} Source units/s."
                            : $"{layer.File} - world-distance tiling. Wake phase may slide with external CP0 movement.");
                    if (placed.RibbonCutoff > 0 && placed.RibbonSmoothing != 2)
                        notes.AppendLine($"{layer.File} - tail cutoff approximated by CP0 travel since birth (internal CP3/4).");
                    if (placed.RibbonCutoff > 0 && placed.RibbonSmoothing == 2)
                        notes.AppendLine($"{layer.File} - mode 2 head cutoff unavailable. Lifetime limits the rope.");
                }
            }
            if (trailMotion != null && placed.Ribbon && ReferenceEquals(layer.Owner, root) &&
                schedule is { Rate: > 0, Period: 0, Restart: 0 } && layer.Emitter.ActiveDuration <= 0)
                schedule = schedule with { Duration = 0 };
            files.Add(layer.File, schedule.ToVpcf(placed, overrideSort ? layer.Pass : null, background));
            if (background) notes.AppendLine($"{layer.File} - background pass {firstPass}, minimum depth sort bias +20.");
        }
        var links = layers.Where(l => !parents.ContainsKey(l.File)).OrderBy(l => l.Pass).Select(l =>
        {
            var offset = birthOffsets.GetValueOrDefault(l.File) + (l.Timing.Restart > 0 ? l.Timing.Delay : 0);
            var delay = offset > 0 ? FormattableString.Invariant($" m_flDelay = {offset:R}") : "";
            return $"        {{ m_ChildRef = resource:\"{particleFolder}/{l.File}\"{delay} }}";
        }).ToArray();
        if (sortByPass)
            notes.AppendLine("Render passes, back to front: " + string.Join(", ", layers.OrderBy(l => l.Pass)
                .Select(l => $"{l.Pass} ({l.File})")));
        var motion = trailMotion == null ? "" : trailMotion.Operators(scale, durationScale) + "\n    ";
        var step = trailMotion == null ? "" : Emission.RibbonStep(layers.Where(l => l.Sprite.Ribbon).Max(l => l.Timing.Rate));
        if (trailMotion != null)
            notes.AppendLine($"Trail preview in main.vpcf uses CP5 to move CP0 around the origin. {(trailMotion.Square ? "Square half-width" : "Circle radius")} {trailMotion.Radius * scale:G6} Source units at {trailMotion.DegreesPerSecond / durationScale:G6} degrees/s. Continuous root ribbons remain active.");
        var rootText = $$"""
            {{Emission.Header}}
            {
                _class = "CParticleSystemDefinition"
                m_nBehaviorVersion = 12{{step}}
                {{motion}}m_Children = [
            {{string.Join(",\n", links)}}
                ]
            }
            """;
        var staticRopes = sheets.Keys.Count(id => !files.ContainsKey(id + ".mks"));
        var package = new Dictionary<string,string>
        {
            ["report.txt"] = $"{root.Name}\n{layers.Count} layers · scale {scale} · duration ×{durationScale} · children {children}\n" +
                $"Open {particleFolder}/main.vpcf.\n" +
                (images.Count + sheets.Count + modelAtlases.Count == 0 ? "" : $"Texture sources in {textureFolder}/\n") +
                (modelAtlases.Count == 0 ? "" : $"{modelAtlases.Count} animated model atlases in {textureFolder}/\n") +
                $"{images.Count + staticRopes} static textures and {sheets.Count - staticRopes} sprite sheets. Stationary rays sample full-sphere and vertical fan directions at birth and approximate animated base offset from the shortest and longest trail lengths. Sprite radius and opacity follow particle age. Velocity streaks animate RGB and height and approximate local X spin as roll. Bound camera sprites follow CP0 and animate RGB. Camera sprites support birth roll and spin. RGB follows normalized particle age. Unsupported orientation axes may be sampled at midlife. " +
                "Drag is sampled at emitter start. Independent moving axes use per-axis forces where scratch velocity is available. " +
                "Spawn and velocity ranges are uniform approximations. Quad aspect changes use texture sheets. CP0 supplies binding and CP1 supplies beam targets. Bone attachment is omitted. " +
                "Supported child bursts use parent events. Continuous trails sample a live parent. See layer notes for timing fallbacks.\n\n" +
                notes + "\n" + analysis
        };
        if (layers.Count > 0) package.Add("main.vpcf", rootText);
        foreach (var file in files) package.Add(file.Key, file.Value);
        return new(destination, particleFolder, textureFolder, package, images, sheets, modelAtlases, new ParticleSystemDefinition(root.Name, root.PathHash, preview))
            { DurationScale = durationScale };
    }

    private static SpriteTexture Layer(string path, ParticleUv uv, float lifetime)
    {
        var scroll = uv.Scroll.Evaluate(0, Vector2.Lerp);
        var spin = uv.Spin.Evaluate(0, float.Lerp);
        return new(path, uv.Scale.Constant, uv.Offset.Evaluate(0, Vector2.Lerp) + scroll * lifetime,
            uv.Rotation.Constant + spin * lifetime, scroll.X != 0, scroll.Y != 0, spin != 0, uv.Address == 2);
    }

    internal static (float Base, float Min, float Max, float Drift)? RadialRayBirth(
        ParticleEmitterDefinition e, Emission timing, SpawnDistribution spawn)
    {
        // Only a trail without translational launch needs no movement operator.
        // A changing gap or a reversed length requires independent endpoints.
        if (e.Primitive != ParticlePrimitive.Ray || e.UniformScale ||
            spawn.VelocityMin != Vector3.Zero || spawn.VelocityMax != Vector3.Zero ||
            spawn.SpeedMin != 0 || spawn.SpeedMax != 0) return null;
        var size = e.BirthScale.Evaluate(0, Vector3.Lerp);
        if (size.Y <= 0 || size.Z != 0 || e.Scale.Evaluate(0, Vector3.Lerp).Y < 0 ||
            e.Scale.Keys.Any(k => k.Value.Y < 0)) return null;
        var table = e.BirthScale.Probabilities.ElementAtOrDefault(1);
        if (table is not { Keys.Count: 2 }) return null;
        var a = size.Y * table.Evaluate(0, float.Lerp);
        var b = size.Y * table.Evaluate(1, float.Lerp);
        var min = Math.Min(a, b);
        var max = Math.Max(a, b);
        if (min <= 0 || max <= min || !float.IsFinite(max)) return null;

        // Conservatively bound travel over the longest lifetime in League
        // units. Both duration stretching and world scaling preserve this ratio.
        var acceleration = (e.BirthAcceleration.Constant + e.Acceleration.Constant).Length()
            + e.WorldAcceleration.Constant.Length();
        var drift = .5f * acceleration * timing.MaxLifespan * timing.MaxLifespan;
        return drift <= .01f * min ? (size.Y, min, max, drift) : null;
    }

    private static (float Time, float Scale)[] WidthMultipliers(ParticleCurve<float>? table, bool ray)
    {
        if (table == null) return [];
        var times = table.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
            .Append(0f).Append(1f).Distinct().Order().ToArray();
        var points = new List<(float Time, float Scale)>();
        float previous = 0;
        foreach (var time in times)
        {
            var value = table.Evaluate(time, float.Lerp);
            // A negative League width reverses the UVs. Source radii use the
            // magnitude, which passes through zero between opposite signs.
            if (ray && previous * value < 0)
            {
                var crossing = float.Lerp(points[^1].Time, time, previous / (previous - value));
                if (crossing > points[^1].Time && crossing < time) points.Add((crossing, 0));
            }
            points.Add((time, Math.Abs(value)));
            previous = value;
        }
        if (points.All(k => k.Scale == 1)) return [];
        return points.ToArray();
    }

    internal static bool UprightFan(ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.ArbitraryQuad || e.GroundPlane || e.DirectionOriented || e.UniformScale ||
            e.BirthRotation.Constant is not { X: 0, Z: 90 }) return false;
        var yaw = SpinRange(e.BirthRotation, 1);
        return yaw.Max - yaw.Min >= 359.99f;
    }

    internal static bool RotatedDebrisBurst(ParticleEmitterDefinition e, Emission? timing) =>
        timing is { Burst: > 1, Rate: 0 } && DirectedShell(e);

    internal static bool AnchoredDebris(ParticleEmitterDefinition e, Emission? timing) =>
        RotatedDebrisBurst(e, timing) && OutwardDebris(e) && e.Velocity.Constant == Vector3.Zero &&
        e.BirthAcceleration.Constant == Vector3.Zero && e.Acceleration.Constant == Vector3.Zero &&
        e.WorldAcceleration.Constant == Vector3.Zero;

    internal static bool OutwardDebris(ParticleEmitterDefinition e) =>
        e.BirthRotation.Constant == new Vector3(90, 0, 90) && DirectedShell(e);

    internal static bool DirectedShell(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.ArbitraryQuad && e.DirectionOriented && e.UniformScale && SpawnConversion.VerticalShell(e);

    private static Sprite AlignLocalForward(Sprite sprite, bool bakedHeading)
    {
        static Vector3 Turn(Vector3 v) => new(v.Y == 0 ? 0 : -v.Y, v.X, v.Z);
        static float Snap(float v) => Math.Abs(v) < 1e-6f ? 0 : v;
        var s = sprite.Spawn;
        var p = Turn(s.PositionMin);
        var q = Turn(s.PositionMax);
        var v = Turn(s.VelocityMin);
        var w = Turn(s.VelocityMax);
        var angles = sprite.Ray?.Angles;
        if (angles != null)
            angles = angles with { Yaw = angles.Yaw.Select(k => (k.Time, k.Scale + 90)).ToArray() };
        // The negated axis reverses interval endpoints. Leave world gravity,
        // camera-facing roll and the original League preview in their own frames.
        return sprite with
        {
            // The heading is already baked into the bounds, normals and sheet.
            // Retain translation/release, without inheriting CP0 pitch or yaw.
            LocalPlacement = false, GroundHeading = false, FollowRotation = false,
            Spawn = s with
            {
                WorldAxes = true,
                PositionMin = Vector3.Min(p, q), PositionMax = Vector3.Max(p, q),
                VelocityMin = Vector3.Min(v, w), VelocityMax = Vector3.Max(v, w),
                VelocityKeys = s.VelocityKeys.Select(k => k with
                {
                    Min = Vector3.Min(Turn(k.Min), Turn(k.Max)), Max = Vector3.Max(Turn(k.Min), Turn(k.Max))
                }).ToArray(),
                RingAngles = s.RingAngles is {} ring
                    ? (ring.Min + Vector3.UnitZ * 90, ring.Max + Vector3.UnitZ * 90) : null
            },
            BirthOffsets = sprite.BirthOffsets.Select(k => (k.Time, Turn(k.Offset))).ToArray(),
            Gravity = Turn(sprite.Gravity),
            MotionForces = sprite.MotionForces.Select(k => (k.Time, Turn(k.Local), k.World)).ToArray(),
            RandomAcceleration = TurnChannels(sprite.RandomAcceleration, true),
            DragFactors = TurnChannels(sprite.DragFactors, false),
            Drag = Vector3.Abs(Turn(sprite.Drag)),
            Normal = sprite.Normal is {} n ? Turn(new(Snap(n.X), Snap(n.Y), Snap(n.Z))) : null,
            RotationDegrees = !bakedHeading && sprite.Normal == Vector3.UnitZ
                ? sprite.RotationDegrees + 90 : sprite.RotationDegrees,
            Ray = sprite.Ray is {} ray ? ray with { Axis = Turn(ray.Axis), Angles = angles } : null
        };
    }

    internal static (float Start, float End)? ReleaseWindow(ParticleEmitterDefinition e)
    {
        var keys = e.BindWeight.Keys;
        if (keys.Count < 2 || keys[0].Value != 1 ||
            e.BindWeight.Probabilities.Count != 0) return null;
        int i = 1;
        while (i < keys.Count && keys[i].Value == 1) i++;
        if (i == keys.Count || keys[i].Time <= keys[i-1].Time || keys.Skip(i).Any(k => k.Value != 0)) return null;
        return (keys[i-1].Time, keys[i].Time);
    }

    internal static bool FollowsOrigin(ParticleEmitterDefinition e) =>
        e.BindWeight.Probabilities.Count == 0 &&
        (ReleaseWindow(e) != null || e.BindWeight.Evaluate(0, float.Lerp) is > 0 and <= 1 &&
            e.BindWeight.Keys.All(k => k.Value == e.BindWeight.Keys[0].Value));

    internal static float? ContainedDrag(ParticleEmitterDefinition e, SpawnDistribution spawn, Emission timing, float scale)
    {
        if (e.DragField is not {} field || spawn.Geometry != SpawnGeometry.Cone ||
            e.Acceleration.Keys.Count + e.WorldAcceleration.Keys.Count + e.BirthAcceleration.Keys.Count > 0) return null;
        // Bound the entire flight without damping. Outside this bound an
        // unconditional drag coefficient would incorrectly slow escaping particles.
        var t = timing.MaxLifespan;
        var reach = (spawn.RadiusMax + spawn.SpeedMax * t) / scale + .5f * t * t *
            (e.Acceleration.Constant.Length() + e.WorldAcceleration.Constant.Length() + e.BirthAcceleration.Constant.Length());
        return field.Center.Length() + reach <= field.Radius ? field.Strength : null;
    }

    internal static bool HasBirthHeight(ParticleEmitterDefinition e) =>
        e.EmitRotations.Length == 0 && e.Shape == ParticleSpawnShape.Point && e.EmitOffset.Keys.Count > 1 &&
        e.EmitOffset.Keys.All(k => k.Value.X == e.EmitOffset.Keys[0].Value.X && k.Value.Z == e.EmitOffset.Keys[0].Value.Z) &&
        (e.EmitOffset.Probabilities.ElementAtOrDefault(1) is not {} p ||
            (p.Keys.Count == 0 ? p.Constant == 1 : p.Keys.All(k => k.Value == 1)));

    // With pitch +/-90 the projected heading is yaw minus/plus local Z roll.
    // Leave multi-axis tumbling and velocity-directed geometry on their own paths.
    internal static bool HasGroundSpin(ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.ArbitraryQuad || e.DirectionOriented || e.GroundPlane ||
            e.Mesh != null || e.Scb != null || UprightFan(e) || Math.Abs(FixedBirthAngles(e).X) != 90 ||
            e.BirthRotation.Keys.Count != 0 || e.Rotation.Keys.Count != 0 || e.Rotation.Constant != Vector3.Zero ||
            e.BirthRotation.Probabilities.Where((_, i) => i != 1).Any(p => p.Keys.Count > 0)) return false;
        var spin = e.BirthRotationVelocity;
        var start = spin.Evaluate(0, Vector3.Lerp);
        var yaw = SpinRange(e.BirthRotation, 1);
        return start.X == 0 && (start.Y == 0 || start.Z == 0) &&
            (start != Vector3.Zero || yaw.Min != yaw.Max) &&
            spin.Keys.All(k => k.Value.X == 0 && (start.Y != 0 ? k.Value.Z == 0 : k.Value.Y == 0));
    }

    // On a fixed XY card the Z channel is roll about the plane normal.
    // Pitched ground cards have their own yaw convention and baked heading.
    internal static bool BakeGroundSweep(ParticleEmitterDefinition e, Emission? timing) =>
        e.Texture != null && KeyedGroundRoll(e) && ContinuousBirths(timing) &&
        BirthPhase(e) > 0 && !e.RandomStartFrame && e.Material.Lookup == null &&
        e.BirthScale.Keys.Count == 0 && e.BirthScale.Probabilities.Count == 0 && !e.IsDistortion;

    internal static bool KeyedGroundRoll(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.ArbitraryQuad && !e.DirectionOriented && !e.GroundPlane && Card(e) &&
        Math.Abs(FixedBirthAngles(e).X) == 90 && VariesOverLife(e.BirthRotation) &&
        e.BirthRotation.Keys.All(k => k.Value.X == FixedBirthAngles(e).X) &&
        e.BirthRotation.Probabilities.Count == 0 && e.Rotation.Keys.Count == 0 && e.Rotation.Constant == Vector3.Zero &&
        e.BirthRotationVelocity.Constant == Vector3.Zero && e.BirthRotationVelocity.Keys.Count == 0;

    internal static bool HasPlanarRoll(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.ArbitraryQuad && !e.DirectionOriented && !e.GroundPlane &&
        !UprightFan(e) && e.Mesh == null && e.Scb == null &&
        Math.Abs(e.BirthRotation.Constant.X % 180) != 90 &&
        e.BirthRotationVelocity.Constant is { X: 0, Y: 0 } &&
        e.Rotation.Keys.All(k => k.Value.X == 0 && k.Value.Y == 0) &&
        e.BirthRotation.Keys.All(k => k.Value.X == e.BirthRotation.Constant.X && k.Value.Y == e.BirthRotation.Constant.Y) &&
        e.BirthRotationVelocity.Keys.All(k => k.Value.X == 0 && k.Value.Y == 0) &&
        (VariesOverLife(e.BirthRotation) || VariesOverLife(e.BirthRotationVelocity) ||
         e.BirthRotationVelocity.Constant.Z != 0 || e.BirthRotation.Probabilities.ElementAtOrDefault(2)?.Keys.Count > 1 ||
            e.Rotation.Keys.Any(k => k.Value.Z != 0));

    internal static bool HasBillboardRoll(ParticleEmitterDefinition e) =>
        !e.GroundPlane && !e.DirectionOriented && e.Mesh == null && e.Scb == null &&
        e.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad &&
        (VariesOverLife(e.BirthRotation) || VariesOverLife(e.BirthRotationVelocity) ||
         e.BirthRotation.Probabilities.FirstOrDefault() is { Keys.Count: > 1 } || e.BirthRotationVelocity.Constant.X != 0 || e.Rotation.Keys.Count > 1);

    internal static bool SpeedStreak(ParticleEmitterDefinition e) =>
        e.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad &&
        e.DirectionOriented && !e.GroundPlane && !e.UniformScale &&
        e.DirectionVelocityScale > 0 && float.IsFinite(e.DirectionVelocityScale);

    // An empty probability table still multiplies its channel by its constant.
    // Leave varying distributions for the dedicated roll and ray samplers.
    internal static Vector3 FixedBirthAngles(ParticleEmitterDefinition e)
    {
        var angles = e.BirthRotation.Evaluate(0, Vector3.Lerp);
        for (int i = 0; i < Math.Min(3, e.BirthRotation.Probabilities.Count); i++)
        {
            var p = e.BirthRotation.Probabilities[i];
            if (p.Keys.Count == 0) angles[i] *= p.Constant;
        }
        return angles;
    }

    // A directed XY quad with two quarter turns puts its X axis along
    // motion. For a straight +Z launch the direction basis is fixed.
    internal static bool ForwardGroundCard(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.ArbitraryQuad && e.DirectionOriented && !e.GroundPlane &&
        FixedBirthAngles(e) == new Vector3(90, 90, 0) && e.Shape == ParticleSpawnShape.Point &&
        e.EmitRotations.Length == 0 && e.BirthVelocity.Constant is { X: 0, Y: 0, Z: > 0 } &&
        e.BirthVelocity.Keys.Count == 0 && SpinRange(e.BirthVelocity, 2).Min > 0 &&
        e.Velocity.Constant == Vector3.Zero && e.Velocity.Keys.Count == 0 &&
        e.Acceleration.Constant == Vector3.Zero && e.BirthAcceleration.Constant == Vector3.Zero &&
        e.WorldAcceleration.Constant == Vector3.Zero;

    // At pitch +90 the projected heading is yaw minus roll. A directed
    // forward card instead maps texture up (+X) onto League +Z.
    internal static float GroundYaw(ParticleEmitterDefinition e)
    {
        var angles = FixedBirthAngles(e);
        return e.DirectionOriented ? -90 : angles.Y - angles.Z;
    }

    // For near-horizontal distortion cards, project the small pitch change
    // into the age frames while keeping the refraction plane on the ground.
    internal static bool ProjectGroundPitch(ParticleEmitterDefinition e) =>
        e.CanDistort && e.BirthRotationVelocity.Constant is { X: not 0, Y: 0, Z: 0 } velocity &&
        e.BirthRotationVelocity.Keys.Count == 0 && e.BirthRotationVelocity.Probabilities.Count == 0 &&
        FixedBirthAngles(e).Z == 0 && e.ParticleLifetime.Constant > 0 &&
        Math.Abs(velocity.X * e.ParticleLifetime.Constant) <= 1;

    internal static bool GroundQuad(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.ArbitraryQuad && !e.GroundPlane && (!e.DirectionOriented || ForwardGroundCard(e)) &&
        FixedBirthAngles(e).X == 90 && e.BirthRotation.Keys.Count == 0 &&
        e.BirthRotation.Probabilities.All(t => t.Keys.Count == 0) &&
        e.Rotation.Constant == Vector3.Zero && e.Rotation.Keys.Count == 0 &&
        (e.BirthRotationVelocity.Constant == Vector3.Zero || ProjectGroundPitch(e));

    internal static bool VelocityPlane(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.ArbitraryQuad && e.DirectionOriented && !e.GroundPlane &&
        Card(e) && !DirectedShell(e) && !SpawnConversion.RadialGroundCard(e) && StraightFrame(e) == null &&
        e.BirthVelocity.Constant.LengthSquared() > 1e-8f && FixedBirthAngles(e) is { X: 0, Y: 0 } &&
        e.BirthRotation.Probabilities.All(p => p.Keys.Count == 0) && e.BirthRotation.Keys.Count == 0 &&
        e.BirthRotationVelocity.Constant == Vector3.Zero && e.BirthRotationVelocity.Keys.Count == 0 &&
        e.Rotation.Constant == Vector3.Zero && e.Rotation.Keys.Count == 0;

    internal static int RayMirrorCount(ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.Ray || e.Texture == null || e.RandomStartFrame ||
            e.Material.Lookup != null || e.BirthScale.Probabilities.FirstOrDefault() is not {} width ||
            !width.Keys.Any(k => k.Value < 0)) return 0;
        if (width.Keys.All(k => k.Value <= 0)) return 1;
        // Stratify the probability axis, including the sign crossing inside a segment.
        return 16;
    }

    internal static bool HasAspectSheet(ParticleEmitterDefinition e)
    {
        if (e.Texture == null || e.Mesh != null || SpeedStreak(e) || LongDirectionalCard(e) || OutwardFlecks(e) || e.Primitive is ParticlePrimitive.Ray or ParticlePrimitive.Beam or ParticlePrimitive.Trail) return false;
        if (!e.UniformScale && e.DirectionOriented && Card(e) && !e.IsDistortion && !e.OutwardDebris &&
            e.BirthScale.Evaluate(0, Vector3.Lerp) is { X: not 0, Y: not 0 } &&
            (VelocityPlane(e) || e.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad &&
                e.DirectionVelocityScale == 0 && !IsStreak(e, SpawnConversion.Convert(e, 1))) &&
            (Math.Abs(e.BirthScale.Constant.X) != Math.Abs(e.BirthScale.Constant.Y) ||
             e.Scale.Keys.Any(k => k.Value.X != k.Value.Y) || e.Scale.Constant.X != e.Scale.Constant.Y)) return true;
        if (GroundQuad(e) || SpawnConversion.RadialGroundCard(e) || StraightFrame(e) != null && !e.UniformScale) return true;
        if (!e.UniformScale && !e.DirectionOriented && !e.IsDistortion &&
            ParticleAudit.SourceType(e) is "CameraQuad" or "CameraUnitQuad" or "ArbitraryQuad" or "PlanarProjection" &&
            (e.BirthScale.Constant.X != e.BirthScale.Constant.Y || e.Scale.Constant.X != e.Scale.Constant.Y ||
             e.Scale.Keys.Any(k => k.Value.X != k.Value.Y)) &&
            e.BirthScale.Evaluate(0, Vector3.Lerp).Y != 0) return true;
        // Velocity-aligned cards with proportional growth keep their authored
        // aspect. Their long axis follows motion in the sprite renderer.
        if (e.Primitive == ParticlePrimitive.CameraQuad && e.DirectionOriented && !e.UniformScale &&
            e.DirectionVelocityScale == 0 && e.BirthScale.Constant.Y > Math.Abs(e.BirthScale.Constant.X) &&
            e.Scale.Keys.Count > 1 && e.Scale.Keys.All(k => k.Value.X == k.Value.Y)) return true;
        if (!e.UniformScale && HasBillboardRoll(e) && e.BirthScale.Probabilities.Take(2).Count(t => t.Keys.Count > 1) == 2 &&
            e.BirthRotationVelocity.Constant.X != 0) return true;
        if (e.UniformScale || !(FollowsOrigin(e) || UprightFan(e)) ||
            !e.Scale.Keys.Any(k => k.Value.X != k.Value.Y)) return false;
        if (!e.DirectionOriented) return true;

        // Screen velocity rotates a flash after its two dimensions are sampled.
        // Keep velocity-stretched and constant-width trails on their own path.
        return e.Primitive == ParticlePrimitive.CameraQuad && e.DirectionVelocityScale == 0 &&
            e.Scale.Keys.Any(k => k.Value.X != e.Scale.Keys[0].Value.X);
    }

    internal static (float Min, float Max) SpinRange(ParticleCurve<Vector3> spin, int axis = 0)
    {
        var speed = spin.Evaluate(0, Vector3.Lerp)[axis];
        if (spin.Probabilities.ElementAtOrDefault(axis) is not {} table) return (speed, speed);
        var values = table.Keys.Select(k => k.Value * speed).DefaultIfEmpty(table.Constant * speed).ToArray();
        return (values.Min(), values.Max());
    }

    // A fixed vertical ray can move independently of its width and length.
    // Keep the base in world space, with the full profile in the age frames.
    internal static int TaperedRayDirection(ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.Ray || e.Texture == null || e.UniformScale || e.DirectionOriented ||
            HasSystemRotation(e) || e.BirthRotation.Keys.Count != 0 || e.BirthRotationVelocity.Constant != Vector3.Zero ||
            e.BirthRotationVelocity.Keys.Count != 0 || e.Rotation.Constant != Vector3.Zero || e.Rotation.Keys.Count != 0 ||
            e.BirthScale.Keys.Count != 0 || e.BirthScale.Constant.Z <= 0 || e.Scale.Keys.Count < 2 ||
            !e.Scale.Keys.Any(k => k.Value.Y != e.Scale.Keys[0].Value.Y)) return 0;
        // Random yaw has no effect on an axis pointing straight up or down.
        var pitch = SpinRange(e.BirthRotation, 0);
        if (pitch.Min != pitch.Max || Math.Abs(pitch.Min) != 90) return 0;
        var envelope = ParticleSheet.Envelope(e);
        if (SpinRange(e.BirthScale, 1).Min <= 0 || e.BirthScale.Probabilities.ElementAtOrDefault(2) is {} gap &&
            (gap.Keys.Count == 0 ? gap.Constant != 1 : gap.Keys.Any(k => k.Value != 1))) return 0;
        foreach (var k in e.Scale.Keys)
        {
            var size = e.BirthScale.Constant * k.Value;
            if (size.Y < 0 || size.Z < 0 || Math.Abs(size.X) * envelope.X > 2 * size.Y * envelope.Y) return 0;
        }
        return e.Scale.Keys.Any(k => k.Value.Y > 0) ? -Math.Sign(pitch.Min) : 0;
    }

    internal static bool AnimatedUprightRay(ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.Ray || e.UniformScale || e.Texture == null ||
            e.DirectionOriented || e.BirthRotation.Keys.Count != 0 ||
            e.BirthRotation.Probabilities.Count != 0 || e.BirthRotationVelocity.Constant != Vector3.Zero ||
            e.BirthRotationVelocity.Keys.Count != 0 || e.Rotation.Keys.Count != 0 || e.Rotation.Constant != Vector3.Zero ||
            e.BirthScale.Probabilities.Skip(1).Any(p => p.Keys.Count == 0 ? p.Constant != 1 : p.Keys.Any(k => k.Value != 1)) ||
            e.BirthScale.Keys.Count != 0 || e.Scale.Keys.Count < 2 ||
            !e.Scale.Keys.Any(k => k.Value.X != e.Scale.Keys[0].Value.X)) return false;
        var r = FixedBirthAngles(e) * (MathF.PI / 180);
        var axis = Vector3.Transform(Vector3.UnitZ, e.SystemRotation * Quaternion.CreateFromYawPitchRoll(r.Y, r.X, r.Z));
        var rising = e.BirthVelocity.Constant.Y > 0 && e.BirthVelocity.Constant.X == 0 &&
            e.BirthVelocity.Constant.Z == 0 && e.EmitRotations.Length == 0;
        return (HasSystemRotation(e) || rising) && axis.Y > .99999f &&
            e.Scale.Keys.Any(k => e.BirthScale.Constant.Y * k.Value.Y > 0) &&
            e.Scale.Keys.All(k => e.BirthScale.Constant.Y * k.Value.Y >= 0 && e.BirthScale.Constant.Z * k.Value.Z >= 0);
    }

    // Narrow velocity-facing cards can have an explicit length instead of
    // a speed multiplier. Preserve their separate width and height curves.
    internal static bool LongDirectionalCard(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.CameraQuad && e.DirectionOriented && !e.GroundPlane && !e.UniformScale &&
        e.DirectionVelocityScale == 0 && e.Shape == ParticleSpawnShape.Point &&
        e.BirthVelocity.Constant != Vector3.Zero && e.BirthScale.Constant.X != 0 &&
        e.BirthScale.Constant.Y >= 4 * Math.Abs(e.BirthScale.Constant.X) &&
        e.Scale.Keys.Any(k => k.Value.X != e.Scale.Keys[0].Value.X) &&
        (e.Scale.Keys.Any(k => k.Value.Y != e.Scale.Keys[0].Value.Y) ||
         // A taper can shrink only across the streak. Keep its full length
         // on the velocity axis, including independent birth-size draws.
         e.Scale.Keys[0].Value.Y > 0 && e.Scale.Keys[^1].Value.X == 0);

    // Use the actual velocity for point bursts which widen as they shorten.
    // A screen-aligned card can retain its vertical texture axis in the editor.
    internal static bool OutwardFlecks(ParticleEmitterDefinition e) =>
        e.Primitive == ParticlePrimitive.CameraQuad && e.DirectionOriented && !e.UniformScale && !e.GroundPlane &&
        e.Shape == ParticleSpawnShape.Point && e.EmitRotations.Length == 0 &&
        e.EmitOffset.Constant == Vector3.Zero && e.EmitOffset.Keys.Count == 0 &&
        e.BirthVelocity.Probabilities.Count == 3 && Enumerable.Range(0, 3).All(i =>
            SpinRange(e.BirthVelocity, i) is { Min: < 0, Max: > 0 }) &&
        e.Scale.Keys.Count >= 2 && e.Scale.Keys[0].Value.X < e.Scale.Keys[^1].Value.X &&
        e.Scale.Keys[0].Value.Y > e.Scale.Keys[^1].Value.Y;

    internal static bool IsStreak(ParticleEmitterDefinition e, SpawnDistribution spawn)
    {
        if (!e.DirectionOriented || e.GroundPlane || e.UniformScale ||
            (spawn.SpeedMin == 0 && spawn.SpeedMax == 0 && spawn.VelocityMin == Vector3.Zero && spawn.VelocityMax == Vector3.Zero))
            return false;
        // Keep rotating billboards for ordinary bursts. Independently animated
        // height needs a second extent along the projected motion.
        if (e.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad)
            return SpeedStreak(e) || LongDirectionalCard(e) || OutwardFlecks(e) || e.Scale.Keys.Any(k => k.Value.Y != e.Scale.Keys[0].Value.Y) &&
                e.Scale.Keys.All(k => k.Value.X == e.Scale.Keys[0].Value.X);
        var angles = e.BirthRotation.Evaluate(0, Vector3.Lerp) + e.Rotation.Evaluate(0, Vector3.Lerp);
        // A pitched, direction-oriented XY quad puts its Y axis along the
        // velocity. Preserve its separate width and length curves.
        return e.Primitive == ParticlePrimitive.ArbitraryQuad && Math.Abs(MathF.Sin(angles.X * MathF.PI / 180)) > .9999f &&
            Math.Abs(MathF.Cos(angles.Y * MathF.PI / 180) * MathF.Cos(angles.Z * MathF.PI / 180)) > .9999f;
    }

    internal static Vector3 ExportAngles(ParticleEmitterDefinition e, Emission timing, Vector3 birthAngles) =>
        birthAngles + e.Rotation.Evaluate(0.5f, Vector3.Lerp) +
        e.BirthRotationVelocity.Evaluate(0, Vector3.Lerp) * ((timing.Lifespan + timing.MaxLifespan) * 0.25f);

    // Only stationary rays can use previous position as a persistent direction.
    private static bool CanSampleRay(ParticleEmitterDefinition e, SpawnDistribution spawn)
    {
        if (e.Primitive != ParticlePrimitive.Ray || e.UniformScale ||
            spawn.SpeedMin != 0 || spawn.SpeedMax != 0 || spawn.VelocityMin != Vector3.Zero || spawn.VelocityMax != Vector3.Zero ||
            e.BirthAcceleration.Constant + e.Acceleration.Constant != Vector3.Zero || e.WorldAcceleration.Constant != Vector3.Zero ||
            e.BirthScale.Evaluate(0, Vector3.Lerp).Y <= 0 || e.Scale.Evaluate(0, Vector3.Lerp).Y < 0 ||
            e.Scale.Keys.Any(k => k.Value.Y < 0) || e.BirthScale.Probabilities.ElementAtOrDefault(1)?.Keys.Any(k => k.Value < 0) == true ||
            e.BirthRotationVelocity.Constant != Vector3.Zero || e.Rotation.Constant != Vector3.Zero ||
            e.Rotation.Keys.Any(k => k.Value != Vector3.Zero)) return false;
        return true;
    }

    internal static RayAngleCurves? RayProbabilities(ParticleEmitterDefinition e, SpawnDistribution spawn)
    {
        // Retain the simpler native fan and sphere paths for linear distributions.
        var rotation = e.BirthRotation;
        if (!CanSampleRay(e, spawn)) return null;
        var pitchRange = SpinRange(rotation);
        var yawRange = SpinRange(rotation, 1);
        var fullPitch = pitchRange.Max - pitchRange.Min >= 359.99f && yawRange.Max == yawRange.Min;
        if (!fullPitch && !rotation.Probabilities.Take(2).Any(p => p.Keys.Count > 2)) return null;
        var basis = rotation.Evaluate(0, Vector3.Lerp);
        (float Time, float Scale)[] Axis(int channel)
        {
            var table = rotation.Probabilities.ElementAtOrDefault(channel);
            return (table?.Keys.Select(k => k.Time) ?? []).Where(t => t > 0 && t < 1)
                .Append(0f).Append(1f).Distinct().Order()
                .Select(t => (t, basis[channel] * (table?.Evaluate(t, float.Lerp) ?? 1))).ToArray();
        }
        var pitch = Axis(0);
        var yaw = Axis(1);
        if (pitch.Concat(yaw).Any(k => !float.IsFinite(k.Scale))) return null;
        return new(pitch, yaw);
    }

    // With full yaw, pitch from zero to -180 sweeps the upper hemisphere.
    internal static int HemisphereRay(ParticleEmitterDefinition e, SpawnDistribution spawn)
    {
        if (!CanSampleRay(e, spawn)) return 0;
        var pitch = SpinRange(e.BirthRotation);
        var yaw = SpinRange(e.BirthRotation, 1);
        if (yaw.Max - yaw.Min < 359.99f) return 0;
        if (Math.Abs(pitch.Min + 180) < .01f && Math.Abs(pitch.Max) < .01f) return 1;
        if (Math.Abs(pitch.Min) < .01f && Math.Abs(pitch.Max - 180) < .01f) return -1;
        return 0;
    }

    internal static Vector3 RayBirthAngles(ParticleCurve<Vector3> rotation, out bool allDirections, out float pitchSpread)
    {
        var angles = rotation.Evaluate(0, Vector3.Lerp);
        float Range(int channel) => rotation.Probabilities.Count > channel &&
            rotation.Probabilities[channel].Keys is { Count: > 1 } keys
            ? Math.Abs(angles[channel] * (keys.Max(k => k.Value) - keys.Min(k => k.Value))) : 0;

        var pitch = Range(0);
        var yaw = Range(1);
        allDirections = pitch >= 360 && yaw >= 360;
        // Local Y varies across the fan when pitch alone varies around vertical.
        pitchSpread = yaw == 0 && pitch < 180 ? pitch * .5f : 0;
        for (int i = 0; i < Math.Min(3, rotation.Probabilities.Count); i++)
            angles[i] *= rotation.Probabilities[i].Evaluate(.5f, float.Lerp);
        return allDirections ? new Vector3(-90, 0, angles.Z) : angles;
    }

    private static (Vector3? Normal, float Rotation, bool Upright) SpritePlane(ParticleEmitterDefinition emitter, Vector3 degrees)
    {
        if (emitter.GroundPlane) return (Vector3.UnitZ, -degrees.X, false);
        if (emitter.Primitive != ParticlePrimitive.ArbitraryQuad) return (null, degrees.X, false);

        // Match ParticleSimulator's local XY quad, then convert its axes from League Y-up to Source 2 Z-up.
        var radians = degrees * (MathF.PI / 180);
        var orientation = Quaternion.CreateFromYawPitchRoll(radians.Y, radians.X, radians.Z);
        var frame = StraightFrame(emitter);
        if (frame is {} basis) orientation = basis * orientation;
        var normal = Vector3.Transform(Vector3.UnitZ, orientation);
        var textureUp = Vector3.Transform(Vector3.UnitX, orientation);
        if (MathF.Abs(normal.Y) > 0.99999f)
            return (Vector3.UnitZ, MathF.Atan2(-textureUp.Z, textureUp.X) * (180 / MathF.PI), false);

        if (frame != null)
        {
            var axis = Vector3.Normalize(new Vector3(normal.X, -normal.Z, normal.Y));
            return (axis, PlaneAngle(axis, new(textureUp.X, -textureUp.Z, textureUp.Y)), false);
        }
        // BuildPlanarVertices maps bottom-left to top-left along local +X.
        // If that edge already points up, applying the authored roll again
        // would rotate an upright texture away from Source 2's vertical axis.
        var upright = !emitter.DirectionOriented && textureUp.Y > 0.99999f;
        return (new Vector3(normal.X, -normal.Z, normal.Y), upright ? 0 : degrees.Z, upright);
    }

    private static ParticleEmitterDefinition PreviewEmitter(ParticleEmitterDefinition source, Emission timing, Sprite sprite,
        ParticleTextureData? image, Vector3 angles, Vector3 birthSize, float scale,
        Dictionary<ParticleSystemDefinition, List<ParticleEmitterDefinition>>? nested, TrailOrientation trailOrientation,
        ProjectileCard projectileCard)
    {
        static Vector3 YUp(Vector3 v) => new(v.X, v.Z, -v.Y);
        var mesh = image != null ? source.Mesh : null;
        var useSourceSize = sprite.Model != null || sprite.AspectSheet || mesh != null;
        var sideways = sprite.RadialHeading && sprite.AspectSheet ? SpawnConversion.CardSideOffset(source) * scale : 0;
        return new ParticleEmitterDefinition
        {
            PreviewCard = projectileCard,
            SystemRotation = source.SystemRotation, Name = source.Name, Rate = timing.Persistent ? timing.Burst : timing.Rate, BurstCount = timing.Persistent ? 0 : timing.Burst,
            Trail = sprite.Ribbon && source.Trail is {} trail ? trail with
            {
                Arbitrary = trailOrientation == TrailOrientation.Original && trail.Arbitrary,
                WorldAligned = trailOrientation == TrailOrientation.WorldAligned,
                ExportTurnNarrowing = sprite.NarrowTrailTurns && !sprite.Spawn.FromLiveParent,
                Cutoff = sprite.RibbonSmoothing == 2 ? 0 : sprite.RibbonCutoff,
                Tiling = new(new Vector3(sprite.RibbonRepeat, trail.Tiling.Constant.Y > 0
                    ? trail.Tiling.Constant.Y * scale : trail.Tiling.Constant.Y, 0))
            } : null,
            Children = nested?.Select(pair => new ParticleChild(pair.Key.PathHash, 0, pair.Key.Name)
                { System = pair.Key with { Emitters = pair.Value } }).ToArray() ?? [],
            Primitive = sprite.VelocityNormal ? ParticlePrimitive.ArbitraryQuad : sprite.Ribbon ? ParticlePrimitive.Trail : sprite.Ray != null || sprite.AnchoredTrailLimit > 0 ? ParticlePrimitive.Ray : sprite.Normal == null ? ParticlePrimitive.CameraQuad : ParticlePrimitive.ArbitraryQuad,
            Mesh = mesh, Scb = sprite.Model != null ? source.Scb : null, IsDistortion = source.IsDistortion,
            DistortionMap = source.DistortionMap, DistortionStrength = sprite.Refraction, DistortionMode = source.DistortionMode,
            GroundPlane = source.GroundPlane, RenderPass = source.RenderPass,
            Position = new(Vector3.Zero, sprite.BirthOffsets.Select(k =>
                new ParticleKey<Vector3>((k.Time - timing.Delay) / BirthPhase(source), YUp(k.Offset))).ToArray()),
            FollowOrientation = sprite.FollowRotation,
            DirectionVelocityScale = sprite.VelocityStretch,
            OutwardDebris = sprite.AnchoredTrailLimit == 0 && image != null && OutwardDebris(source),
            TrailOrigin = sprite.AnchoredTrailLimit > 0 ? YUp(sprite.Spawn.PositionMin) : null,
            Rotation = sprite.RollKeys.Count > 0 || sprite.Model != null ? source.Rotation : new(Vector3.Zero),
            BirthRotationVelocity = sprite.Model != null || sprite.BirthSpinKeys.Count > 0 || sprite.RollKeys.Count > 0 || sprite.Streak.Count > 0 || sprite.SpinDegrees != default ||
                sprite.AspectSheet && GroundQuad(source) ? source.BirthRotationVelocity : new(Vector3.Zero),
            BirthRotation = projectileCard != ProjectileCard.None || sprite.Ribbon || sprite.Model != null || sprite.BirthRollKeys.Count > 0 || sprite.RollKeys.Count > 0 || mesh != null || sprite.BirthRoll != null || sprite.UsesStationaryTrail && sprite.Ray is { RandomDirection: true }
                ? source.BirthRotation : new(angles),
            TexturePath = sprite.Texture, Texture = image,
            Material = image != null && (sprite.AnchoredTrailLimit == 0 || image == source.Texture) ? source.Material : new(),
            AtlasColumns = sprite.Model != null || sprite.AnimatedSheet || sprite.SequenceCount > 1 ? source.AtlasColumns : 1,
            AtlasRows = sprite.Model != null || sprite.AnimatedSheet || sprite.SequenceCount > 1 ? source.AtlasRows : 1,
            FrameCount = sprite.AnimatedSheet || sprite.SequenceCount > 1 ? source.FrameCount : 1,
            StartFrame = sprite.AnimatedSheet || sprite.SequenceCount > 1 ? source.StartFrame : 0,
            RandomStartFrame = source.RandomStartFrame && sprite.SequenceCount > 1,
            FrameRate = sprite.AnimatedSheet ? source.FrameRate : 0,
            BindWeight = sprite.FollowOrigin ? source.BindWeight : new(0),
            StartDelay = timing.Delay, EmitterLifetime = timing.Period > 0 ? 0 : timing.Duration,
            Period = Math.Max(timing.Period, timing.Restart), ActiveDuration = timing.Period > 0 || timing.Restart > 0 ? timing.Duration : 0,
            Loop = timing.Period > 0 || timing.Restart > 0, SingleParticle = timing.Persistent,
            ParticleLifetime = new(timing.Persistent ? -1 : timing.Lifespan, timing.LifetimeSeconds.Select(k =>
                new ParticleKey<float>((k.Time - timing.Delay) / (timing.Duration > 0 ? timing.Duration : 1), k.Scale)).ToArray())
            {
                Probabilities = timing.LifetimeDistribution.Count > 0
                    ? [new(1, timing.LifetimeDistribution.Select(k => new ParticleKey<float>(k.Time,
                        timing.LifetimeSeconds.Count > 0 ? k.Scale : k.Scale / timing.Lifespan)).ToArray())]
                    : timing.LifetimeSeconds.Count > 0 || timing.MaxLifespan == timing.Lifespan ? [] :
                    [new(1, [new(0, 1), new(1, timing.MaxLifespan / timing.Lifespan)])]
            },
            PreviewTimedSpawn = sprite.Spawn.VelocityKeys.Count == 0 ? null : (random, index, age) =>
            {
                var (position, velocity) = sprite.Spawn.AtTime(timing.Delay + age * BirthPhase(source)).Sample(random, index);
                return (YUp(position), YUp(velocity));
            },
            PreviewSpawn = (random, index) =>
            {
                var (position, velocity) = sprite.Spawn.Sample(random, index);
                if (sideways != 0 && velocity.LengthSquared() > 0)
                    position += Vector3.Cross(Vector3.Normalize(velocity), Vector3.UnitZ) * sideways;
                return (YUp(position), YUp(velocity));
            },
            BirthAcceleration = new(YUp(sprite.Gravity)),
            Acceleration = new(Vector3.Zero, sprite.MotionForces.Select(k =>
                new ParticleKey<Vector3>(k.Time, YUp(k.Local))).ToArray()),
            WorldAcceleration = new(YUp(sprite.WorldGravity), sprite.MotionForces.Select(k =>
                new ParticleKey<Vector3>(k.Time, YUp(sprite.WorldGravity + k.World))).ToArray()),
            BirthDrag = new(new Vector3(sprite.Drag.X, sprite.Drag.Z, sprite.Drag.Y)),
            DirectionOriented = sprite.VelocityNormal || sprite.Streak.Count > 0 || sprite.OrientToScreenVelocity || sprite.RadialHeading || ForwardGroundCard(source) || StraightFrame(source) != null || BallisticPlane(source, timing),
            UniformScale = useSourceSize ? source.UniformScale : !sprite.AspectSheet && sprite.Ray == null && sprite.Streak.Count == 0,
            BirthScale = new(useSourceSize ? birthSize : sprite.Ray != null || sprite.Streak.Count > 0 ? Vector3.One : new Vector3(sprite.Radius),
                sprite.BirthRadii.Count == 0 ? [] : source.BirthScale.Keys.Select(k =>
                    new ParticleKey<Vector3>(k.Time, k.Value * scale)).ToArray())
            {
                Probabilities = useSourceSize || sprite.Ray?.BirthLength != null || sprite.Ray is { HasSampledAxis: true } || sprite.Streak.Count > 0 ? source.BirthScale.Probabilities :
                    sprite.RadiusMultipliers.Count == 0 ? [] :
                    [new(1, sprite.RadiusMultipliers.Select(k => new ParticleKey<float>(k.Time, k.Scale)).ToArray())]
            },
            Scale = useSourceSize ? source.Scale : new(Vector3.One, sprite.Streak.Count > 0 ? sprite.Streak.Select(k => new ParticleKey<Vector3>(k.Time, k.Size)).ToArray() :
                sprite.Ray?.Keys.Select(k => new ParticleKey<Vector3>(k.Time, k.Size)).ToArray() ?? sprite.RadiusKeys.Select(k =>
                new ParticleKey<Vector3>(k.Time, new Vector3(k.Scale))).ToArray()),
            BirthColor = sprite.BirthColors.Count > 0 ? source.BirthColor : new(sprite.TintKeys.Count > 0 ? new Vector4(Vector3.One, sprite.Color.W) :
                Vector4.Clamp(sprite.Color, Vector4.Zero, Vector4.One)),
            Color = sprite.BirthColors.Count > 0 ? source.Color : new(Vector4.One, sprite.TintKeys.Count > 0 ? sprite.TintKeys.Select((k, i) =>
                new ParticleKey<Vector4>(k.Time, new Vector4(k.Tint, sprite.AlphaKeys.Count == 0 ? 1 : sprite.AlphaKeys[i].Scale))).ToArray() :
                sprite.AlphaKeys.Select(k =>
                new ParticleKey<Vector4>(k.Time, new Vector4(1, 1, 1, k.Scale))).ToArray()),
            PreviewDarkeningMask = image != null && !source.IsDistortion && source.BlendMode == ParticleBlendMode.Subtract,
            BlendMode = sprite.Model != null ? source.BlendMode :
                sprite.Premultiplied ? ParticleBlendMode.PremultipliedAlpha : sprite.Additive ? ParticleBlendMode.Add : ParticleBlendMode.Alpha
        };
    }

    public string Save() => Save(null);

    public string Save(IProgress<(string Phase, int Done, int Total, int Percent)>? progress)
    {
        var destination = _destination;
        if (Layers == 0 || !Directory.Exists(destination)) throw new IOException("Choose an existing addon root and a supported effect.");
        var output = Path.GetFullPath(ParticleFolder, destination);
        var textures = Path.GetFullPath(TextureFolder, destination);
        var staging = Directory.CreateDirectory(Path.Combine(destination, $".export-{Guid.NewGuid():N}"));
        var published = new Stack<(string Path, string? Backup)>();
        int total = Images.Count + 2 * _modelAtlases.Count + _sheets.Values.Sum(s => s.FrameCount) + Files.Count;
        int done = 0, lastPercent = -1;
        string? lastPhase = null;
        void Report(string phase, bool publishing = false)
        {
            var percent = (done + published.Count) * 50 / total;
            if (phase == lastPhase && percent == lastPercent) return;
            lastPhase = phase;
            lastPercent = percent;
            progress?.Report((phase, publishing ? published.Count : done, total, percent));
        }
        var keepBackups = false;
        try
        {
            var stagedParticles = staging.CreateSubdirectory("particles").FullName;
            var stagedTextures = staging.CreateSubdirectory("textures").FullName;
            var stagedModels = staging.CreateSubdirectory("models").FullName;
            void WriteImage(string name, ParticleTextureData image)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(ExportTexture.Bitmap(image)));
                using var stream = File.Create(Path.Combine(stagedTextures, name));
                encoder.Save(stream);
                done++;
                Report("Baking textures and animation frames");
            }
            if (TextureCount > 0) Report("Baking textures and animation frames");
            foreach (var image in Images) WriteImage(image.Key, image.Value);
            foreach (var (id, sheet) in _modelAtlases)
            {
                var atlas = sheet.ModelAtlas();
                WriteImage(id + ".png", atlas);
                WriteImage(id + "_alpha.png", ScbModel.Opacity(atlas));
            }
            foreach (var (id, sheet) in _sheets)
                for (int i = 0; i < sheet.FrameCount; i++)
                    WriteImage($"{id}_{i:00}.png", sheet.Render(i));
            Report("Writing particle sources");
            foreach (var file in Files)
            {
                var directory = Path.GetExtension(file.Key) switch
                {
                    ".vtex" or ".mks" or ".vmat" => stagedTextures,
                    ".dmx" or ".vmdl" => stagedModels,
                    _ => stagedParticles
                };
                File.WriteAllText(Path.Combine(directory, file.Key), file.Value);
                done++;
                Report("Writing particle sources");
            }
            void Publish(string source, string target)
            {
                Directory.CreateDirectory(target);
                foreach (var file in Directory.GetFiles(source).OrderBy(f => Path.GetFileName(f) == "main.vpcf"))
                {
                    var path = Path.Combine(target, Path.GetFileName(file));
                    string? backup = null;
                    if (File.Exists(path))
                    {
                        backup = Path.Combine(staging.FullName, $"{published.Count}.bak");
                        File.Replace(file, path, backup);
                    }
                    else File.Move(file, path);
                    published.Push((path, backup));
                    Report("Publishing files to the addon", publishing: true);
                }
            }
            Report("Publishing files to the addon", publishing: true);
            if (TextureCount > 0) Publish(stagedTextures, textures);
            if (Files.Keys.Any(k => k.EndsWith(".vmdl")))
                Publish(stagedModels, Path.Combine(destination, "models", "league", Path.GetFileName(ParticleFolder)));
            Publish(stagedParticles, output);
            return output;
        }
        catch
        {
            try
            {
                while (published.TryPop(out var file))
                {
                    if (file.Backup == null) File.Delete(file.Path);
                    else File.Move(file.Backup, file.Path, overwrite: true);
                }
            }
            catch
            {
                keepBackups = true;
                throw new IOException($"Export rollback failed. Remaining backups are in {staging.FullName}.");
            }
            throw;
        }
        finally
        {
            if (!keepBackups && Directory.Exists(staging.FullName)) staging.Delete(true);
        }
    }
}
