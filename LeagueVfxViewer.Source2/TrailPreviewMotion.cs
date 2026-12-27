namespace LeagueVfxViewer.Source2;

// Drive the parent only. Child layers inherit CP0 and keep their own
// emission history, including the wake distance stored in CP3 and CP4.
public sealed record TrailPreviewMotion(bool Square, float Radius, float DegreesPerSecond)
{
    public bool? YForward { get; init; }

    public float TravelSpeed(float scale, float duration) =>
        (Square ? 8 : MathF.Tau) * Radius * scale * DegreesPerSecond / (360 * duration);

    public string Operators(float scale, float duration)
    {
        var radius = Radius * scale;
        var speed = DegreesPerSecond / duration;
        if (!float.IsFinite(radius) || radius <= 0 || !float.IsFinite(speed) || speed <= 0)
            throw new ArgumentException("Trail preview radius and speed must be positive and finite.");

        string driver;
        if (Square)
        {
            // CP5.x is elapsed time within one lap. Start halfway along +X,
            // with constant linear speed and a quarter lap on each side.
            var period = 360f / speed;
            const string phase = "m_nType = \"PF_TYPE_CONTROL_POINT_COMPONENT\" m_nControlPoint = 5 m_nVectorComponent = 0";
            string Coordinate(int a, int b, int c, int d, int e) => Sprite.Curve(
                [(0, a * radius), (period / 8, b * radius), (3 * period / 8, c * radius),
                 (5 * period / 8, d * radius), (7 * period / 8, e * radius), (period, a * radius)], phase);
            driver = FormattableString.Invariant($$"""
                { _class = "C_OP_SetControlPointFieldToScalarExpression"
                  m_nOutputCP = 5 m_nOutVectorField = 0 m_nExpression = "SCALAR_EXPRESSION_MOD"
                  m_flInput1 = { m_nType = "PF_TYPE_COLLECTION_AGE" } m_flInput2 = {{period:R}} },
                { _class = "C_OP_SetControlPointToVectorExpression" m_nOutputCP = 0
                  m_nExpression = "VECTOR_EXPRESSION_INPUT_1" m_bNormalizedOutput = false
                  m_vInput1 = { m_nType = "PVEC_TYPE_FLOAT_COMPONENTS"
                    m_FloatComponentX = {{Coordinate(1, 1, -1, -1, 1)}}
                    m_FloatComponentY = {{Coordinate(0, 1, 1, -1, -1)}}
                    m_FloatComponentZ = 0 } }
                """);
        }
        else
        {
            // Rotate an independent frame about world Z. Never feed the moving
            // CP0 back into its own origin.
            driver = FormattableString.Invariant($$"""
                { _class = "C_OP_SetControlPointPositions" m_bUseWorldLocation = true m_bSetOnce = true
                  m_nCP1 = 5 m_vecCP1Pos = [ 0, 0, 0 ] m_nCP2 = -1 m_nCP3 = -1 m_nCP4 = -1 },
                { _class = "C_OP_SetControlPointRotation" m_nCP = 5 m_nLocalCP = -1
                  m_vecRotAxis = [ 0, 0, 1 ] m_flRotRate = {{speed:R}} },
                { _class = "C_OP_SetControlPointToVectorExpression" m_nOutputCP = 0
                  m_nExpression = "VECTOR_EXPRESSION_INPUT_1" m_bNormalizedOutput = false
                  m_vInput1 = { m_nType = "PVEC_TYPE_CP_RELATIVE_POSITION" m_nControlPoint = 5
                    m_vCPRelativePosition = [ {{radius:R}}, 0, 0 ] } }
                """);
        }
        return $$"""
            m_PreEmissionOperators = [
                {{driver}},
                { _class = "C_OP_SetControlPointOrientationToCPVelocity" m_nCPInput = 0 m_nCPOutput = 0 }
            ]
            """;
    }
}
