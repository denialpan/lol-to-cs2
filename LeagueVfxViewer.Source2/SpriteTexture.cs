using System.Numerics;

namespace LeagueVfxViewer.Source2;

public sealed record SpriteTexture(string Path, Vector2 Scale, Vector2 Offset, float Rotation,
    bool AnimateU, bool AnimateV, bool AnimateRotation, bool Clamp)
{
    internal string Fields(bool multiply, bool alphaInRgb = false)
    {
        const string age = "SPRITECARD_TEXTURE_PP_SCALE_PARTICLE_AGE";
        const string none = "SPRITECARD_TEXTURE_PP_SCALE_NONE";
        return FormattableString.Invariant($$"""
            {
                            m_hTexture = resource:"{{Path}}"
                            m_bEnabled = true
                            m_nTextureChannels = "SPRITECARD_TEXTURE_CHANNEL_MIX_{{(alphaInRgb ? "RGB" : "RGBA")}}"
                            {{(multiply ? "m_nTextureBlendMode = \"SPRITECARD_TEXTURE_BLEND_MULTIPLY\" m_flTextureBlend = 1" : "")}}
                            m_TextureControls = {
                                m_flFinalTextureScaleU = {{Scale.X:R}}
                                m_flFinalTextureScaleV = {{Scale.Y:R}}
                                m_flFinalTextureOffsetU = {{Offset.X:R}}
                                m_flFinalTextureOffsetV = {{Offset.Y:R}}
                                m_flFinalTextureUVRotation = {{Rotation:R}}
                                m_nPerParticleOffsetU = "{{(AnimateU ? age : none)}}"
                                m_nPerParticleOffsetV = "{{(AnimateV ? age : none)}}"
                                m_nPerParticleRotation = "{{(AnimateRotation ? age : none)}}"
                                m_bClampUVs = {{(Clamp ? "true" : "false")}}
                            }
                        }
            """);
    }
}
