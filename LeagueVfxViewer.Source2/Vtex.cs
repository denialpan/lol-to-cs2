namespace LeagueVfxViewer.Source2;

public static class Vtex
{
    public const int MaxDimension = 2048;
    public const int MaxAtlasDimension = 4096;

    public static string FromPng(string resourcePath, bool linear = false, bool atlas = false) => $$"""
        <!-- dmx encoding keyvalues2_noids 1 format vtex 1 -->
        "CDmeVtex"
        {
            "m_inputTextureArray" "element_array"
            [
                "CDmeInputTexture"
                {
                    "m_name" "string" "InputTexture0"
                    "m_fileName" "string" "{{resourcePath}}"
                    "m_colorSpace" "string" "{{(linear ? "linear" : "srgb")}}"
                    "m_typeString" "string" "2D"
                    "m_imageProcessorArray" "element_array"
                    [
                        "CDmeImageProcessor"
                        {
                            "m_algorithm" "string" "None"
                            "m_stringArg" "string" ""
                            "m_vFloat4Arg" "vector4" "0 0 0 0"
                        }
                    ]
                }
            ]
            "m_outputTypeString" "string" "2D"
            "m_outputFormat" "string" "DXT5"
            "m_outputClearColor" "vector4" "0 0 0 0"
            "m_nOutputMinDimension" "int" "0"
            "m_nOutputMaxDimension" "int" "{{(atlas ? MaxAtlasDimension : MaxDimension)}}"
            "m_textureOutputChannelArray" "element_array"
            [
                "CDmeTextureOutputChannel"
                {
                    "m_inputTextureArray" "string_array"
                    [
                        "InputTexture0"
                    ]
                    "m_srcChannels" "string" "rgba"
                    "m_dstChannels" "string" "rgba"
                    "m_mipAlgorithm" "CDmeImageProcessor"
                    {
                        "m_algorithm" "string" "Box"
                        "m_stringArg" "string" ""
                        "m_vFloat4Arg" "vector4" "0 0 0 0"
                    }
                    "m_outputColorSpace" "string" "{{(linear ? "linear" : "srgb")}}"
                }
            ]
            "m_vClamp" "vector3" "0 0 0"
            "m_bNoLod" "bool" "0"
        }
        """;
}
