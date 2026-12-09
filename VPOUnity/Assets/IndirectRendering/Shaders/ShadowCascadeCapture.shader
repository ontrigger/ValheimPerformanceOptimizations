// Copies Unity's directional cascade split spheres into a buffer the shadow cull
// compute kernels can read. Compute shaders do not receive the UnityShadows
// built-in constants, but a draw issued from the cascade-0 BeforeShadowMapPass
// command buffer does, and they already hold this frame's final values there.
Shader "Hidden/VPO/ShadowCascadeCapture"
{
	SubShader
	{
		Pass
		{
			ZTest Always
			ZWrite Off
			Cull Off
			// No ColorMask 0: on Vulkan Unity then drops the fragment shader,
			// buffer writes and all. The shadow pass has no color target, so
			// the output goes nowhere.

			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma target 4.5
			#include "UnityCG.cginc"

			RWStructuredBuffer<float4> _VPOShadowCascadeCapture : register(u1);

			// A small triangle around the viewport's center, drawn as three
			// vertices. A point would rasterize nowhere on Vulkan, which has no
			// point size without PSIZE. Every fragment writes the same values.
			float4 vert(uint vertexId : SV_VertexID) : SV_POSITION
			{
				const float extent = 0.01;
				float2 position = vertexId == 0 ? float2(-extent, -extent)
					: vertexId == 1 ? float2(3.0 * extent, -extent)
					: float2(-extent, 3.0 * extent);
				return float4(position, 0.5, 1.0);
			}

			float4 frag(float4 position : SV_POSITION) : SV_Target
			{
				// Never true, but it keeps the fragment shader: in a pass without
				// color targets Unity's Vulkan backend drops a fragment shader that
				// can't discard, buffer writes and all.
				if (position.x < 0.0)
				{
					discard;
				}

				[unroll]
				for (uint cascade = 0; cascade < 4; cascade++)
				{
					_VPOShadowCascadeCapture[cascade] = float4(
						unity_ShadowSplitSpheres[cascade].xyz,
						unity_ShadowSplitSqRadii[cascade]);
				}

				_VPOShadowCascadeCapture[4] = float4(1.0, 0.0, 0.0, 0.0);
				return 0.0;
			}
			ENDCG
		}
	}
}
