using System.Numerics;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

// SCB coordinates can cross zero or span several repeats. Keep triangles
// continuous in one atlas cell, then apply League's UV animation and address
// modes in the original coordinate space. Reserve four texels for filtering.
internal readonly record struct ModelUvLayout(Vector2 Min, Vector2 Span, Vector2 Inset)
{
    internal static ModelUvLayout Fit(MeshCorner[] corners, int width, int height)
    {
        var min = corners[0].Uv;
        var max = min;
        foreach (var corner in corners)
        {
            min = Vector2.Min(min, corner.Uv);
            max = Vector2.Max(max, corner.Uv);
        }
        return new(min, max - min, new Vector2(4.5f / width, 4.5f / height));
    }

    public Vector2 ToCell(Vector2 uv)
    {
        var t = new Vector2(Span.X == 0 ? .5f : (uv.X - Min.X) / Span.X,
                            Span.Y == 0 ? .5f : (uv.Y - Min.Y) / Span.Y);
        return Inset + t * (Vector2.One - 2 * Inset);
    }

    public Vector2 ToSource(Vector2 cell) =>
        Min + Span * Vector2.Clamp((cell - Inset) / (Vector2.One - 2 * Inset), Vector2.Zero, Vector2.One);
}

// Generate frames on demand so browsing a large effect doesn't allocate every sheet.
internal sealed class ParticleSheet(ParticleEmitterDefinition source, float lifetime, bool additive, bool animated, bool aspect = false, bool subtract = false, bool bakeRoll = false, bool anchored = false, bool alignForward = false, float uprightSpan = 0)
{
    internal static float Extent(Vector3 size, bool rotated = false) =>
        rotated ? new Vector2(size.X, size.Y).Length() : Math.Max(Math.Abs(size.X), Math.Abs(size.Y));
    internal static float FrameExtent(ParticleEmitterDefinition e, Vector3 size, bool rotated)
    {
        if (!ParticleExport.GroundQuad(e)) return Extent(size, rotated);
        if (e.UniformScale) size.Y = size.X;
        var yaw = e.BirthRotation.Constant.Y * MathF.PI / 180;
        var c = Math.Abs(MathF.Cos(yaw));
        var s = Math.Abs(MathF.Sin(yaw));
        return Math.Max(c * Math.Abs(size.X) + s * Math.Abs(size.Y), s * Math.Abs(size.X) + c * Math.Abs(size.Y));
    }

    internal static Vector3 Envelope(ParticleEmitterDefinition e)
    {
        float Max(int i) => e.BirthScale.Probabilities.ElementAtOrDefault(i) is {} p
            ? p.Keys.Select(k => Math.Abs(k.Value)).DefaultIfEmpty(Math.Abs(p.Constant)).Max() : 1;
        return new(Max(0), Max(1), 1);
    }

    private static int Variants(ParticleEmitterDefinition e, bool aspect, bool bakeRoll) =>
        bakeRoll ? 8 : aspect && e.BirthScale.Probabilities.Take(2).Any(p => p.Keys.Any(k => k.Value != p.Keys[0].Value)) ? 4 : 1;
    private readonly int _variants = Variants(source, aspect, bakeRoll);
    private readonly int _cells = Math.Max(1, Math.Min(source.FrameCount, source.AtlasColumns * source.AtlasRows));
    internal const int AnimationFrames = 32;
    private readonly int _tracks = LookupTracks(source, animated, aspect, Variants(source, aspect, bakeRoll));

    private static (int Width, int Height) FrameSize(ParticleEmitterDefinition e, bool animated, bool aspect)
    {
        // Animated quads bake their changing bounds into the texture. A narrow
        // strip can otherwise shrink between pixel centers and vanish early.
        var minimum = animated && aspect ? 64 : 1;
        return (Math.Clamp(e.Texture!.Width / e.AtlasColumns, minimum, 256),
                Math.Clamp(e.Texture.Height / e.AtlasRows, minimum, 256));
    }

    private static int LookupTracks(ParticleEmitterDefinition e, bool animated, bool aspect, int variants)
    {
        var m = e.Material;
        if (!animated || m.Lookup?.Image == null || m.Mult?.Image != null ||
            (m.LookupX != 3 && m.LookupY != 3)) return 1;

        // Reduce random lookup variants on large sheets, keeping the full age curve.
        var cells = e.RandomStartFrame ? Math.Max(1, Math.Min(e.FrameCount, e.AtlasColumns * e.AtlasRows)) : 1;
        var (width, height) = FrameSize(e, animated, aspect);
        var pixels = (long)width * height * cells * variants;
        return pixels * 8 * AnimationFrames > 4096L * 4096 ? 4 : 8;
    }

    public bool ClockwiseMesh { get; init; }
    internal ModelUvLayout? ModelUv { get; private init; }

    internal static ParticleSheet ForModel(ParticleEmitterDefinition source, float lifetime)
    {
        var (width, height) = FrameSize(source, true, true);
        return new(source, lifetime, false, true) { ModelUv = ModelUvLayout.Fit(source.Scb!, width, height) };
    }
    public int Sequences => (source.RandomStartFrame ? _cells : 1) * _tracks * _variants;
    public int FramesPerSequence => animated ? AnimationFrames : 1;
    public int FrameCount => Sequences * FramesPerSequence;

    // Only a stationary, lengthwise ground strip close to the caster defines
    // an origin. A distant impact, broad circle or randomized flash does not.
    internal float? ForwardStart(Sprite sprite)
    {
        var spawn = sprite.Spawn;
        var center = spawn.PositionMin;
        var radius = sprite.Radius;
        if (!alignForward || Sequences != 1 || spawn.Geometry != SpawnGeometry.Box ||
            center != spawn.PositionMax || center.Y != 0 || center.X < radius || center.X > 1.25f * radius ||
            spawn.VelocityMin != Vector3.Zero || spawn.VelocityMax != Vector3.Zero ||
            sprite.RadiusMultipliers.Count != 0) return null;
        // The birth frame can be fully transparent. Measure the developed
        // strip once so erosion and fading never move the system origin.
        var frame = Render(FramesPerSequence / 2);
        int left = frame.Width, right = -1, top = frame.Height, bottom = -1;
        for (int y = 0; y < frame.Height; y++)
        for (int x = 0; x < frame.Width; x++)
        {
            if (frame.RgbaPixels[4 * (y * frame.Width + x) + 3] < 10) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        // On the world-Z card, forward runs from the bottom edge to the top.
        if (bottom - top + 1 < .8f * frame.Height || right - left + 1 > .5f * frame.Width) return null;
        var nearPadding = frame.Height - 1 - bottom;
        return center.X - radius + 2 * radius * nearPadding / frame.Height;
    }

    public string Manifest(string id)
    {
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < FrameCount; i++)
        {
            if (i % FramesPerSequence == 0) text.AppendLine($"sequence {i / FramesPerSequence}");
            text.AppendLine($"frame {id}_{i:00}.png 1");
        }
        return text.ToString();
    }

    private static float Address(float x, int mode) => mode switch
    {
        0 => x - MathF.Floor(x),
        1 => 1 - MathF.Abs(x - 2 * MathF.Floor(x / 2) - 1),
        _ => Math.Clamp(x, 0, 1)
    };

    private static Vector4 Sample(ParticleTextureData image, Vector2 uv, int mode, int frame, Vector2 grid, bool data = false)
    {
        if (mode == 3 && (uv.X < 0 || uv.Y < 0 || uv.X > 1 || uv.Y > 1)) return Vector4.Zero;
        var u = (Address(uv.X, mode) + frame % grid.X) / grid.X;
        var v = (Address(uv.Y, mode) + MathF.Floor(frame / grid.X) % grid.Y) / grid.Y;
        float x = Math.Clamp(u * image.Width - .5f, 0, image.Width - 1);
        float y = Math.Clamp(v * image.Height - .5f, 0, image.Height - 1);
        int left = (int)x, top = (int)y;
        var right = Math.Min(left + 1, image.Width - 1);
        var bottom = Math.Min(top + 1, image.Height - 1);
        Vector4 Read(int px, int py)
        {
            var bytes = image.RgbaPixels;
            var index = (py * image.Width + px) * 4;
            if (data) return new Vector4(bytes[index], bytes[index+1], bytes[index+2], bytes[index+3]) / 255;
            return new Vector4(ExportTexture.Decode(bytes[index]), ExportTexture.Decode(bytes[index+1]),
                ExportTexture.Decode(bytes[index+2]), bytes[index+3] / 255f);
        }
        return Vector4.Lerp(Vector4.Lerp(Read(left,top), Read(right,top), x-left),
            Vector4.Lerp(Read(left,bottom), Read(right,bottom), x-left), y-top);
    }

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t*t*(3-2*t);
    }

    // Bake only the UV-space material. The VMDL supplies the triangles,
    // vertex colors and shape, so projecting the mesh here would apply it twice.
    internal ParticleTextureData ModelAtlas()
    {
        var (w, h) = FrameSize(source, true, true);
        var pixels = new byte[w * h * AnimationFrames * 4];
        Parallel.For(0, AnimationFrames, i =>
        {
            var frame = Render(i);
            for (int y = 0; y < h; y++)
                Buffer.BlockCopy(frame.RgbaPixels, y * w * 4, pixels,
                    ((i / 8 * h + y) * 8 + i % 8) * w * 4, w * 4);
        });
        return new(w * 8, h * 4, pixels);
    }

    public ParticleTextureData Render(int index)
    {
        var image = source.Texture!;
        var materialOnly = ModelUv.HasValue;
        var (width, height) = FrameSize(source, animated, aspect || materialOnly);
        if (alignForward) (width, height) = (height, width);
        if (!materialOnly && source.Mesh != null) width = height = ParticleMesh.Resolution;
        var bytes = new byte[width * height * 4];
        // Empty frame borders must stay neutral when the renderer filters
        // normal vectors across the edge of a growing or rotated card.
        if (source.CanDistort)
            for (int i = 0; i < bytes.Length; i += 4)
            {
                bytes[i] = bytes[i+1] = 128;
                bytes[i+2] = 255;
            }
        var sequence = index / FramesPerSequence;
        var age = (animated ? (float)(index % FramesPerSequence) / (FramesPerSequence - 1) : 0);
        var projection = materialOnly ? null : source.Mesh?.Projection(age);
        var frame = (source.StartFrame + sequence / (_tracks * _variants) + (int)(age * lifetime * Math.Max(0, source.FrameRate))) % _cells;
        // Radius follows the larger half-extent. Pad the shorter dimension
        // symmetrically so the texture keeps its center throughout the pulse.
        var size = aspect ? source.BirthScale.Evaluate(0, Vector3.Lerp) * source.Scale.Evaluate(age, Vector3.Lerp) : Vector3.One;
        var extent = aspect ? FrameExtent(source, size * Envelope(source), bakeRoll) : 1;
        var ground = aspect && ParticleExport.GroundQuad(source);
        // Keep the pointed end on the outward velocity axis. Narrow only the
        // transverse dimension, preserving the source length and growth curve.
        var debris = !materialOnly && ParticleExport.OutwardDebris(source);
        if (debris) size = new(-ParticleEmitterDefinition.DebrisWidth, -1, 1);
        var rotation = Matrix3x2.Identity;
        if (aspect)
        {
            // Stratify X and Y separately and keep each draw fixed for the sequence.
            int variant = sequence / _tracks % _variants;
            float SampleAxis(int axis, int index) => source.BirthScale.Probabilities.ElementAtOrDefault(axis)?
                .Evaluate((index + .5f) / _variants, float.Lerp) ?? 1;
            size.X *= SampleAxis(0, variant);
            size.Y *= SampleAxis(1, (variant * 3 + 1) % _variants);
            if (ground)
            {
                if (source.UniformScale) size.Y = size.X;
                // World-Z sprites use texture up for +X. Turn the sheet only,
                // keeping the system's already converted positions and motion.
                var yaw = source.BirthRotation.Constant.Y + (alignForward ? 90 : -90);
                rotation = Matrix3x2.CreateRotation(yaw * MathF.PI / 180);
            }
            if (ground || ParticleExport.UprightFan(source)) (size.X, size.Y) = (size.Y, size.X);
            if (bakeRoll)
            {
                // Spread the long axes over a half turn and alternate the tip
                // direction. Rotate inverse texture coordinates before scaling.
                var angle = (variant + .5f) * MathF.PI / _variants + (variant % 2) * MathF.PI;
                rotation = Matrix3x2.CreateRotation(angle);
            }
        }

        var grid = new Vector2(source.AtlasColumns, source.AtlasRows);
        var m = source.Material;
        var primary = m.BaseUv.Transform(age, lifetime);
        var secondary = m.MultUv.Transform(age, lifetime);
        var drive = m.Drive?.Evaluate(age, float.Lerp) ?? 0;
        var mixer = m.Mixer.Evaluate(age, Vector4.Lerp);
        var lookup = m.LookupUv(age, (sequence % _tracks + .5f) / _tracks, (source.BirthVelocity.Constant + source.Velocity.Evaluate(age, Vector3.Lerp)).Length());
        if (aspect && (size.X == 0 || size.Y == 0)) return new(width, height, bytes);
        // Age and birth-random lookups are constant across a frame.
        var rampColor = m.Mult?.Image == null && m.Lookup?.Image is {} palette
            ? Sample(palette, lookup, 2, 0, Vector2.One) : Vector4.One;
        var tint = subtract ? source.BirthColor.Evaluate(0, Vector4.Lerp) * source.Color.Evaluate(age, Vector4.Lerp) : Vector4.One;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            // Inverse-map the square projection so UVs and vertex colors
            // rotate together, without resampling or a second sprite roll.
            var pixel = ClockwiseMesh ? (height - 1 - x) * width + y : y * width + x;
            var uv = projection?.Uv[pixel] ?? new Vector2((x+.5f)/width, (y+.5f)/height);
            if (ModelUv is { } layout) uv = layout.ToSource(uv);
            if (!float.IsFinite(uv.X)) continue;
            if (aspect || debris)
            {
                var local = uv - new Vector2(.5f);
                if (anchored)
                {
                    // The texture fades to transparent before its lower edge.
                    // Keep the visible part of the tail and taper it at the base.
                    local.X /= float.Lerp(1, .15f, uv.Y * uv.Y);
                    local.Y = float.Lerp(.06f, .77f, uv.Y) - .5f;
                }
                if (bakeRoll || ground) local = Vector2.Transform(local, rotation);
                uv = uprightSpan > 0
                    ? new Vector2(.5f + local.X * uprightSpan / size.X, 1 + (uv.Y - 1) * uprightSpan / size.Y)
                    : local * new Vector2(extent / size.X, extent / size.Y) + new Vector2(.5f);
                if (uv.X < 0 || uv.Y < 0 || uv.X > 1 || uv.Y > 1) continue;
            }
            var a = Vector2.Transform(uv, primary);
            var b = Vector2.Transform(uv, secondary);
            var texel = Sample(image, a, m.BaseUv.Address, frame, grid);
            var color = texel * rampColor;
            if (projection?.Tint is {} vertexTint) color *= vertexTint[pixel];
            if (m.Mult?.Image is {} mult) color *= Sample(mult, b, m.MultUv.Address, frame, m.MultGrid);
            if (m.Mult?.Image != null && m.Lookup?.Image is {} ramp)
                color *= Sample(ramp, b, m.MultUv.Address, frame, m.MultGrid);
            if (m.Drive != null)
            {
                var mask = m.Erosion?.Image is {} erosion
                    ? Sample(erosion, a, source.ErosionAddress, 0, Vector2.One, true)
                    : m.Mixer.Constant == Vector4.UnitW && m.Mixer.Keys.Count == 0 ? texel
                    : Sample(image, a, m.BaseUv.Address, frame, grid, true);
                var d = Vector4.Dot(mixer, mask) - drive;
                color.W *= Smooth(1 + d / Math.Max(.0001f,m.FeatherIn)) * Smooth((m.Width-d) / Math.Max(.0001f,m.FeatherOut));
            }
            if (color.W < m.AlphaRef) color = Vector4.Zero;
            else if (source.BlendMode == ParticleBlendMode.None && m.AlphaRef > 0) color.W = 1;
            if (subtract)
            {
                // Match the preview's display-space transmission on a white
                // background with a black sprite composited in linear light.
                color *= tint;
                var opacity = (.2126f * ExportTexture.Encode(color.X) + .7152f * ExportTexture.Encode(color.Y)
                    + .0722f * ExportTexture.Encode(color.Z)) / 255f;
                var transmission = (byte)Math.Clamp(MathF.Round((1 - opacity) * 255), 0, 255);
                color = new(Vector3.Zero, 1 - ExportTexture.Decode(transmission));
            }
            var offset = (y * width + x) * 4;
            if (source.IsDistortion && source.DistortionMap?.Image is {} displacement)
            {
                var normal = Sample(displacement, a, m.BaseUv.Address, 0, Vector2.One, true);
                bytes[offset] = (byte)MathF.Round(normal.X * 255);
                bytes[offset+1] = (byte)MathF.Round(normal.Y * 255);
                bytes[offset+2] = (byte)MathF.Round(normal.Z * 255);
                bytes[offset+3] = (byte)MathF.Round(Math.Clamp(color.W * normal.W, 0, 1) * 255);
                continue;
            }
            var coverage = additive ? Math.Clamp(color.W, 0, 1) : 1;
            for (int c = 0; c < 3; c++) bytes[offset+c] = ExportTexture.Encode(color[c] * coverage);
            bytes[offset+3] = (byte)Math.Clamp(MathF.Round(color.W * 255), 0, 255);
        }
        return new ParticleTextureData(width, height, bytes);
    }
}
