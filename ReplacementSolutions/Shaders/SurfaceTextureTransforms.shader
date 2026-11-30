Shader "Hidden/ReplacementSolutions/SurfaceTextureTransforms"
{
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
        _DestinationTex ("Destination", 2D) = "black" {}
        _Operation ("Operation", Float) = 0
    }

    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            sampler2D _DestinationTex;
            float _Operation;

            float4 frag(v2f_img input) : SV_Target
            {
                float4 source = tex2D(_MainTex, input.uv);
                if (_Operation < 0.5)
                {
                    // The source is sampled in linear space, while the
                    // discovered channel relation is defined for the 8-bit
                    // texture values. Restore the encoded RGB values before
                    // decoding the normal.
                    float3 encoded = LinearToGammaSpace(source.rgb);
                    // G/B contain the standard OpenGL Y/Z components. R is
                    // a projection of X/Z used by the source texture:
                    // r = -0.489 * x + 0.805 * z.
                    float y = encoded.g * 2.0 - 1.0;
                    float z = encoded.b * 2.0 - 1.0;
                    float r = encoded.r * 2.0 - 1.0;
                    float x = (0.805 * z - r) / 0.489;
                    float3 normal = normalize(float3(x, y, z));
                    float encodedX = normal.x * 0.5 + 0.5;
                    float encodedY = normal.y * 0.5 + 0.5;
                    return float4(1.0, encodedY, encodedY, encodedX);
                }

                float4 destination = tex2D(_DestinationTex, input.uv);
                return float4(destination.rgb, source.a);
            }
            ENDCG
        }
    }
}
