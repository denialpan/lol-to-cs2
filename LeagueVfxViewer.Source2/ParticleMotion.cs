using System.Numerics;

namespace LeagueVfxViewer.Source2;

internal static class ParticleMotion
{
    internal const string Initializer = """
        { _class = "C_INIT_InitVec" m_nOutputField = 9 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_bNormalizedOutput = false m_bWritePreviousPosition = false
          m_InputValue = { m_nType = "PVEC_TYPE_PARTICLE_VECTOR" m_nVectorAttribute = 0 } }
        """;

    internal static string StreakOperators(string movement, IReadOnlyList<(float Time, Vector3 Size)> keys, bool randomHeight, float stretch)
    {
        // With delta-time correction, Source multiplies trail length (10) by
        // speed. Divide the authored full length by speed to keep its size
        // independent of damping. Previous position supplies the direction.
        var length = Sprite.AgeCurve(keys.Select(k => (k.Time, 2 * Math.Abs(k.Size.Y))).ToArray());
        // Trail length is multiplied by speed by the renderer. Cap the divisor
        // at 1/stretch to obtain fullLength * max(1, speed * stretch).
        var speed = stretch > 0 ? FormattableString.Invariant($$"""
            { m_nType = "PF_TYPE_PARTICLE_SPEED" m_nMapType = "PF_MAP_TYPE_REMAP"
              m_nInputMode = "PF_INPUT_MODE_CLAMPED" m_flInput0 = 0 m_flInput1 = {{1 / stretch:R}}
              m_flOutput0 = 0 m_flOutput1 = {{1 / stretch:R}} }
            """) : """{ m_nType = "PF_TYPE_PARTICLE_SPEED" }""";
        return $$"""
            {{movement}},
            {
                _class = "C_OP_SetAttributeToScalarExpression"
                m_nOutputField = 10
                m_nExpression = "SCALAR_EXPRESSION_DIVIDE"
                m_flInput1 = {{length}}
                m_flInput2 = {{speed}}
                m_nSetMethod = "{{(randomHeight ? "PARTICLE_SET_SCALE_INITIAL_VALUE" : "PARTICLE_SET_REPLACE_VALUE")}}"
            }
            """;
    }
}
