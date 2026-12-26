namespace LeagueVfxViewer.Source2;

public sealed record RayAngleCurves(IReadOnlyList<(float Time, float Scale)> Pitch,
    IReadOnlyList<(float Time, float Scale)> Yaw)
{
    // Keep intermediate particle attributes and component-curve domains in
    // [0,1]. Signed degrees only enter the trigonometry at export time.
    private static float Unit(float angle, float min, float max) =>
        max == min ? 0 : (angle - min) / (max - min);

    // Store both sampled angles together. Separate draws for sin and cos
    // would combine unrelated angles, filling gaps in the distribution.
    internal string Initializers()
    {
        static string Draw(IReadOnlyList<(float Time, float Scale)> curve, int seed)
        {
            var min = curve.Min(k => k.Scale);
            var max = curve.Max(k => k.Scale);
            if (min == max) return Sprite.UniformInput(0, 0, seed);
            var normalized = curve.Select(k => (k.Time, Unit(k.Scale, min, max))).ToArray();
            return Sprite.Curve(normalized, $"m_nType = \"PF_TYPE_RANDOM_UNIFORM\" m_flRandomMin = 0 m_flRandomMax = 1 m_nRandomSeed = {seed}");
        }

        // League's local +Z after pitch and yaw, converted to Source Z-up,
        // is (cos(p) sin(y), -cos(p) cos(y), -sin(p)).
        var horizontal = Component(Pitch, 0, MathF.Cos);
        return $$"""
            { _class = "C_INIT_InitVec" m_nOutputField = 9 m_bNormalizedOutput = false
              m_bWritePreviousPosition = false m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
              m_InputValue = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Draw(Pitch, 14)}}
                m_FloatComponentY = {{Draw(Yaw, 15)}}
                m_FloatComponentZ = { m_nType = "PF_TYPE_LITERAL" m_flLiteralValue = 0 } } },
            { _class = "C_INIT_SetVectorAttributeToVectorExpression" m_nOutputField = 21
              m_nExpression = "VECTOR_EXPRESSION_MUL" m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
              m_bNormalizedOutput = true
              m_vInput1 = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{horizontal}}
                m_FloatComponentY = {{horizontal}}
                m_FloatComponentZ = {{Component(Pitch, 0, a => -MathF.Sin(a))}} }
              m_vInput2 = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                m_FloatComponentX = {{Component(Yaw, 1, MathF.Sin)}}
                m_FloatComponentY = {{Component(Yaw, 1, a => -MathF.Cos(a))}}
                m_FloatComponentZ = { m_nType = "PF_TYPE_LITERAL" m_flLiteralValue = 1 } } }
            """;
    }

    private static string Component(IReadOnlyList<(float Time, float Scale)> curve, int channel, Func<float, float> project)
    {
        // Tabulate in degrees, independently of how close the probability keys are.
        // Include every authored angle and keep interpolation well below one degree.
        var angles = curve.Select(k => k.Scale).Distinct().Order().ToArray();
        var keys = new List<(float Time, float Scale)>();
        void Add(float angle)
        {
            var t = Unit(angle, angles[0], angles[^1]);
            if (keys.Count == 0 || t > keys[^1].Time)
                keys.Add((t, project(angle * (MathF.PI / 180))));
        }
        Add(angles[0]);
        for (int i = 1; i < angles.Length; i++)
        {
            var steps = Math.Clamp((int)MathF.Ceiling((angles[i] - angles[i-1]) / 5), 1, 144);
            for (int j = 1; j < steps; j++) Add(float.Lerp(angles[i-1], angles[i], (float)j / steps));
            Add(angles[i]);
        }
        return Sprite.Curve(keys, $"m_nType = \"PF_TYPE_PARTICLE_VECTOR_COMPONENT\" m_nVectorAttribute = 9 m_nVectorComponent = {channel}");
    }
}
