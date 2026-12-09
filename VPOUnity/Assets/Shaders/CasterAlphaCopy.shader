// Copies one mip of a texture's alpha into a mip of a CasterAlphaArray slice,
// rescaled to the slice; drawn as one fullscreen triangle.
Shader "Hidden/VPO/CasterAlphaCopy"
{
	SubShader
	{
		Pass
		{
			ZTest Always
			ZWrite Off
			Cull Off

			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma target 4.5
			#include "UnityCG.cginc"

			sampler2D _VPOSource;
			float _VPOSourceMip;

			struct Varyings
			{
				float4 position : SV_POSITION;
				float2 uv : TEXCOORD0;
			};

			Varyings vert(uint vertexID : SV_VertexID)
			{
				Varyings output;
				float2 uv = float2((vertexID << 1) & 2, vertexID & 2);
				output.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
				#if UNITY_UV_STARTS_AT_TOP
					uv.y = 1.0 - uv.y;
				#endif
				output.uv = uv;
				return output;
			}

			float4 frag(Varyings input) : SV_Target
			{
				return tex2Dlod(_VPOSource, float4(input.uv, 0.0, _VPOSourceMip)).a;
			}
			ENDCG
		}
	}
}
