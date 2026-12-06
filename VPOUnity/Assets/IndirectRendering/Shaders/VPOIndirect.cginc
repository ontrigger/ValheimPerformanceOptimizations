#ifndef VPO_INDIRECT_INCLUDED
#define VPO_INDIRECT_INCLUDED

// Procedural instancing for IndirectRenderer draws. Shaders add
// #pragma instancing_options procedural:VPOSetupIndirect and set
// vpoIndirectInstanceID in their vertex function before
// UNITY_SETUP_INSTANCE_ID. The pixel stage cannot recover the instance, so
// anything it needs from the instance matrices must be passed from vert.

struct VPOIndirectInstanceData
{
	float4x4 objectToWorld;
	// Row 3 is (overrideIndex, batchIndex + 1, 0, 1); restored before use.
	float4x4 worldToObject;
};

#if defined(UNITY_PROCEDURAL_INSTANCING_ENABLED)
	StructuredBuffer<VPOIndirectInstanceData> _VPOInstanceData;
	StructuredBuffer<uint> _VPOVisibleInstanceIndices;
	// A draw's visible range starts at
	// _VPOVisibleInstanceOffsets[_VPOVisibleInstanceOffsetIndex] + _VPOVisibleViewBase.
	StructuredBuffer<uint> _VPOVisibleInstanceOffsets;
	uint _VPOVisibleInstanceOffsetIndex;
	uint _VPOVisibleViewBase;
	static uint vpoIndirectInstanceID;
	static uint vpoOverrideIndex;
	// xyz: the position a point light's shadow recording drew its cube faces
	// from; w: 1 for those draws, 0 for every other.
	float4 _VPOShadowLightOrigin;

	uint VPOGetIndirectInstanceID(uint svInstanceID)
	{
		return svInstanceID;
	}
#endif

// A point light's shadow recording keeps its face matrices while the light
// moves, as LightFlicker moves it every frame. Translations commute, so moving
// the casters by the light's offset from where the matrices were made, which
// _LightPositionRange holds, puts them where the light's current faces would.
// World positions that must not move, such as texture coordinates, subtract it.
float3 VPOShadowShift()
{
	#if defined(UNITY_PROCEDURAL_INSTANCING_ENABLED) && defined(UNITY_PASS_SHADOWCASTER)
		return _VPOShadowLightOrigin.w != 0.0 ? _VPOShadowLightOrigin.xyz - _LightPositionRange.xyz : 0.0;
	#else
		return 0.0;
	#endif
}

void VPOSetupIndirect()
{
	#if defined(UNITY_PROCEDURAL_INSTANCING_ENABLED)
		uint visibleOffset = _VPOVisibleInstanceOffsets[_VPOVisibleInstanceOffsetIndex] + _VPOVisibleViewBase;
		uint sourceInstanceID = _VPOVisibleInstanceIndices[visibleOffset + vpoIndirectInstanceID];
		// Row 3 carries the LOD range for the cull kernels.
		unity_ObjectToWorld = _VPOInstanceData[sourceInstanceID].objectToWorld;
		unity_ObjectToWorld[3] = float4(0, 0, 0, 1);
		float4x4 worldToObject = _VPOInstanceData[sourceInstanceID].worldToObject;
		vpoOverrideIndex = (uint)(worldToObject[3].x + 0.5);
		worldToObject[3] = float4(0, 0, 0, 1);
		float3 shadowShift = VPOShadowShift();
		unity_ObjectToWorld._m03_m13_m23 += shadowShift;
		worldToObject._m03_m13_m23 -= mul((float3x3)worldToObject, shadowShift);
		unity_WorldToObject = worldToObject;
	#endif
}

#endif
