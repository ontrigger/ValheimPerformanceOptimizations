// Shadow caster for the indirect renderer's native multi-draws; see
// MultiDrawCasters, which picks the batches and their parameters, and
// VPOMultiDraw.cginc. Matches Unity's SHADOWS_DEPTH caster: normal offset and
// linear bias, used for sun cascades, spot lights and point cube faces. The
// casters of VPO/Piece, VPO/Standard and VPO/StaticRock differ only in
// culling, which the material sets, the ripple, read per batch, and the alpha
// test, which _VPO_ALPHATEST adds. A batch's VPO_FLAG_VEGETATION swaps the
// ripple for VPO/Vegetation's wind and push, so vegetation shares the other
// casters' multi-draws. Pass 1 draws the same geometry without the shadow
// biases into the camera's occluder depth; see IndirectRenderer.Occlusion.
Shader "Hidden/VPO/MultiDrawShadowCaster"
{
	Properties
	{
		_Cull ("Culling", Float) = 2
	}
	SubShader
	{
		CGINCLUDE
			#include "UnityCG.cginc"
			// ValheimShaderCommon.cginc's normal helpers use UnpackScaleNormal.
			#include "UnityStandardUtils.cginc"
			#include "ValheimShaderCommon.cginc"
			#include "ValheimVegetation.cginc"
			#include "Assets/IndirectRendering/Shaders/VPOMultiDraw.cginc"

			// See VPOShadowShift in VPOIndirect.cginc.
			float4 _VPOShadowLightOrigin;
			// The occluder depth pass's view-projection, with the GPU projection
			// for rendering into a texture.
			float4x4 _VPOOccluderViewProjection;

			// Batch flags; must match MultiDrawCasters.
			#define VPO_ALPHA_CLAMP_UV 1u
			#define VPO_ALPHA_NO_TEXTURE 2u
			#define VPO_ALPHA_VERTEX_ALPHA 4u
			#define VPO_ALPHA_INSTANCE_OVERRIDES 8u
			#define VPO_FLAG_VEGETATION 16u

			#if defined(_VPO_ALPHATEST)
				// The piece shaders' override flags and struct.
				#define VPO_OVERRIDE_COLOR 1u
				#define VPO_OVERRIDE_UV_OFFSET 4u

				struct VPOInstanceOverride
				{
					float4 color;
					float4 emissionColor;
					float4 uvOffset;
					float takingAshlandsDamage;
					uint flags;
					uint2 padding;
				};

				StructuredBuffer<VPOInstanceOverride> _VPOInstanceOverrides;
				// The albedo alpha, a slice per texture; see CasterAlphaArray.
				Texture2DArray<float> _VPOCasterAlpha;
				SamplerState sampler_trilinear_repeat;
			#endif

			struct Varyings
			{
				float4 position : SV_POSITION;
				#if defined(_VPO_ALPHATEST)
					float2 uv : TEXCOORD0;
					// The material or instance color's alpha times the vertex alpha.
					float alphaScale : TEXCOORD1;
					nointerpolation float alphaCutoff : TEXCOORD2;
					nointerpolation uint2 alphaSliceAndFlags : TEXCOORD3;
				#endif
			};

			// A vegetation batch's vertex parameters, in MultiDrawCasters' order.
			ValheimVegetationParameters VPOVegetationParameters(VPOMultiDrawCasterParameters batch)
			{
				ValheimVegetationParameters parameters;
				parameters.height = batch.vertex0.x;
				parameters.swaySpeed = batch.vertex0.y;
				parameters.swayDistance = batch.vertex0.z;
				parameters.rippleSpeed = batch.vertex0.w;
				parameters.rippleDistance = batch.vertex1.x;
				parameters.rippleDeadzoneMin = batch.vertex1.y;
				parameters.rippleDeadzoneMax = batch.vertex1.z;
				parameters.pushDistance = batch.vertex1.w;
				parameters.sphereNormals = batch.vertex2.x;
				parameters.sphereOffset = batch.vertex2.y;
				parameters.uv2Height = batch.vertex2.z;
				parameters.pushClothMode = batch.vertex2.w;
				return parameters;
			}

			// occluderDepth: the occluder depth pass, which projects with
			// _VPOOccluderViewProjection and leaves the shadow biases out.
			Varyings CasterVertex(uint vertexID, uint visibleIndex, bool occluderDepth)
			{
				VPOMultiDrawVertex vertex = VPOLoadMultiDrawVertex(vertexID, visibleIndex);
				VPOMultiDrawCasterParameters batch = vertex.batchParameters;

				// UnityClipSpaceShadowCasterPos with this instance's matrices.
				float4 worldPosition;
				// The same for every vertex of a draw, which is one batch's.
				[branch]
				if ((batch.flags & VPO_FLAG_VEGETATION) != 0)
				{
					// The push leaves w off 1. Vanilla keeps the homogeneous
					// position through the projection, whose divide undoes it;
					// dropping w instead scales the world translation by it and
					// throws pushed vertices tens of meters away.
					float4 objectPosition = float4(vertex.position, 1.0);
					ValheimVegetationDisplace(
						objectPosition,
						vertex.normal,
						VPOLoadMultiDrawTexcoord(vertexID).uv1Y,
						vertex.objectToWorld,
						vertex.worldToObject,
						VPOVegetationParameters(batch));
					float4 homogeneousWorld = mul(vertex.objectToWorld, objectPosition);
					worldPosition = float4(homogeneousWorld.xyz / homogeneousWorld.w, 1.0);
				}
				else
				{
					// Vertex batch parameters: ripple distance, ripple frequency,
					// and the ripple's vertical scale (0.4 for VPO/Piece, 1 for
					// VPO/StaticRock). The material shaders displace in object
					// space by the inverse of this.
					worldPosition = mul(vertex.objectToWorld, float4(vertex.position, 1.0));
					worldPosition.xyz += ValheimRipple(worldPosition.xyz, batch.vertex0.y, batch.vertex0.x)
						* float3(1.0, batch.vertex0.z, 1.0);
				}

				if (!occluderDepth && unity_LightShadowBias.z != 0.0)
				{
					float3 worldNormal = normalize(mul(vertex.normal, (float3x3)vertex.worldToObject));
					float3 worldLight = normalize(UnityWorldSpaceLightDir(worldPosition.xyz));
					float shadowCos = dot(worldNormal, worldLight);
					float shadowSine = sqrt(1.0 - shadowCos * shadowCos);
					worldPosition.xyz -= worldNormal * (unity_LightShadowBias.z * shadowSine);
				}

				// After the normal offset, which reads the light's actual position.
				if (!occluderDepth && _VPOShadowLightOrigin.w != 0.0)
				{
					worldPosition.xyz += _VPOShadowLightOrigin.xyz - _LightPositionRange.xyz;
				}

				Varyings output;
				output.position = occluderDepth
					? mul(_VPOOccluderViewProjection, worldPosition)
					: UnityApplyLinearShadowBias(mul(UNITY_MATRIX_VP, worldPosition));
				#if defined(_VPO_ALPHATEST)
					VPOMultiDrawCasterTexcoord texcoord = VPOLoadMultiDrawTexcoord(vertexID);
					// As VPO/Piece and VPO/Standard: an instance's color and UV
					// offset replace the material's.
					float alphaScale = batch.alphaScale;
					float2 uvOffset = 0.0;
					if ((batch.flags & VPO_ALPHA_INSTANCE_OVERRIDES) != 0 && vertex.overrideIndex != 0)
					{
						VPOInstanceOverride instanceOverride = _VPOInstanceOverrides[vertex.overrideIndex];
						if ((instanceOverride.flags & VPO_OVERRIDE_COLOR) != 0)
						{
							alphaScale = instanceOverride.color.a;
						}
						if ((instanceOverride.flags & VPO_OVERRIDE_UV_OFFSET) != 0)
						{
							uvOffset = instanceOverride.uvOffset.xy;
						}
					}
					if ((batch.flags & VPO_ALPHA_VERTEX_ALPHA) != 0)
					{
						alphaScale *= texcoord.vertexAlpha;
					}
					output.uv = texcoord.uv * batch.alphaTextureST.xy + batch.alphaTextureST.zw + uvOffset;
					output.alphaScale = alphaScale;
					output.alphaCutoff = batch.alphaCutoff;
					output.alphaSliceAndFlags = uint2(batch.alphaSlice, batch.flags);
				#endif
				return output;
			}

			Varyings vert(uint vertexID : SV_VertexID, VPO_MULTI_DRAW_VISIBLE_INDEX(visibleIndex))
			{
				return CasterVertex(vertexID, visibleIndex, false);
			}

			Varyings vertOccluderDepth(uint vertexID : SV_VertexID, VPO_MULTI_DRAW_VISIBLE_INDEX(visibleIndex))
			{
				return CasterVertex(vertexID, visibleIndex, true);
			}

			float4 frag(Varyings input) : SV_Target
			{
				#if defined(_VPO_ALPHATEST)
					// One sample with implicit derivatives, and no branches: this
					// pass is bound by the sampling rate, and SampleGrad runs at a
					// fraction of Sample's on NVIDIA (8.4 vs 4.4 ms of forest
					// casters on a GTX 1060). Clamped albedos clamp the UV to the
					// slice's edge texel centers instead of using a clamp sampler.
					uint flags = input.alphaSliceAndFlags.y;
					float2 uv = input.uv;
					const float halfTexel = 0.5 / 256.0;
					uv = (flags & VPO_ALPHA_CLAMP_UV) != 0 ? clamp(uv, halfTexel, 1.0 - halfTexel) : uv;
					float textureAlpha = _VPOCasterAlpha.Sample(
						sampler_trilinear_repeat, float3(uv, input.alphaSliceAndFlags.x));
					float alpha = input.alphaScale * ((flags & VPO_ALPHA_NO_TEXTURE) != 0 ? 1.0 : textureAlpha);
					clip(alpha - input.alphaCutoff);
				#endif
				return 0;
			}
		ENDCG

		Pass
		{
			Name "ShadowCaster"
			Tags { "LightMode" = "ShadowCaster" }
			ZWrite On
			ZTest LEqual
			Cull [_Cull]

			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma target 4.5
			// Set by MultiDrawCasters on the casters of alpha-tested materials.
			#pragma multi_compile_local __ _VPO_ALPHATEST
			ENDCG
		}

		Pass
		{
			Name "VPOOccluderDepth"
			ZWrite On
			ZTest LEqual
			Cull [_Cull]
			ColorMask 0

			CGPROGRAM
			#pragma vertex vertOccluderDepth
			#pragma fragment frag
			#pragma target 4.5
			#pragma multi_compile_local __ _VPO_ALPHATEST
			ENDCG
		}
	}
}
