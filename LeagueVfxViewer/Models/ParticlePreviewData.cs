using System.Numerics;

namespace LeagueVfxViewer.Models;

public enum ParticleSpawnShape
{
    Point,
    Box,
    Sphere,
    Ring
}

public enum TrailPath { Stationary, Circle, Square }
public enum TrailForwardAxis { Auto, Y, Z }

public enum ParticleAttachment
{
    Caster,
    Projectile,
    Target
}

public enum ParticlePrimitive
{
    CameraQuad,
    ArbitraryQuad,
    Trail,
    Beam,
    Ray,
    CameraUnitQuad,
    NonRenderable
}

public enum ParticleBlendMode : byte
{
    Add,
    Alpha,
    Subtract,
    None,
    AlphaAdd,
    PremultipliedAlpha,
    Min,
    Max,
    TargetAlpha
}

public sealed record ParticleKey<T>(float Time, T Value);

public sealed class ParticleCurve<T>(T constant, IReadOnlyList<ParticleKey<T>>? keys = null)
{
    public IReadOnlyList<ParticleCurve<float>> Probabilities { get; init; } = [];
    public float Multiplier(int channel, Random random)
    {
        if (channel >= Probabilities.Count) return 1;
        var table = Probabilities[channel];
        return table.Keys.Count == 0 ? table.Constant : table.Evaluate(random.NextSingle(), float.Lerp);
    }
    public T Constant { get; } = constant;
    public IReadOnlyList<ParticleKey<T>> Keys { get; } = keys ?? [];

    public T Evaluate(float time, Func<T, T, float, T> interpolate)
    {
        if (Keys.Count == 0) return Constant;
        if (time <= Keys[0].Time) return Keys[0].Value;
        for (var index = 1; index < Keys.Count; index++)
        {
            if (time > Keys[index].Time) continue;
            var previous = Keys[index - 1];
            var duration = Math.Max(0.00001f, Keys[index].Time - previous.Time);
            return interpolate(previous.Value, Keys[index].Value, (time - previous.Time) / duration);
        }

        return Keys[^1].Value;
    }
}

public sealed record ParticleChild(uint Effect, uint Key, string Name)
{
    public ParticleSystemDefinition? System { get; set; }
}

public sealed record TrailSettings(bool Arbitrary, int Smoothing, bool Wake, float Cutoff,
    int MaxAddedPerFrame, ParticleCurve<Vector3> Tiling)
{
    internal bool WorldAligned { get; init; }
    internal bool? ExportTurnNarrowing { get; init; }
}

internal enum ProjectileCard { None, SideWave, Strip }

public sealed class ParticleEmitterDefinition
{
    internal ProjectileCard PreviewCard { get; init; }

    internal ProjectileCard CardFor(uint systemHash)
    {
        if (PreviewCard != ProjectileCard.None) return PreviewCard;
        if (Primitive != ParticlePrimitive.ArbitraryQuad || !LocalOrientation ||
            PreviewSpawn != null || PreviewTimedSpawn != null) return ProjectileCard.None;
        if (DirectionOriented && !FollowOrientation && Name is "Silde_Waves_" or "Silde_Waves_1" &&
            EmitOffset.Constant.Z < 0) return ProjectileCard.SideWave;
        // Jade_LeeSin_Base_Q_mis_01 retains its hash in isolated layer previews.
        return systemHash == 0xD45D8D7A && Name == "Yellow_Trail" && SingleParticle && BindWeight.Constant == 1
            ? ProjectileCard.Strip : ProjectileCard.None;
    }
    public TrailSettings? Trail { get; init; }
    public uint? SourcePrimitiveHash { get; init; }
    public uint[] UnreadFields { get; internal set; } = [];
    internal Func<Random, int, float, (Vector3 Position, Vector3 Velocity)>? PreviewTimedSpawn { get; init; }
    internal Func<Random, int, (Vector3 Position, Vector3 Velocity)>? PreviewSpawn { get; init; }
    public ParticleChild[] Children { get; init; } = [];
    public bool EmitOnDeath { get; init; }
    public ParticleCurve<float> ChildProbability { get; init; } = new(1);
    public ulong TextureHash { get; init; }
    public ParticleMaterial Material { get; init; } = new();
    internal int ErosionAddress => Mesh != null && Texture != null && ReferenceEquals(Material.Erosion?.Image, Texture)
        ? Material.BaseUv.Address : Material.ErosionAddress;
    public IEnumerable<ParticleMap> TextureMaps()
    {
        if (TextureHash != 0 || !string.IsNullOrWhiteSpace(TexturePath)) yield return BaseMap;
        if (DistortionMap != null) yield return DistortionMap;
        foreach (var map in Material.Maps()) yield return map;
    }
    private ParticleMap? _baseMap;
    private ParticleMap BaseMap => _baseMap ??= new(TexturePath, TextureHash);
    public int JointIndex { get; private set; } = -1;
    public float StopTime { get; private set; } = float.PositiveInfinity;
    public ParticleEmitterDefinition ForEvent(int joint, float start, float stop)
    {
        var copy = (ParticleEmitterDefinition)MemberwiseClone();
        copy.JointIndex = joint;
        copy.StartDelay += start;
        copy.StopTime = stop;
        return copy;
    }
    public string Name { get; init; } = "Emitter";
    public ParticleSpawnShape Shape { get; init; }
    public ParticlePrimitive Primitive { get; init; }
    public int RenderPass { get; init; }
    public ParticleBlendMode BlendMode { get; init; }
    internal Vector3? TrailOrigin { get; init; }
    internal bool OutwardDebris { get; init; }
    // Approximate the foreshortened width of an edge-on 3D fragment on a billboard.
    internal const float DebrisWidth = .4f;

    internal bool PreviewDarkeningMask { get; init; }
    // Ignore sparse compression noise in otherwise black coverage masks.
    // Additive RGB cannot show a silhouette with less than one level of signal.
    private ParticleTextureData? _checkedMask;
    private bool _blackMask;
    internal bool BlackMeshMask
    {
        get
        {
            if (Mesh == null || BlendMode != ParticleBlendMode.AlphaAdd || Texture is not {} texture) return false;
            if (_checkedMask == texture) return _blackMask;
            var pixels = texture.RgbaPixels;
            long coverage = 0, signal = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                coverage += pixels[i+3];
                signal += pixels[i+3] * Math.Max(pixels[i], Math.Max(pixels[i+1], pixels[i+2]));
            }
            _blackMask = signal < coverage;
            _checkedMask = texture;
            return _blackMask;
        }
    }
    public ParticleBlendMode PreviewBlendMode => BlackMeshMask ? ParticleBlendMode.Alpha : BlendMode == ParticleBlendMode.None &&
        Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad &&
        Texture != null && Material.Lookup?.Image != null && Material.AlphaRef == 0
            ? ParticleBlendMode.Alpha : BlendMode;
    public float Rate { get; init; }
    public int BurstCount { get; init; }
    public float StartDelay { get; set; }
    public float EmitterLifetime { get; init; }
    public float Period { get; init; }
    public float ActiveDuration { get; init; }
    public bool Loop { get; init; }
    public bool SingleParticle { get; init; }
    public bool DirectionOriented { get; init; }
    public (Vector3 Center, float Radius, float Strength)? DragField { get; init; }
    public float DirectionVelocityScale { get; init; }
    public bool UniformScale { get; init; }
    public bool FillShape { get; init; }
    public float ShapeHeight { get; init; }
    public ParticleCurve<Vector3> EmitOffset { get; init; } = new(Vector3.Zero);
    public (Vector3 Axis, ParticleCurve<float> Angle)[] EmitRotations { get; init; } = [];
    public bool LocalOrientation { get; init; } = true;
    // Retain the owning system's frame when a layer is isolated or copied into an action.
    internal Quaternion SystemRotation { get; set; } = Quaternion.Identity;
    public bool FollowOrientation { get; init; }
    public bool GroundPlane { get; init; }
    public bool IsGroundLayer { get; init; }
    public ParticleCurve<float> BindWeight { get; init; } = new(0);
    public ParticleCurve<Vector3> WorldAcceleration { get; init; } = new(Vector3.Zero);
    public bool Disabled { get; init; }
    public ParticleCurve<float> ParticleLifetime { get; init; } = new(1);
    public ParticleCurve<Vector3> Position { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector3> BirthVelocity { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector3> BirthAcceleration { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector3> Velocity { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector3> Acceleration { get; init; } = new(Vector3.Zero);
    public ParticleCurve<float> Drag { get; init; } = new(0);
    public ParticleCurve<Vector3> BirthDrag { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector3> BirthScale { get; init; } = new(Vector3.One);
    public ParticleCurve<Vector3> Scale { get; init; } = new(Vector3.One);
    public ParticleCurve<Vector3> BirthRotation { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector3> BirthRotationVelocity { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector3> Rotation { get; init; } = new(Vector3.Zero);
    public ParticleCurve<Vector4> BirthColor { get; init; } = new(Vector4.One);
    public ParticleCurve<Vector4> Color { get; init; } = new(Vector4.One);
    public Vector3 ShapeExtents { get; init; }
    public float ShapeRadius { get; init; }
    public string? TexturePath { get; init; }
    public ParticleTextureData? Texture { get => BaseMap.Image; set => BaseMap.Image = value; }
    public int AtlasColumns { get; init; } = 1;
    public int AtlasRows { get; init; } = 1;
    public int FrameCount { get; init; } = 1;
    public int StartFrame { get; init; }
    public float FrameRate { get; init; }
    public bool RandomStartFrame { get; init; }
    public bool ViewerEnabled { get; set; } = true;
    internal string? MeshPath { get; init; }
    internal ParticleMesh? Mesh { get; set; }
    internal MeshCorner[]? Scb { get; set; }
    internal MeshCorner[]? RenderCorners => Scb ?? Mesh?.Vertices;
    public ParticleMap? DistortionMap { get; init; }
    public float DistortionStrength { get; init; }
    public int DistortionMode { get; init; } = 1;
    public bool IsDistortion { get; init; }
    internal bool CanDistort => IsDistortion && Texture != null && DistortionMap?.Image != null &&
        DistortionStrength > 0 && float.IsFinite(DistortionStrength);
    // A short pulse can finish before one continuous emission interval elapses.
    internal bool SingleDistortionPulse => IsDistortion && !Loop && !SingleParticle && BurstCount == 0 &&
        Rate > 0 && EmitterLifetime > 0 && Rate * EmitterLifetime < 1;
    // A short travelling ground flash can end before the rate accumulator
    // reaches one, or land exactly on the cutoff. Fire once at its start.
    internal bool SingleGroundPulse => !IsDistortion && !Loop && !SingleParticle && BurstCount == 0 &&
        Primitive == ParticlePrimitive.ArbitraryQuad && LocalOrientation && !DirectionOriented &&
        BirthRotation.Constant.X == 90 && BirthVelocity.Constant.Z != 0 &&
        Rate > 0 && EmitterLifetime > 0 && Rate * EmitterLifetime <= 1;
    internal bool SinglePulse => SingleDistortionPulse || SingleGroundPulse;
    public string DisplayName => IsDistortion ? $"{Name}  |  Distortion{(CanDistort ? "" : " (unavailable)")}" :
        Scb != null ? $"{Name}  |  Mesh (SCB)" : $"{Name}  |  {Primitive}";
    public string Details => $"{Rate:0.##}/s  |  {ParticleLifetime.Constant:0.##}s  |  {BlendMode}  |  " +
                             (Texture is null ? TexturePath is null ? "procedural" : "texture missing" : $"{Texture.Width}x{Texture.Height}");
}

public sealed record ParticleTextureData(int Width, int Height, byte[] RgbaPixels);

public sealed record ParticleSystemDefinition(
    string Name,
    uint PathHash,
    IReadOnlyList<ParticleEmitterDefinition> Emitters)
{
    public string DisplayName => $"{Name}  ({Emitters.Count} emitters)";
    // An isolated ribbon still uses the attachment frame of its owning system.
    internal TrailForwardAxis? ParentTrailAxis { get; init; }
    internal TrailForwardAxis InferTrailAxis()
    {
        if (ParentTrailAxis is { } axis) return axis;
        // A rear-mounted mesh already pitched onto Z (e.g. a caster's dash)
        // should not receive the projectile frame's second quarter turn.
        foreach (var e in Emitters)
        {
            if (e.Disabled || !e.FollowOrientation || e.Scb == null) continue;
            var offset = e.Position.Constant + e.EmitOffset.Constant;
            if (offset.Z < -MathF.Abs(offset.Y) &&
                MathF.Abs(MathF.Sin(e.BirthRotation.Constant.X * MathF.PI / 180)) > .99f)
                return TrailForwardAxis.Z;
        }
        return TrailForwardAxis.Y;
    }
    public bool IsAction { get; init; }
    public string[] SoundEvents { get; init; } = [];
    public IEnumerable<ParticleEmitterDefinition> AllEmitters()
    {
        var seen = new HashSet<ParticleSystemDefinition>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<ParticleSystemDefinition>();
        pending.Push(this);
        while (pending.TryPop(out var system))
        {
            if (!seen.Add(system)) continue;
            foreach (var emitter in system.Emitters)
            {
                yield return emitter;
                foreach (var child in emitter.Children)
                    if (child.System != null) pending.Push(child.System);
            }
        }
    }
}

public readonly record struct ParticleRenderParticle(
    Vector3 Position,
    Vector2 Size,
    Vector4 Color,
    float Rotation,
    int Frame)
{
    public Quaternion Orientation { get; init; } = Quaternion.Identity;
    public Vector3 Direction { get; init; }
    public float RayGap { get; init; }
    public float AgeFraction { get; init; }
    public float Lifetime { get; init; }
    public float BirthRandom { get; init; }
    public Vector2 TrailTiling { get; init; }
    public float TrailDistance { get; init; }
}

public sealed record ParticleRenderBatch(
    ParticleEmitterDefinition Emitter,
    IReadOnlyList<ParticleRenderParticle> Particles);

public readonly record struct ParticleQuadVertex(
    Vector3 Position,
    Vector2 Offset,
    Vector4 Color,
    Vector2 Uv)
{
    public Vector4 MapUvs { get; init; }
    public Vector4 Cells { get; init; }
    public Vector4 Mixer { get; init; }
    public Vector3 LookupDrive { get; init; }
}
