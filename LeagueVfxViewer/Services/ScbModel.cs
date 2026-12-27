using System.Numerics;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

internal static class ScbModel
{
    internal static bool NeedsAtlas(ParticleEmitterDefinition e) =>
        e.AtlasColumns != 1 || e.AtlasRows != 1 || NeedsAtlas(e.Material);

    internal static bool NeedsAtlas(ParticleMaterial m) =>
        // Sprite renderers can apply simple UV transforms directly. The model
        // material only sees its mesh UVs unless we bake those transforms here.
        m.BaseUv.Complex || !m.BaseUv.Transform(0, 1).IsIdentity ||
        m.BaseUv.Scroll.Evaluate(0, Vector2.Lerp) != Vector2.Zero || m.BaseUv.Spin.Evaluate(0, float.Lerp) != 0 ||
        m.Mult != null || m.Lookup != null || m.AlphaRef > 0 ||
        (m.Drive != null && !(m.Drive.Keys.Count > 0 && m.Drive.Keys.All(k => k.Value == 0) &&
            m.Mixer.Constant == Vector4.UnitW && m.Mixer.Keys.Count == 0 && m.Width >= 1 + m.FeatherOut));

    internal static bool AnimatedRotation(ParticleEmitterDefinition e) =>
        e.Rotation.Keys.Count != 0 || e.Rotation.Constant != Vector3.Zero || e.BirthRotationVelocity.Constant != Vector3.Zero;

    private static bool RandomYawSpeed(ParticleEmitterDefinition e) =>
        e.BirthRotationVelocity.Probabilities.Count == 3 &&
        e.BirthRotationVelocity.Probabilities[1].Keys.Count == 2 &&
        e.BirthRotationVelocity.Constant is { X: 0, Y: not 0, Z: 0 };

    internal static bool Supports(ParticleEmitterDefinition e)
    {
        return e.Scb is { Length: > 0 } && e.Texture != null && !e.DirectionOriented && !e.IsDistortion &&
            e.BlendMode is ParticleBlendMode.Alpha or ParticleBlendMode.AlphaAdd or ParticleBlendMode.Add or ParticleBlendMode.PremultipliedAlpha &&
            e.BirthRotation.Keys.Count == 0 && e.BirthRotation.Probabilities.All(p => p.Keys.Count <= 2) &&
            (e.BirthScale.Keys.Count == 0 || e.UniformScale && e.BirthScale.Keys.All(k => k.Value.X >= 0) &&
                e.BirthScale.Probabilities.FirstOrDefault() is not { Keys.Count: > 2 }) &&
            e.BirthRotationVelocity.Keys.Count == 0 &&
            (!AnimatedRotation(e) || e.BirthRotation.Probabilities.Count == 0 &&
                (e.BirthRotationVelocity.Probabilities.Count == 0 || RandomYawSpeed(e)) && e.Rotation.Probabilities.Count == 0) &&
            e.Material.Maps().All(map => map.Image != null);
    }

    // The translucent model shader multiplies color by opacity. Undo the
    // source premultiplication in linear light. For emissive pixels use the
    // smallest representable coverage that keeps the RGB contribution intact.
    internal static ParticleTextureData ModelColor(ParticleEmitterDefinition e, ParticleTextureData image)
    {
        if (e.BlendMode != ParticleBlendMode.PremultipliedAlpha) return image;
        var pixels = (byte[])image.RgbaPixels.Clone();
        for (int i = 0; i < pixels.Length; i += 4)
        {
            var peak = Math.Max(pixels[i], Math.Max(pixels[i+1], pixels[i+2]));
            var alpha = Math.Max(pixels[i+3], (byte)MathF.Ceiling(255 * ExportTexture.Decode(peak)));
            if (alpha == 0) continue;
            for (int c = i; c < i+3; c++)
                pixels[c] = ExportTexture.Encode(ExportTexture.Decode(pixels[c]) * 255 / alpha);
            pixels[i+3] = alpha;
        }
        return new(image.Width, image.Height, pixels);
    }

    internal static ParticleTextureData Opacity(ParticleTextureData image)
    {
        var mask = new byte[image.RgbaPixels.Length];
        for (int i = 0; i < mask.Length; i += 4)
        {
            mask[i] = mask[i+1] = mask[i+2] = image.RgbaPixels[i+3];
            mask[i+3] = 255;
        }
        return new(image.Width, image.Height, mask);
    }

    internal static bool RandomScale(ParticleEmitterDefinition e) =>
        e.BirthScale.Keys.Count == 0 && e.BirthScale.Probabilities.Take(e.UniformScale ? 1 : 3)
            .Any(p => p.Keys.Any(k => k.Value != p.Keys[0].Value)) &&
        e.BirthScale.Probabilities.Take(e.UniformScale ? 1 : 3)
            .All(p => p.Keys.Count == 0 ? p.Constant >= 0 : p.Keys.All(k => k.Value >= 0));

    internal static ModelRenderer Write(ParticleEmitterDefinition e, Vector3 size, bool forward,
        string id, string folder, Dictionary<string,string> files, Dictionary<string,ParticleTextureData> images,
        bool translucent, ModelUvLayout? layout, float lifetime)
    {
        var model = $"models/league/{folder}/{id}";
        var surface = $"materials/particle/league/{folder}/{id}";
        var animated = layout.HasValue;
        if (!animated)
        {
            var color = ExportTexture.Limit(ModelColor(e, e.Texture!));
            images.Add(id + ".png", color);
            images.Add(id + "_alpha.png", Opacity(color));
        }
        // RenderModels publishes a render attribute. The VMAT must explicitly
        // consume it, otherwise the frame stays at the material's default.
        var animation = animated ? $$"""
            F_TEXTURE_ANIMATION "1"
            F_TEXTURE_ANIMATION_MODE "2"
            g_nTextureAnimationMode "2"
            g_vAnimationGrid "[8 4]"
            g_vAnimationInvGrid "[0.125 0.25]"
            g_nNumAnimationCells "{{ParticleSheet.AnimationFrames}}"
            g_flAnimationFrame "0"
            DynamicParams
            {
                g_flAnimationFrame "return floor({{ModelRenderer.FrameAttribute}} + 0.5);"
            }
            """ : "";
        var additive = e.BlendMode is ParticleBlendMode.AlphaAdd or ParticleBlendMode.Add;
        // generic.vfx has no scripted atlas feature. CS2 unlit mode 1 is
        // translucent, 2 is alpha test, and 4 is additive.
        var generic = translucent && !animated;
        var blend = generic
            ? "F_TRANSLUCENT \"1\"" + (additive ? "\n    F_ADDITIVE \"1\"" : "")
            : $"F_BLEND_MODE \"{(additive ? 4 : 1)}\"";
        files.Add(id + ".vmat", $$"""
            Layer0
            {
                shader "{{(generic ? "generic" : "csgo_unlitgeneric")}}.vfx"
                {{blend}}
                F_UNLIT "1"
                F_RENDER_BACKFACES "1"
                F_VERTEX_COLOR "1"
                {{animation}}
                g_flModelTintAmount "1.0"
                TextureColor "{{surface}}.png"
                TextureTranslucency "{{surface}}_alpha.png"
            }
            """);
        files.Add(id + ".vmdl", $$"""
            <!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc36:version{972dada4-b828-45a4-bb93-7795cf0585da} -->
            {
                rootNode = {
                    _class = "RootNode"
                    children = [
                        { _class = "MaterialGroupList" children = [
                            { _class = "DefaultMaterialGroup" use_global_default = true global_default_material = "{{surface}}.vmat" }
                        ] },
                        { _class = "RenderMeshList" children = [
                            { _class = "RenderMeshFile" filename = "{{model}}.dmx" import_scale = 1.0 }
                        ] }
                    ]
                }
            }
            """);
        // Keep the mesh in local axes for nonuniform scale, then rotate the
        // model in Source's pitch/yaw/roll convention. Fold deterministic yaw
        // into geometry only when horizontal scale is symmetric.
        var randomScale = RandomScale(e);
        var baked = (!randomScale || e.UniformScale) && !AnimatedRotation(e) && e.BirthRotation.Probabilities.Count == 0 && e.BirthRotation.Constant is { X: 0, Z: 0 } &&
            (e.UniformScale || e.Scale.Constant.X == e.Scale.Constant.Z && e.Scale.Keys.All(k => k.Value.X == k.Value.Z));
        var yaw = Matrix4x4.CreateRotationY((baked ? e.BirthRotation.Constant.Y : 0) * MathF.PI / 180);
        float Median(int axis) => e.BirthScale.Probabilities.ElementAtOrDefault(axis)?.Evaluate(.5f, float.Lerp) ?? 1;
        if (!randomScale) size *= new Vector3(Median(0), Median(1), Median(2));
        // Animated uniform birth size lives on the particle, so the shared
        // model must stay in source units, without a baked median or first key.
        if (e.UniformScale) size = e.BirthScale.Keys.Count > 0 ? Vector3.One : new(size.X);
        // Keep constant reflections in the mesh winding. The renderer then
        // receives positive size curves, including growth from zero.
        var reflection = Vector3.One;
        if (!e.UniformScale)
            for (var axis = 0; axis < 3; axis++)
                if (e.Scale.Keys.Count > 0 && e.Scale.Keys.All(k => k.Value[axis] <= 0) &&
                    e.Scale.Keys.Any(k => k.Value[axis] < 0)) reflection[axis] = -1;
        size *= reflection;
        Vector3 Position(MeshCorner corner)
        {
            var p = Vector3.Transform(corner.Position * size, yaw);
            return baked && forward ? new(p.Z, p.X, p.Y) : new(p.X, -p.Z, p.Y);
        }
        files.Add(id + ".dmx", Geometry(e.Scb!, Position, surface + ".vmat", size.X * size.Y * size.Z < 0, layout));
        var keys = e.Scale.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1).Append(0f).Append(1f).Distinct().Order()
            .Select(t => {
                var s = e.Scale.Evaluate(t, Vector3.Lerp) * reflection;
                return (t, e.UniformScale ? new Vector3(s.X) : new Vector3(s.X, s.Z, s.Y));
            }).ToArray();
        (float, float) Angle(int axis, float sign, float offset = 0)
        {
            var (lo, hi) = ParticleExport.SpinRange(e.BirthRotation, axis);
            return sign < 0 ? (offset - hi, offset - lo) : (offset + lo, offset + hi);
        }
        var randomSpin = RandomYawSpeed(e);
        return new(model + ".vmdl", keys, translucent, animated ? ParticleSheet.AnimationFrames : 0,
            baked ? [] : [Angle(2, -1), Angle(1, 1, forward ? 90 : 0), Angle(0, 1)])
        {
            ScaleDraws = !randomScale ? [] : (e.UniformScale ? new[] { 0 } : new[] { 0, 2, 1 })
                .Select(axis => ParticleExport.Samples(e.BirthScale.Probabilities.ElementAtOrDefault(axis), v => v)).ToArray(),
            YawSpeed = randomSpin ? ParticleExport.SpinRange(e.BirthRotationVelocity, 1) : null,
            RotationKeys = !AnimatedRotation(e) ? [] : e.Rotation.Keys.Select(k => k.Time)
                .Where(t => t > 0 && t < 1).Append(0f).Append(1f).Distinct().Order().Select(t =>
                {
                    var a = e.BirthRotation.Constant + e.Rotation.Evaluate(t, Vector3.Lerp) +
                        (randomSpin ? Vector3.Zero : e.BirthRotationVelocity.Constant * (t * lifetime));
                    return (t, new Vector3(-a.Z, a.Y + (forward ? 90 : 0), a.X));
                }).ToArray()
        };
    }

    private static string Geometry(MeshCorner[] corners, Func<MeshCorner,Vector3> transform, string material,
        bool mirrored, ModelUvLayout? layout)
    {
        var points = corners.Select(transform).ToArray();
        var normals = new Vector3[points.Length];
        var triangles = new List<int>();
        for (int i = 0; i < points.Length; i += 3)
        {
            int b = i + (mirrored ? 2 : 1), c = i + (mirrored ? 1 : 2);
            var n = Vector3.Cross(points[b] - points[i], points[c] - points[i]);
            normals[i] = normals[b] = normals[c] = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitZ;
            triangles.AddRange([i, b, c, -1]);
        }
        static string ArrayText(IEnumerable<string> values) => string.Join(",\n", values.Select(v => $"\"{v}\""));
        static string V(Vector3 p) => FormattableString.Invariant($"{p.X:R} {p.Y:R} {p.Z:R}");
        var indices = ArrayText(Enumerable.Range(0, points.Length).Select(i => i.ToString()));
        var faces = ArrayText(triangles.Select(i => i.ToString()));
        var position = ArrayText(points.Select(V));
        var normal = ArrayText(normals.Select(V));
        var texcoord = ArrayText(corners.Select(v => layout?.ToCell(v.Uv) ?? v.Uv)
            .Select(uv => FormattableString.Invariant($"{uv.X:R} {uv.Y:R}")));
        var color = ArrayText(corners.Select(v => FormattableString.Invariant($"{v.Color.X:R} {v.Color.Y:R} {v.Color.Z:R} {v.Color.W:R}")));
        return $$"""
        <!-- dmx encoding keyvalues2 4 format model 22 -->
        "DmElement"
        {
            "id" "elementid" "00000000-0000-4000-8000-000000000001" "name" "string" "root"
            "skeleton" "element" "00000000-0000-4000-8000-000000000002"
            "model" "element" "00000000-0000-4000-8000-000000000002"
        }
        "DmeModel"
        {
            "id" "elementid" "00000000-0000-4000-8000-000000000002" "name" "string" "particle"
            "transform" "DmeTransform" { "id" "elementid" "00000000-0000-4000-8000-000000000003" "position" "vector3" "0 0 0" "orientation" "quaternion" "0 0 0 1" }
            "children" "element_array" [ "element" "00000000-0000-4000-8000-000000000004" ]
            "jointList" "element_array" [ "element" "00000000-0000-4000-8000-000000000004" ]
            "baseStates" "element_array" [ "DmeTransformsList" {
                "id" "elementid" "00000000-0000-4000-8000-000000000005" "name" "string" "bind"
                "transforms" "element_array" [ "DmeTransform" { "id" "elementid" "00000000-0000-4000-8000-000000000006" "position" "vector3" "0 0 0" "orientation" "quaternion" "0 0 0 1" } ]
            } ]
            "axisSystem" "DmeAxisSystem" { "id" "elementid" "00000000-0000-4000-8000-000000000007" "upAxis" "int" "3" "forwardParity" "int" "1" "coordSys" "int" "0" }
        }
        "DmeDag"
        {
            "id" "elementid" "00000000-0000-4000-8000-000000000004" "name" "string" "particle_mesh"
            "transform" "DmeTransform" { "id" "elementid" "00000000-0000-4000-8000-000000000008" "position" "vector3" "0 0 0" "orientation" "quaternion" "0 0 0 1" }
            "visible" "bool" "1"
            "shape" "DmeMesh" {
                "id" "elementid" "00000000-0000-4000-8000-000000000009" "name" "string" "particle_mesh"
                "visible" "bool" "1"
                "bindState" "element" "00000000-0000-4000-8000-00000000000a"
                "currentState" "element" "00000000-0000-4000-8000-00000000000a"
                "baseStates" "element_array" [ "element" "00000000-0000-4000-8000-00000000000a" ]
                "faceSets" "element_array" [ "DmeFaceSet" {
                    "id" "elementid" "00000000-0000-4000-8000-00000000000b" "name" "string" "surface"
                    "faces" "int_array" [ {{faces}} ]
                    "material" "DmeMaterial" {
                        "id" "elementid" "00000000-0000-4000-8000-00000000000c" "name" "string" "particle" "mtlName" "string" "{{material}}"
                    }
                } ]
            }
        }
        "DmeVertexData"
        {
            "id" "elementid" "00000000-0000-4000-8000-00000000000a" "name" "string" "bind"
            "vertexFormat" "string_array" [ "position$0", "texcoord$0", "normal$0", "color$0" ]
            "jointCount" "int" "0"
            "flipVCoordinates" "bool" "0"
            "position$0" "vector3_array" [ {{position}} ]
            "position$0Indices" "int_array" [ {{indices}} ]
            "texcoord$0" "vector2_array" [ {{texcoord}} ]
            "texcoord$0Indices" "int_array" [ {{indices}} ]
            "normal$0" "vector3_array" [ {{normal}} ]
            "normal$0Indices" "int_array" [ {{indices}} ]
            "color$0" "vector4_array" [ {{color}} ]
            "color$0Indices" "int_array" [ {{indices}} ]
        }
        """;
    }
}
