namespace LeagueVfxViewer.Source2;

public enum TrailBlendMode { Original, Lighten, ReducedAccumulation }
public enum TrailOrientation { Original, CameraFacing, WorldAligned }

public sealed partial record Sprite
{
    public TrailBlendMode TrailBlend { get; init; }
    public bool NarrowTrailTurns { get; init; }
    private bool TrackTurns => Ribbon && NarrowTrailTurns && !Spawn.FromLiveParent;

    private string OutputBlend => Ribbon && TrailBlend == TrailBlendMode.Lighten
        ? "LIGHTEN" : Premultiplied ? "BLEND_ADD" : Additive ? "ADD" : "ALPHA";

    // Estimate two overlapping draws without modifying the lifetime fade.
    private string TrailAlphaScale => Ribbon && TrailBlend == TrailBlendMode.ReducedAccumulation
        ? " m_flAlphaScale = 0.5" : "";

    public float RibbonTravelSpeed { get; init; }
    private bool TrackRibbonCutoff => Ribbon && !Spawn.FromLiveParent && RibbonCutoff > 0 && RibbonSmoothing != 2;

    // Let the rope renderer integrate length across joints. A scalar coordinate
    // sampled independently at each birth can restart the pattern per segment.
    private string RibbonCoordinates()
    {
        if (RibbonRepeat <= 0) return "";
        var scroll = RibbonWake && !Spawn.FromLiveParent
            ? (RibbonSmoothing == 2 ? 1 : -1) * RibbonTravelSpeed / RibbonRepeat : 0;
        return FormattableString.Invariant($$"""
            m_bUseScalarForTextureCoordinate = false
            m_flTextureVWorldSize = {{RibbonRepeat:R}}
            m_flTextureVScrollRate = {{scroll:R}}
            m_bClampV = false
            """);
    }

    // CP3 stores the last position. CP4.x accumulates distance, CP4.y holds
    // this update's increment. Initialize once to avoid a jump from world zero.
    private string RibbonTracking()
    {
        if (!TrackTurns && !TrackRibbonCutoff) return "";
        var steps = new List<string> { StartTracking };
        if (TrackRibbonCutoff) steps.Add(RibbonDistance);
        if (TrackTurns) steps.Add(RibbonTurn);
        steps.Add(SavePosition);
        return string.Join(",\n", steps);
    }

    private const string StartTracking = """
        { _class = "C_OP_SetControlPointPositions" m_nHeadLocation = 0 m_bSetOnce = true
          m_nCP1 = 3 m_vecCP1Pos = [ 0, 0, 0 ] m_nCP2 = -1 m_nCP3 = -1 m_nCP4 = -1 }
        """;
    private const string RibbonDistance = """
        { _class = "C_OP_SetControlPointPositions" m_bUseWorldLocation = true m_bSetOnce = true
          m_nCP1 = 4 m_vecCP1Pos = [ 0, 0, 0 ] m_nCP2 = -1 m_nCP3 = -1 m_nCP4 = -1 },
        { _class = "C_OP_SetControlPointFieldFromVectorExpression"
          m_nExpression = "VECTOR_FLOAT_EXPRESSION_DISTANCE" m_nOutputCP = 4 m_nOutVectorField = 1
          m_vecInput1 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 0 m_vCPValueScale = [ 1, 1, 1 ] }
          m_vecInput2 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 3 m_vCPValueScale = [ 1, 1, 1 ] } },
        { _class = "C_OP_SetControlPointFieldToScalarExpression"
          m_nExpression = "SCALAR_EXPRESSION_ADD" m_nOutputCP = 4 m_nOutVectorField = 0
          m_flInput1 = { m_nType = "PF_TYPE_CONTROL_POINT_COMPONENT" m_nControlPoint = 4 m_nVectorComponent = 0 }
          m_flInput2 = { m_nType = "PF_TYPE_CONTROL_POINT_COMPONENT" m_nControlPoint = 4 m_nVectorComponent = 1 } }
        """;
    private const string SavePosition = """
        { _class = "C_OP_SetControlPointPositions" m_nHeadLocation = 0
          m_nCP1 = 3 m_vecCP1Pos = [ 0, 0, 0 ] m_nCP2 = -1 m_nCP3 = -1 m_nCP4 = -1 }
        """;

    // Compare current CP0 movement with a smoothed heading before updating it.
    // Unit directions are distance 1 apart at 60 degrees, sqrt(2) at 90.
    // A zero direction at startup or a stop also gives at most 1.
    private const string RibbonTurn = """
        { _class = "C_OP_SetControlPointToVectorExpression" m_nOutputCP = 6
          m_nExpression = "VECTOR_EXPRESSION_SUBTRACT" m_bNormalizedOutput = true
          m_vInput1 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 0 m_vCPValueScale = [ 1, 1, 1 ] }
          m_vInput2 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 3 m_vCPValueScale = [ 1, 1, 1 ] } },
        { _class = "C_OP_SetControlPointFieldFromVectorExpression" m_nOutputCP = 8 m_nOutVectorField = 0
          m_nExpression = "VECTOR_FLOAT_EXPRESSION_DISTANCE"
          m_vecInput1 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 6 m_vCPValueScale = [ 1, 1, 1 ] }
          m_vecInput2 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 7 m_vCPValueScale = [ 1, 1, 1 ] } },
        { _class = "C_OP_SetControlPointToVectorExpression" m_nOutputCP = 7
          m_nExpression = "VECTOR_EXPRESSION_LERP" m_flLerp = 0.25 m_bNormalizedOutput = false
          m_vInput1 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 7 m_vCPValueScale = [ 1, 1, 1 ] }
          m_vInput2 = { m_nType = "PVEC_TYPE_CP_VALUE" m_nControlPoint = 6 m_vCPValueScale = [ 1, 1, 1 ] } }
        """;

    // Apply once at birth, leaving the radius-over-life operator intact.
    private const string TurnWidth = """
        { _class = "C_INIT_InitFloat" m_nOutputField = 3 m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
          m_InputValue = { m_nType = "PF_TYPE_CONTROL_POINT_COMPONENT" m_nControlPoint = 8 m_nVectorComponent = 0
            m_nMapType = "PF_MAP_TYPE_REMAP" m_nInputMode = "PF_INPUT_MODE_CLAMPED"
            m_flInput0 = 1 m_flInput1 = 1.414214 m_flOutput0 = 1 m_flOutput1 = 0.65 } }
        """;

    // Scalar 10 is reserved for the cutoff calculation, never texture placement.
    private const string RibbonBirth = """
        { _class = "C_INIT_InitFloat" m_nOutputField = 10 m_nSetMethod = "PARTICLE_SET_REPLACE_VALUE"
          m_InputValue = { m_nType = "PF_TYPE_CONTROL_POINT_COMPONENT" m_nControlPoint = 4 m_nVectorComponent = 0 } }
        """;

    // Limit the tail using distance since birth. Mode 2 cuts the opposite end,
    // which cannot be inferred from the current emitter position.
    private string RibbonFade() => FormattableString.Invariant($$"""
        { _class = "C_OP_SetAttributeToScalarExpression" m_nExpression = "SCALAR_EXPRESSION_SUBTRACT"
          m_nOutputField = 7 m_nSetMethod = "PARTICLE_SET_SCALE_CURRENT_VALUE"
          m_flInput1 = { m_nType = "PF_TYPE_CONTROL_POINT_COMPONENT" m_nControlPoint = 4 m_nVectorComponent = 0 }
          m_flInput2 = { m_nType = "PF_TYPE_PARTICLE_FLOAT" m_nScalarAttribute = 10 }
          m_flOutputRemap = { m_nMapType = "PF_MAP_TYPE_REMAP" m_nInputMode = "PF_INPUT_MODE_CLAMPED"
            m_flInput0 = {{RibbonCutoff * .99f:R}} m_flInput1 = {{RibbonCutoff:R}} m_flOutput0 = 1 m_flOutput1 = 0 } }
        """);
}
