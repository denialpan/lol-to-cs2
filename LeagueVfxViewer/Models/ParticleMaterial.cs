using System.Numerics;

namespace LeagueVfxViewer.Models;

public sealed class ParticleMap(string? path, ulong hash)
{
    public string? Path { get; } = path;
    public ulong Hash { get; } = hash;
    public ParticleTextureData? Image { get; set; }
}

public sealed class ParticleUv
{
    public ParticleCurve<Vector2> Offset { get; init; } = new(Vector2.Zero);
    public ParticleCurve<Vector2> Scroll { get; init; } = new(Vector2.Zero);
    public ParticleCurve<Vector2> IntegratedScroll { get; init; } = new(Vector2.Zero);
    public ParticleCurve<Vector2> Scale { get; init; } = new(Vector2.One);
    public ParticleCurve<float> Rotation { get; init; } = new(0);
    public ParticleCurve<float> Spin { get; init; } = new(0);
    public ParticleCurve<float> IntegratedSpin { get; init; } = new(0);
    public Vector2 Center { get; init; } = new(.5f);
    public int Address { get; init; }
    public bool ClampScroll { get; init; }
    public bool FlipU { get; init; }
    public bool FlipV { get; init; }
    public bool Complex => Scale.Keys.Count > 0 || Rotation.Keys.Count > 0 ||
        IntegratedScroll.Keys.Count > 0 || IntegratedSpin.Keys.Count > 0 ||
        IntegratedScroll.Constant != Vector2.Zero || IntegratedSpin.Constant != 0 ||
        Center != new Vector2(.5f) || FlipU || FlipV || ClampScroll || Address is 1 or 3 ||
        (Offset.Constant != Vector2.Zero && Scroll.Constant != Vector2.Zero) ||
        (Spin.Constant != 0 && Rotation.Constant != 0);

    public Matrix3x2 Transform(float age, float lifetime)
    {
        var offset = Offset.Evaluate(0, Vector2.Lerp) + Scroll.Evaluate(0, Vector2.Lerp) * (age * lifetime);
        if (ClampScroll) offset = Vector2.Clamp(offset, -Vector2.One, Vector2.One);
        var rotation = Rotation.Evaluate(age, float.Lerp) + Spin.Evaluate(0, float.Lerp) * age * lifetime;
        // Integrate piecewise linear UV rates in normalized lifetime space.
        var scroll = IntegratedScroll;
        var spin = IntegratedSpin;
        if (scroll.Keys.Count == 0) offset += scroll.Constant * lifetime;
        else
        {
            float t = 0;
            foreach (var key in scroll.Keys)
            {
                var end = Math.Min(age, key.Time);
                if (end <= t) continue;
                offset += (scroll.Evaluate(t, Vector2.Lerp) + scroll.Evaluate(end, Vector2.Lerp)) * ((end-t)*lifetime*.5f);
                t = end;
            }
            offset += scroll.Evaluate(t, Vector2.Lerp) * ((age-t)*lifetime);
        }
        if (spin.Keys.Count == 0) rotation += spin.Constant * lifetime;
        else
        {
            float t = 0;
            foreach (var key in spin.Keys)
            {
                var end = Math.Min(age, key.Time);
                if (end <= t) continue;
                rotation += (spin.Evaluate(t, float.Lerp) + spin.Evaluate(end, float.Lerp)) * ((end-t)*lifetime*.5f);
                t = end;
            }
            rotation += spin.Evaluate(t, float.Lerp) * ((age-t)*lifetime);
        }
        var matrix = Matrix3x2.CreateRotation(rotation * MathF.PI / 180, Center)
            * Matrix3x2.CreateScale(Scale.Evaluate(age, Vector2.Lerp), Center) * Matrix3x2.CreateTranslation(offset);
        if (FlipU || FlipV) matrix *= Matrix3x2.CreateScale(FlipU ? -1 : 1, FlipV ? -1 : 1, new Vector2(.5f));
        return matrix;
    }
}

public sealed class ParticleMaterial
{
    public ParticleMap? Mult { get; init; }
    public ParticleMap? Lookup { get; init; }
    public ParticleMap? Erosion { get; init; }
    public ParticleUv BaseUv { get; init; } = new();
    public ParticleUv MultUv { get; init; } = new();
    public Vector2 MultGrid { get; init; } = Vector2.One;
    public float AlphaRef { get; init; }
    public ParticleCurve<float>? Drive { get; init; }
    public ParticleCurve<Vector4> Mixer { get; init; } = new(Vector4.UnitW);
    public float FeatherIn { get; init; }
    public float FeatherOut { get; init; }
    public float Width { get; init; }
    public int ErosionAddress { get; init; } = 2;
    public Vector2 LookupScale { get; init; } = Vector2.One;
    public Vector2 LookupOffset { get; init; }
    public int LookupX { get; init; } = 1;
    public int LookupY { get; init; }
    public Vector2 LookupUv(float age, float random, float speed)
    {
        float Axis(int mode, float scale, float offset) => mode switch
        {
            1 => age * scale + offset, 2 => speed * scale + offset, 3 => random * scale + offset, _ => scale
        };
        return new(Axis(LookupX, LookupScale.X, LookupOffset.X), Axis(LookupY, LookupScale.Y, LookupOffset.Y));
    }
    public IEnumerable<ParticleMap> Maps()
    {
        if (Mult != null) yield return Mult;
        if (Lookup != null) yield return Lookup;
        if (Erosion != null) yield return Erosion;
    }
}
