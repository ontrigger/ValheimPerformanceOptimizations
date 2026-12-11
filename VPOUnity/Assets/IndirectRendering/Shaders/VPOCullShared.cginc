#define THREAD_GROUP_SIZE 64
#define MAX_DISPATCH_GROUPS_X 65535
// Set on BatchData.visibleCapacityAndFlags for batches that cast shadows.
#define SHADOW_CASTER_BATCH_FLAG 0x80000000u
// Set on BatchData.visibleCapacityAndFlags for batches the camera's occlusion
// culling may hide: those drawn before the overlay queue, which depth test.
#define OCCLUDABLE_BATCH_FLAG 0x40000000u
#define VISIBLE_CAPACITY_MASK 0x3FFFFFFFu

struct VPOIndirectInstanceData
{
	float4x4 objectToWorld;
	float4x4 worldToObject;
};

StructuredBuffer<VPOIndirectInstanceData> _InputInstances;

struct BatchData
{
	float3 localBoundsCenter;
	uint visibleOffset;
	float3 localBoundsExtents;
	uint visibleCapacityAndFlags;
	// 1 << the batch's layer, tested against a view's culling mask.
	uint layerMask;
};

// Shared by every view: view 0 is the camera, views 1-4 the shadow cascades.
// Draw v * _BatchCount + b is batch b in view v; its visible range starts at
// v * visible stride + _BatchData[b].visibleOffset.
StructuredBuffer<BatchData> _BatchData;
RWStructuredBuffer<uint> _VisibleInstanceIndices;
RWStructuredBuffer<uint> _IndirectArguments;
uint _BatchCount;
uint _VisibleStride;
// Recorded into the shadow command buffers, which a cascade count change
// re-records. A uniform loop bound keeps the shadow cull's barriers legal.
uint _ShadowCascadeCount;

// Each cascade's receiver map is a SHADOW_RECEIVER_MAP_RESOLUTION grid with its
// mip chain, at cascadeIndex * SHADOW_RECEIVER_MAP_CASCADE_STRIDE, covering the
// light-space disc of the cascade's split sphere.
struct ShadowReceiverParameters
{
	float4x4 inverseViewProjection;
	// w: +1 when raw depth decreases with distance (reversed Z), -1 otherwise.
	float4 lightBasisX;
	float4 lightBasisY;
	float4 lightBasisZ;
	// xy depth texture size, z tile size, w raw depth at the shadow distance.
	float4 depthSizeAndTileSize;
	// xy tile counts, z receiver depth bias, w unused.
	float4 tileCountAndSettings;
	// View depth is x / (raw depth + y). Depth slice of view depth d is
	// (log(d) - z) * w.
	float4 depthSliceParameters;
};

StructuredBuffer<ShadowReceiverParameters> _ShadowReceiverParameters;
