using System.Numerics;
using System.Reflection;
using LeagueToolkit.Core.Meta;
using LeagueToolkit.Core.Meta.Properties;
using LeagueToolkit.Hashing;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

internal static class VfxBinParser
{
    private const uint VfxSystemClass = 0x45cd899f;
    private const uint VfxEmitterClass = 0x09cde442;

    public static ParticleEntry? Describe(BinTree tree, ulong bin, string source)
    {
        var item = tree.Objects.Values.First();
        if (item.ClassHash != VfxSystemClass) return null;
        var count = 0;
        var children = 0;
        foreach (var field in item.Properties.Values)
        foreach (var structure in EnumerateStructs(field))
        {
            if (structure.ClassHash != VfxEmitterClass && !LooksLikeEmitter(structure.Properties)) continue;
            count++;
            if (FirstStruct(Find(structure.Properties, "childParticleSetDefinition")) is {} set &&
                Find(set.Properties, "childrenIdentifiers") is BinTreeContainer ids)
                children += ids.Elements.Count;
        }
        var name = ReadString(Find(item.Properties, "particleName", "name")) ?? $"VFX 0x{item.PathHash:x8}";
        return count == 0 ? null : new(name, item.PathHash, bin, source, count, children);
    }

    public static IReadOnlyList<ParticleSystemDefinition> Parse(BinTree tree)
    {
        var systems = new List<ParticleSystemDefinition>();
        foreach (var item in tree.Objects.Values.Where(item => item.ClassHash == VfxSystemClass))
        {
            var emitters = new List<ParticleEmitterDefinition>();
            AddEmitters(item.Properties, "complexEmitterDefinitionData", emitters);
            AddEmitters(item.Properties, "simpleEmitterDefinitionData", emitters);
            if (emitters.Count == 0)
            {
                AddEmitterStructs(item.Properties.Values, emitters);
            }

            if (emitters.Count == 0) continue;
            var name = ReadString(Find(item.Properties, "particleName", "name")) ?? $"VFX 0x{item.PathHash:x8}";
            var basis = Quaternion.Identity;
            if (Find(item.Properties, "transform") is BinTreeMatrix44 transform &&
                Matrix4x4.Decompose(transform.Value, out _, out var rotation, out _) &&
                rotation.LengthSquared() is > 1e-8f and < float.PositiveInfinity)
                basis = Quaternion.Normalize(rotation);

            // This standalone node has no authored tilt. Turn its +Z axis up
            // once, before either the simulator or the exporter consumes it.
            if (name.Equals("Akali_Base_W_Smoke_Ring_Node", StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(basis.W) > .999999f)
                basis = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2);
            foreach (var emitter in emitters) emitter.SystemRotation = basis;
            systems.Add(new ParticleSystemDefinition(name, item.PathHash, emitters)
            {
                SoundEvents = item.Properties.Values.OfType<BinTreeString>().Select(s => s.Value)
                    .Where(s => s.StartsWith("Play_sfx_", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            });
        }

        return systems;
    }

    private static void AddEmitters(
        Dictionary<uint, BinTreeProperty> properties,
        string propertyName,
        List<ParticleEmitterDefinition> destination)
    {
        if (Find(properties, propertyName) is { } property)
        {
            AddEmitterStructs([property], destination);
        }
    }

    private static void AddEmitterStructs(IEnumerable<BinTreeProperty> properties, List<ParticleEmitterDefinition> destination)
    {
        foreach (var property in properties)
        {
            foreach (var structure in EnumerateStructs(property))
            {
                if (structure.ClassHash != VfxEmitterClass && !LooksLikeEmitter(structure.Properties)) continue;
                destination.Add(ParseEmitter(structure, destination.Count));
            }
        }
    }

    private static bool LooksLikeEmitter(Dictionary<uint, BinTreeProperty> properties) =>
        Find(properties, "rate", "particleLifetime", "birthVelocity", "isSingleParticle") is not null;

    // Track only direct emitter fields. Nested curves and material objects
    // use their own dictionaries and are audited by their parsed behavior.
    private sealed class EmitterFields(Dictionary<uint, BinTreeProperty> source)
        : Dictionary<uint, BinTreeProperty>(source)
    {
        public HashSet<uint> Unread { get; } = new(source.Keys);
    }

    private static ParticleEmitterDefinition ParseEmitter(BinTreeStruct emitter, int index)
    {
        var properties = new EmitterFields(emitter.Properties);
        var name = ReadString(Find(properties, "emitterName", "name")) ?? $"Emitter {index + 1}";
        var childSet = FirstStruct(Find(properties, "childParticleSetDefinition"));
        var children = childSet != null && Find(childSet.Properties, "childrenIdentifiers") is BinTreeContainer ids
            ? ids.Elements.OfType<BinTreeStruct>().Select(id => new ParticleChild(
                (Find(id.Properties, "effect") as BinTreeObjectLink)?.Value ?? 0,
                (Find(id.Properties, "effectKey") as BinTreeHash)?.Value ?? 0,
                ReadString(Find(id.Properties, "effectName")) ?? "")).ToArray() : [];

        var extents = ReadVector3(Find(properties, "boxExtents", "emitterSize", "size"), Vector3.Zero).Constant;
        var radius = ReadFloat(Find(properties, "radius", "emitterRadius"), 0).Constant;
        var spawnShape = FirstStruct(Find(properties, "SpawnShape", "spawnShape", "shape"));
        var shape = ResolveSpawnShape(spawnShape?.ClassHash, radius, extents);
        if (spawnShape is not null)
        {
            radius = ReadFloat(Find(spawnShape.Properties, "radius"), radius).Constant;
            extents = ReadVector3(Find(spawnShape.Properties, "extents", "size"), extents).Constant;
        }

        var atlas = ReadVector2(Find(properties, "texDiv"), Vector2.One);
        var lifetime = Math.Max(0, ReadFloat(Find(properties, "lifetime", "emitterLifetime"), 0).Constant);
        var period = Math.Max(0, ReadFloat(Find(properties, "period"), 0).Constant);
        var geometry = FirstStruct(Find(properties, "primitive"));
        var primitive = geometry?.ClassHash;
        var trail = geometry == null ? null : FirstStruct(Find(geometry.Properties, "mTrail"))?.Properties;
        var mesh = primitive == 0x8594e839 ? FirstStruct(Find(geometry!.Properties, "mMesh")) : null;
        var distortion = FirstStruct(Find(properties, "distortionDefinition"));
        var result = new ParticleEmitterDefinition
        {
            SourcePrimitiveHash = primitive,
            Trail = ResolvePrimitive(primitive) != ParticlePrimitive.Trail ? null : new TrailSettings(
                primitive == Fnv1a.HashLower("VfxPrimitiveArbitraryTrail"),
                ReadInt(trail?.GetValueOrDefault(Fnv1a.HashLower("mSmoothingMode")), 0),
                ReadInt(trail?.GetValueOrDefault(Fnv1a.HashLower("mMode")), 0) != 0,
                ReadFloat(trail?.GetValueOrDefault(Fnv1a.HashLower("mCutoff")), 0).Constant,
                ReadInt(trail?.GetValueOrDefault(Fnv1a.HashLower("mMaxAddedPerFrame")), 0),
                ReadVector3(trail?.GetValueOrDefault(Fnv1a.HashLower("mBirthTilingSize")), Vector3.Zero)),
            Name = name,
            MeshPath = ReadString(mesh?.Properties.GetValueOrDefault(0xd467e8c0)),
            IsDistortion = distortion is { ClassHash: not 0 },
            DistortionMode = ReadInt(distortion?.Properties.GetValueOrDefault(Fnv1a.HashLower("distortionMode")), 1),
            DistortionMap = ReadString(distortion?.Properties.GetValueOrDefault(0xe672d557)) is { Length: > 0 } path
                ? new(path, 0) : null,
            DistortionStrength = ReadFloat(distortion?.Properties.GetValueOrDefault(0xbc5efeaa), 0).Constant,
            Children = children,
            EmitOnDeath = childSet != null && ReadBool(Find(childSet.Properties, "childEmitOnDeath"), false),
            ChildProbability = ReadFloat(childSet == null ? null : Find(childSet.Properties, "childrenProbability"), 1),
            Shape = shape,
            FillShape = spawnShape != null && (ReadInt(Find(spawnShape.Properties,"flags"),0) & 1) != 0,
            ShapeHeight = spawnShape == null ? 0 : ReadFloat(Find(spawnShape.Properties,"height"),0).Constant,
            EmitOffset = ReadVector3(spawnShape == null ? null : Find(spawnShape.Properties,"emitOffset"), Vector3.Zero),
            EmitRotations = spawnShape != null && Find(spawnShape.Properties,"emitRotationAxes") is BinTreeContainer axes &&
                Find(spawnShape.Properties,"emitRotationAngles") is BinTreeContainer angles
                ? axes.Elements.Zip(angles.Elements,(axis,angle)=>(Scalar(axis,Vector3.Zero),ReadFloat(angle,0))).ToArray() : [],
            UniformScale = ReadBool(Find(properties,"isUniformScale"), false),
            Primitive = ResolvePrimitive(primitive),
            RenderPass = ReadInt(Find(properties, "pass"), 0),
            BlendMode = (ParticleBlendMode)Math.Clamp(ReadInt(Find(properties, "blendMode"), 0), 0, 8),
            Rate = Math.Max(0, ReadFloat(Find(properties, "rate", "emissionRate"), 0).Constant),
            BurstCount = Math.Max(0, ReadInt(Find(properties, "burstCount", "numParticles"), 0)),
            StartDelay = Math.Max(0, ReadFloat(Find(properties, "timeBeforeFirstEmission", "startDelay"), 0).Constant),
            EmitterLifetime = lifetime,
            Period = period,
            ActiveDuration = Math.Max(0, ReadFloat(Find(properties, "timeActiveDuringPeriod"), 0).Constant),
            Loop = period > 0 || ReadBool(Find(properties, "isLoop", "loop"), lifetime <= 0),
            SingleParticle = ReadBool(Find(properties, "isSingleParticle", "singleParticle"), false),
            DirectionOriented = ReadBool(Find(properties, "isDirectionOriented"), false),
            DragField = StaticDragField(properties),
            DirectionVelocityScale = ReadFloat(Find(properties, "directionVelocityScale"), 0).Constant,
            LocalOrientation = ReadBool(Find(properties, "isLocalOrientation"), true),
            FollowOrientation = ReadBool(Find(properties, "particleIsLocalOrientation"), false),
            GroundPlane = FirstStruct(Find(properties, "primitive"))?.ClassHash == Fnv1a.HashLower("VfxPrimitivePlanarProjection"),
            IsGroundLayer = ReadBool(Find(properties, "isGroundLayer"), false),
            BindWeight = ReadFloat(Find(properties, "bindWeight"), 0),
            Disabled = ReadBool(Find(properties, "disabled"), false),
            ParticleLifetime = ReadFloat(Find(properties, "particleLifetime"), 1),
            Position = ReadVector3(Find(properties, "EmitterPosition", "emitterPosition", "position"), Vector3.Zero),
            BirthVelocity = ReadVector3(Find(properties, "birthVelocity"), Vector3.Zero),
            BirthAcceleration = ReadVector3(Find(properties, "birthAcceleration"), Vector3.Zero),
            Velocity = ReadVector3(Find(properties, "velocity"), Vector3.Zero),
            Acceleration = ReadVector3(Find(properties, "acceleration"), Vector3.Zero),
            WorldAcceleration = ReadVector3(Find(properties, "worldAcceleration"), Vector3.Zero),
            Drag = ReadFloat(Find(properties, "drag", "particleDrag", "birthDrag"), 0),
            BirthDrag = ReadVector3(Find(properties, "birthDrag"), Vector3.Zero),
            BirthScale = ReadVector3(Find(properties, "birthScale0"), Vector3.One),
            Scale = ReadVector3(Find(properties, "scale0", "scale"), Vector3.One),
            BirthRotation = ReadVector3(Find(properties, "birthRotation0"), Vector3.Zero),
            BirthRotationVelocity = ReadVector3(Find(properties, "birthRotationalVelocity0"), Vector3.Zero),
            Rotation = ReadVector3(Find(properties, "rotation0"), Vector3.Zero),
            BirthColor = ReadVector4(Find(properties, "birthColor"), Vector4.One),
            Color = ReadVector4(Find(properties, "Color", "color"), Vector4.One),
            ShapeExtents = extents,
            ShapeRadius = radius,
            TexturePath = ReadString(Find(properties, "texture")),
            Material = ParseMaterial(properties),
            TextureHash = (Find(properties, "texture") as BinTreeWadChunkLink)?.Value ?? 0,
            AtlasColumns = Math.Max(1, (int)MathF.Round(atlas.X)),
            AtlasRows = Math.Max(1, (int)MathF.Round(atlas.Y)),
            FrameCount = Math.Max(1, ReadInt(Find(properties, "numFrames"), 1)),
            StartFrame = Math.Max(0, ReadInt(Find(properties, "startFrame"), 0)),
            FrameRate = ReadFloat(Find(properties, "frameRate"), 0).Constant,
            RandomStartFrame = ReadBool(Find(properties, "isRandomStartFrame"), false)
        };
        result.UnreadFields = properties.Unread.ToArray();
        return result;
    }

    private static (Vector3, float, float)? StaticDragField(EmitterFields fields)
    {
        // Leave complex collections visible to the audit. Only a single static
        // drag field can be collapsed into Basic Movement for a contained launch.
        var id = Fnv1a.HashLower("fieldCollectionDefinition");
        if (!fields.TryGetValue(id, out var property) || FirstStruct(property) is not {} collection ||
            Find(collection.Properties, "fieldDragDefinitions") is not BinTreeContainer { Elements.Count: 1 } drag ||
            drag.Elements.First() is not BinTreeStruct field) return null;
        var center = ReadVector3(Find(field.Properties, "position"), Vector3.Zero);
        var radius = ReadFloat(Find(field.Properties, "radius"), 0);
        var strength = ReadFloat(Find(field.Properties, "strength"), 0);
        if (center.Keys.Count + radius.Keys.Count + strength.Keys.Count + center.Probabilities.Count +
            radius.Probabilities.Count + strength.Probabilities.Count != 0 || !(radius.Constant > 0 && strength.Constant > 0))
            return null;
        if (collection.Properties.Count == 1) fields.Unread.Remove(id);
        return (center.Constant, radius.Constant, strength.Constant);
    }

    private static ParticlePrimitive ResolvePrimitive(uint? classHash)
    {
        if (classHash is null) return ParticlePrimitive.CameraQuad;
        if (classHash == Fnv1a.HashLower("VfxPrimitiveCameraTrail") ||
            classHash == Fnv1a.HashLower("VfxPrimitiveArbitraryTrail")) return ParticlePrimitive.Trail;
        if (classHash == Fnv1a.HashLower("VfxPrimitiveRay")) return ParticlePrimitive.Ray;
        if (classHash == Fnv1a.HashLower("VfxPrimitiveCameraUnitQuad")) return ParticlePrimitive.CameraUnitQuad;
        if (classHash == Fnv1a.HashLower("VfxPrimitiveBeam") ||
            classHash == Fnv1a.HashLower("VfxPrimitiveCameraSegmentBeam")) return ParticlePrimitive.Beam;
        if (classHash == Fnv1a.HashLower("VfxPrimitiveArbitraryQuad") ||
            classHash == Fnv1a.HashLower("VfxPrimitivePlanarProjection")) return ParticlePrimitive.ArbitraryQuad;
        if (classHash == Fnv1a.HashLower("VfxPrimitiveNonRenderable")) return ParticlePrimitive.NonRenderable;
        return ParticlePrimitive.CameraQuad;
    }

    private static ParticleSpawnShape ResolveSpawnShape(uint? classHash, float radius, Vector3 extents)
    {
        if (classHash == Fnv1a.HashLower("VfxShapeSphere")) return ParticleSpawnShape.Sphere;
        if (classHash == Fnv1a.HashLower("VfxShapeCylinder")) return ParticleSpawnShape.Ring;
        if (classHash == Fnv1a.HashLower("VfxShapeBox")) return ParticleSpawnShape.Box;
        return radius > 0 ? ParticleSpawnShape.Sphere : extents.LengthSquared() > 0 ? ParticleSpawnShape.Box : ParticleSpawnShape.Point;
    }

    private static ParticleMaterial ParseMaterial(Dictionary<uint, BinTreeProperty> fields)
    {
        static ParticleMap? Map(BinTreeProperty? p)
        {
            var path = ReadString(p);
            var hash = (p as BinTreeWadChunkLink)?.Value ?? 0;
            return string.IsNullOrWhiteSpace(path) && hash == 0 ? null : new(path, hash);
        }
        static ParticleUv Uv(Dictionary<uint, BinTreeProperty> data, bool mult)
        {
            BinTreeProperty? Field(string name) => Find(data, mult ? name + "Mult" : name);
            ParticleCurve<Vector2> Vec(BinTreeProperty? p, Vector2 fallback) =>
                ReadCurve(p, fallback, (a,b) => a*b, "VfxAnimatedVector2");
            return new()
            {
                Offset = Vec(Field("birthUVOffset"), Vector2.Zero),
                Scroll = Vec(Field("birthUvScrollRate"), Vector2.Zero),
                IntegratedScroll = Vec(Find(data, mult ? "ParticleIntegratedUvScrollMult" : "particleUVScrollRate"), Vector2.Zero),
                Scale = Vec(Field("uvScale"), Vector2.One),
                Rotation = ReadFloat(Field("uvRotation"), 0),
                Spin = ReadFloat(Field("birthUvRotateRate"), 0),
                IntegratedSpin = ReadFloat(Find(data, mult ? "ParticleIntegratedUvRotateMult" : "particleUVRotateRate"), 0),
                Center = ReadVector2(Field("uvTransformCenter"), new Vector2(.5f)),
                Address = ReadInt(Field("texAddressMode"), 0),
                ClampScroll = ReadBool(Field("uvScrollClamp"), false),
                FlipU = ReadBool(Find(data, mult ? "TextureMultFilpU" : "TextureFlipU"), false),
                FlipV = ReadBool(Find(data, mult ? "TextureMultFilpV" : "TextureFlipV"), false)
            };
        }
        var mult = FirstStruct(Find(fields, "textureMult"))?.Properties;
        var erosion = FirstStruct(Find(fields, "alphaErosionDefinition"))?.Properties;
        return new()
        {
            BaseUv = Uv(fields, false),
            Mult = mult == null ? null : Map(Find(mult, "textureMult")),
            MultUv = mult == null ? new() : Uv(mult, true),
            MultGrid = mult == null ? Vector2.One : Vector2.Max(Vector2.One, ReadVector2(Find(mult, "texDivMult"), Vector2.One)),
            AlphaRef = Math.Clamp(ReadInt(Find(fields, "alphaRef"), 0) / 255f, 0, 1),
            Lookup = erosion == null ? Map(Find(fields, "particleColorTexture")) : null,
            LookupScale = ReadVector2(Find(fields, "colorLookUpScales"), Vector2.One),
            LookupOffset = ReadVector2(Find(fields, "colorLookUpOffsets"), Vector2.Zero),
            LookupX = ReadInt(Find(fields, "colorLookUpTypeX"), 1),
            LookupY = ReadInt(Find(fields, "colorLookUpTypeY"), 0),
            Erosion = erosion == null ? null : Map(Find(erosion, "erosionMapName")),
            Drive = erosion == null ? null : ReadFloat(Find(erosion, "erosionDriveCurve"), 1),
            Mixer = erosion == null ? new(Vector4.UnitW) : ReadVector4(Find(erosion, "erosionMapChannelMixer"), Vector4.UnitW),
            FeatherIn = erosion == null ? 0 : ReadFloat(Find(erosion, "erosionFeatherIn"), .1f).Constant,
            FeatherOut = erosion == null ? 0 : ReadFloat(Find(erosion, "erosionFeatherOut"), .1f).Constant,
            Width = erosion == null ? 0 : ReadFloat(Find(erosion, "erosionSliceWidth"), 1.5f).Constant,
            ErosionAddress = erosion == null ? 2 : ReadInt(Find(erosion, "erosionMapAddressMode"), 2)
        };
    }

    private static BinTreeStruct? FirstStruct(BinTreeProperty? property) =>
        property is null ? null : EnumerateStructs(property).FirstOrDefault();

    private static ParticleCurve<float> ReadFloat(BinTreeProperty? property, float fallback) =>
        ReadCurve(property, fallback, (x,y) => x*y, "VfxAnimatedFloat");

    private static ParticleCurve<Vector3> ReadVector3(BinTreeProperty? property, Vector3 fallback) =>
        ReadCurve(property, fallback, (x,y) => x*y, "VfxAnimatedVector3");

    private static ParticleCurve<Vector4> ReadVector4(BinTreeProperty? property, Vector4 fallback) =>
        ReadCurve(property, fallback, (x,y) => x*y, "VfxAnimatedColor");

    private static ParticleCurve<T> ReadCurve<T>(BinTreeProperty? property, T fallback,
        Func<T,T,T> multiply, string scaledType)
    {
        if (property is BinTreeOptional optional) property = optional.Value;
        if (property is not BinTreeStruct holder)
            return new(property == null ? fallback : Scalar(property, fallback));
        var constant = Find(holder.Properties, "constantValue") is {} c ? Scalar(c, fallback) : fallback;
        var dynamics = FirstStruct(Find(holder.Properties, "dynamics")) ?? holder;
        var fields = dynamics.Properties;
        // Probability keyTimes/keyValues belong to a separate distribution, not the time curve.
        var values = Find(fields,"values","keyValues") is {} v ? Collect<T>(v).ToArray() : [];
        var times = Find(fields,"times","keyTimes") is {} t ? Collect<float>(t).ToArray() : [];
        bool scaled = dynamics.ClassHash == Fnv1a.HashLower(scaledType);
        if (scaled)
            for (int i=0; i<values.Length; i++) values[i] = multiply(values[i], constant);
        return new(values.Length == 1 ? values[0] : constant, PairKeys(times,values))
        {
            Probabilities = !scaled && Find(fields,"probabilityTables") is BinTreeContainer tables
                ? tables.Elements.Select(table => ReadFloat(table,1)).ToArray() : []
        };
    }

    private static Vector2 ReadVector2(BinTreeProperty? property, Vector2 fallback) =>
        property is null ? fallback : Scalar(property, fallback);

    private static IReadOnlyList<ParticleKey<T>> PairKeys<T>(float[] times, T[] values)
    {
        if (values.Length < 2) return [];
        var count = Math.Min(times.Length, values.Length);
        if (count < 2)
        {
            return values.Select((value, index) => new ParticleKey<T>((float)index / (values.Length - 1), value)).ToArray();
        }

        return Enumerable.Range(0, count)
            .Select(index => new ParticleKey<T>(times[index], values[index]))
            .OrderBy(key => key.Time)
            .ToArray();
    }

    private static IEnumerable<T> Collect<T>(BinTreeProperty property)
    {
        if (TryScalar<T>(property, out var value)) yield return value;
        if (property is BinTreeStruct structure)
            foreach (var child in structure.Properties.Values)
                foreach (var item in Collect<T>(child)) yield return item;
        if (property is BinTreeContainer container)
            foreach (var child in container.Elements)
                foreach (var item in Collect<T>(child)) yield return item;
        if (property is BinTreeOptional optional && optional.Value is not null)
            foreach (var item in Collect<T>(optional.Value)) yield return item;
    }

    private static IEnumerable<BinTreeStruct> EnumerateStructs(BinTreeProperty property)
    {
        if (property is BinTreeStruct structure)
        {
            yield return structure;
            foreach (var child in structure.Properties.Values)
                foreach (var nested in EnumerateStructs(child)) yield return nested;
        }
        else if (property is BinTreeContainer container)
        {
            foreach (var child in container.Elements)
                foreach (var nested in EnumerateStructs(child)) yield return nested;
        }
        else if (property is BinTreeOptional optional && optional.Value is not null)
        {
            foreach (var nested in EnumerateStructs(optional.Value)) yield return nested;
        }
    }

    private static BinTreeProperty? Find(Dictionary<uint, BinTreeProperty> properties, params string[] names)
    {
        foreach (var name in names)
        {
            var hash = Fnv1a.HashLower(name);
            if (!properties.TryGetValue(hash, out var property)) continue;
            if (properties is EmitterFields source) source.Unread.Remove(hash);
            return property;
        }
        return null;
    }

    private static BinTreeProperty? FindNested(BinTreeProperty property, params string[] names)
    {
        if (property is BinTreeStruct structure)
        {
            var direct = Find(structure.Properties, names);
            if (direct is not null) return direct;
            foreach (var child in structure.Properties.Values)
                if (FindNested(child, names) is { } result) return result;
        }
        if (property is BinTreeOptional optional && optional.Value is not null)
            return FindNested(optional.Value, names);
        return null;
    }

    private static T Scalar<T>(BinTreeProperty property, T fallback) => TryScalar<T>(property, out var value) ? value : fallback;

    private static bool TryScalar<T>(BinTreeProperty property, out T value)
    {
        var valueProperty = property.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (valueProperty?.GetValue(property) is T typed)
        {
            value = typed;
            return true;
        }
        value = default!;
        return false;
    }

    private static string? ReadString(BinTreeProperty? property) => property is null ? null : Scalar<string?>(property, null);
    private static bool ReadBool(BinTreeProperty? property, bool fallback) => property is null ? fallback : Scalar(property, fallback);
    private static int ReadInt(BinTreeProperty? property, int fallback)
    {
        if (property is null) return fallback;
        var raw = property.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)?.GetValue(property);
        return raw is IConvertible convertible ? convertible.ToInt32(null) : fallback;
    }
}
