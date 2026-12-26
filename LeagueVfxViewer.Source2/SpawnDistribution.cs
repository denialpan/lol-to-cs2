using System.Globalization;
using System.Numerics;

namespace LeagueVfxViewer.Source2;

public enum SpawnGeometry { Box, Ring, Sphere, Cone }

// All ranges use Source 2 axes. Radial speed follows the sampled spawn direction.
public sealed record SpawnDistribution(SpawnGeometry Geometry, Vector3 PositionMin, Vector3 PositionMax,
    Vector3 VelocityMin, Vector3 VelocityMax, float RadiusMin, float RadiusMax, float SpeedMin, float SpeedMax)
{
    // Source axes in degrees: X roll, Y pitch, Z yaw.
    public (Vector3 Min, Vector3 Max)? RingAngles { get; init; }
    public bool FromLiveParent { get; init; }
    public int ParticlesPerOrbit { get; init; }
    public float ConeAngle { get; init; }
    public bool WorldAxes { get; init; }
    internal string VelocityFrame => WorldAxes ? " m_nControlPointNumber = 2" : "";
    // The cone initializer uses transform forward. Place a private point at
    // CP0 and pitch its forward axis from Source +X to +Z.
    internal string PreEmission(bool stationaryAxis, bool flatRing)
    {
        var setup = new List<string>();
        if (Geometry == SpawnGeometry.Cone) setup.Add("""
            { _class = "C_OP_SetControlPointPositions" m_nHeadLocation = 0
              m_nCP1 = 1 m_vecCP1Pos = [ 0, 0, 0 ] m_nCP2 = -1 m_nCP3 = -1 m_nCP4 = -1 },
            { _class = "C_OP_SetControlPointOrientation" m_nHeadLocation = 0 m_nCP = 1
              m_vecRotation = [ -90, 0, 0 ] m_bRandomize = false }
        """);
        // VelocityRandom accepts speeds in a control point's coordinate system.
        // Give it identity axes without changing the caller's CP0 or the cone CP1.
        if (WorldAxes && (stationaryAxis || (!PlanarBurst(flatRing) && (VelocityMin != Vector3.Zero || VelocityMax != Vector3.Zero))))
            setup.Add("""
                { _class = "C_OP_SetControlPointOrientation" m_nCP = 2 m_nHeadLocation = 0
                  m_bUseWorldLocation = true m_vecRotation = [ 0, 0, 0 ] m_bRandomize = false }
                """);
        return setup.Count == 0 ? "" : "m_PreEmissionOperators = [\n" + string.Join(",\n", setup) + "\n    ]\n    ";
    }

    public bool IsFinite => float.IsFinite(ConeAngle) && float.IsFinite(PositionMin.LengthSquared() + PositionMax.LengthSquared() +
        VelocityMin.LengthSquared() + VelocityMax.LengthSquared()) &&
        float.IsFinite(RadiusMin + RadiusMax) && float.IsFinite(SpeedMin + SpeedMax);

    public (Vector3 Position, Vector3 Velocity) Sample(Random random, int index = 0)
    {
        // Fixed bounds should not advance the random sequence. A point burst
        // samples its azimuth, then launch speed, just like the League emitter.
        float Pick(float min, float max) => min == max ? min : float.Lerp(min, max, random.NextSingle());
        Vector3 Range(Vector3 min, Vector3 max) => new(Pick(min.X, max.X), Pick(min.Y, max.Y), Pick(min.Z, max.Z));
        var position = Range(PositionMin, PositionMax);
        var velocity = Range(VelocityMin, VelocityMax);
        if (Geometry != SpawnGeometry.Box)
        {
            var angle = ParticlesPerOrbit > 0 ? MathF.Tau * index / ParticlesPerOrbit : random.NextSingle() * MathF.Tau;
            var z = Geometry == SpawnGeometry.Cone ? MathF.Cos(Pick(0, ConeAngle) * MathF.PI / 180) :
                Geometry == SpawnGeometry.Sphere ? Pick(-1, 1) : 0;
            var xy = MathF.Sqrt(1 - z*z);
            var direction = new Vector3(xy * MathF.Cos(angle), xy * MathF.Sin(angle), z);
            if (RingAngles is {} angles)
            {
                var r = Range(angles.Min, angles.Max) * (MathF.PI / 180);
                var rotation = Matrix4x4.CreateRotationX(r.X) * Matrix4x4.CreateRotationY(r.Y) * Matrix4x4.CreateRotationZ(r.Z);
                direction = Vector3.TransformNormal(direction, rotation);
            }
            position += direction * Pick(RadiusMin, RadiusMax);
            velocity += direction * Pick(SpeedMin, SpeedMax);
        }
        return (position, velocity);
    }

    private bool PlanarBurst(bool flatRing) => RingAngles == null && Geometry == SpawnGeometry.Ring && (flatRing ||
        (RadiusMin == 0 && RadiusMax == 0 && (SpeedMin != 0 || SpeedMax != 0)));

    internal string Initializers(bool flatRing = false, bool local = false, string? parentEvent = null)
    {
        static string V(Vector3 v) => FormattableString.Invariant($"[ {v.X:R}, {v.Y:R}, {v.Z:R} ]");
        var parts = new List<string>();
        // A point rotated through 360 degrees has no ring offset from which
        // to derive a direction. Sample a planar direction and apply both
        // radial speed and lift in the same velocity initializer.
        var planarBurst = PlanarBurst(flatRing);
        switch (Geometry)
        {
            case SpawnGeometry.Cone:
                parts.Add(FormattableString.Invariant($$"""
                    { _class = "C_INIT_CreateWithinCone"
                      m_TransformInput = { m_nType = "PT_TYPE_CONTROL_POINT" m_nControlPoint = 1 m_bUseOrientation = true }
                      m_flInnerAngle = 0 m_flOuterAngle = {{ConeAngle:R}}
                      m_flOffset = {{RadiusMax:R}} m_bCollapseOffset = false
                      m_flSpeed = {{Sprite.UniformInput(SpeedMin, SpeedMax, 23)}} }
                    """));
                break;
            case SpawnGeometry.Ring when planarBurst:
                var worldFrame = WorldAxes ? """
                    m_bLocalCoords = false m_TransformInput = { m_nType = "PT_TYPE_CONTROL_POINT" m_nControlPoint = 0 m_bUseOrientation = false }
                    """ : "";
                parts.Add(FormattableString.Invariant($$"""
                    {
                                _class = "C_INIT_CreateWithinSphereTransform"
                                {{worldFrame}}
                                m_fRadiusMin = {{(flatRing ? RadiusMin : .001f):R}}
                                m_fRadiusMax = {{(flatRing ? RadiusMax : .001f):R}}
                                m_vecDistanceBias = [ 1, 1, 0 ]
                                m_fSpeedMin = {{SpeedMin:R}}
                                m_fSpeedMax = {{SpeedMax:R}}
                                m_fSpeedRandExp = 1
                                m_LocalCoordinateSystemSpeedMin = {{V(VelocityMin)}}
                                m_LocalCoordinateSystemSpeedMax = {{V(VelocityMax)}}
                            }
                    """));
                break;
            case SpawnGeometry.Ring:
                var orientation = RingAngles is {} angles ? $$"""
                    m_bXYVelocityOnly = false
                                m_flRoll = {{Sprite.UniformInput(angles.Min.X, angles.Max.X, 31)}}
                                m_flPitch = {{Sprite.UniformInput(angles.Min.Y, angles.Max.Y, 32)}}
                                m_flYaw = {{Sprite.UniformInput(angles.Min.Z, angles.Max.Z, 33)}}
                    """ : "m_bXYVelocityOnly = true";
                var radius = RadiusMin == RadiusMax ? RadiusMax.ToString("R", CultureInfo.InvariantCulture) :
                    FormattableString.Invariant($$"""{ m_nType = "PF_TYPE_RANDOM_UNIFORM" m_flRandomMin = {{RadiusMin:R}} m_flRandomMax = {{RadiusMax:R}} }""");
                parts.Add(FormattableString.Invariant($$"""
                    {
                                _class = "C_INIT_RingWave"
                                {{(ParticlesPerOrbit > 0 ? $"m_bEvenDistribution = true m_flParticlesPerOrbit = {ParticlesPerOrbit}" : "m_bEvenDistribution = false")}}
                                {{orientation}}
                                m_flThickness = 0
                                m_flInitialRadius = {{radius}}
                                m_flInitialSpeedMin = {{SpeedMin:R}}
                                m_flInitialSpeedMax = {{SpeedMax:R}}
                            }
                    """));
                break;
            case SpawnGeometry.Sphere:
                parts.Add(FormattableString.Invariant($$"""
                    {
                                _class = "C_INIT_CreateWithinSphereTransform"
                                m_fRadiusMin = {{RadiusMin:R}}
                                m_fRadiusMax = {{RadiusMax:R}}
                                m_fSpeedMin = {{SpeedMin:R}}
                                m_fSpeedMax = {{SpeedMax:R}}
                            }
                    """));
                break;
            default:
                if (FromLiveParent || parentEvent != null)
                {
                    parts.Add(FromLiveParent
                        ? """{ _class = "C_INIT_CreateFromParentParticles" m_flVelocityScale = 0 m_bRandomDistribution = false m_bSubFrame = true }"""
                        : $$"""{ _class = "C_INIT_InitFromParentKilled" m_nAttributeToCopy = 0 m_nEventType = "{{parentEvent}}" }""");
                    if (PositionMin != Vector3.Zero || PositionMax != Vector3.Zero)
                        parts.Add($$"""{ _class = "C_INIT_PositionOffset" m_OffsetMin = {{V(PositionMin)}} m_OffsetMax = {{V(PositionMax)}} }""");
                    break;
                }
                var frame = local ? " m_bLocalSpace = true m_nControlPointNumber = 0" :
                    WorldAxes ? " m_bLocalSpace = false m_nControlPointNumber = 0" : "";
                parts.Add($$"""{ _class = "C_INIT_CreateWithinBox" m_vecMin = {{V(PositionMin)}} m_vecMax = {{V(PositionMax)}}{{frame}} }""");
                break;
        }
        if (Geometry != SpawnGeometry.Box && (PositionMin != Vector3.Zero || PositionMax != Vector3.Zero))
            parts.Add($$"""{ _class = "C_INIT_PositionOffset" m_OffsetMin = {{V(PositionMin)}} m_OffsetMax = {{V(PositionMax)}}{{(local ? " m_bLocalCoords = true" : WorldAxes ? " m_bLocalCoords = false" : "")}} }""");
        if (!planarBurst && (VelocityMin != Vector3.Zero || VelocityMax != Vector3.Zero))
            parts.Add($$"""
                {
                            _class = "C_INIT_VelocityRandom"{{VelocityFrame}}
                            m_LocalCoordinateSystemSpeedMin = {{V(VelocityMin)}}
                            m_LocalCoordinateSystemSpeedMax = {{V(VelocityMax)}}
                        }
                """);
        return string.Join(",\n            ", parts);
    }
}
