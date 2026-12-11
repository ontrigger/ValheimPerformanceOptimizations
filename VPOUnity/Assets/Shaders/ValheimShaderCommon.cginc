#ifndef VALHEIM_SHADER_COMMON_INCLUDED
#define VALHEIM_SHADER_COMMON_INCLUDED

#include "ValheimOutdoor.cginc"

sampler3D _SnowGlintOffsetNoise;
sampler3D _AshlandsWearTexture;

float _SnowGlintSize;
float _SnowGlintDensity;
float _SnowGlintStrength;
float _SnowGlintNoiseDensity;
float _SnowGlintNoiseAmount;
float _SnowGlintViewAmount;
float _SnowGlintTimeAmount;

inline float ValheimHash21(float2 value)
{
	return frac(sin(dot(value, float2(12.9898, 78.233))) * 43758.546875);
}

inline float3 ValheimRipple(float3 worldPosition, float frequency, float distance)
{
	float3 phase = (worldPosition.yzx + worldPosition.zxy) * frequency;
	return sin(phase) * sin(phase.xyx * float3(0.568562, 0.457431, 0.642344)) * distance;
}

inline float3 ValheimTriplanarWeights(float3 worldNormal)
{
	float3 weights = pow(abs(worldNormal.xzy), 4.0);
	return weights / max(dot(weights, 1.0), 1e-5);
}

// Vanilla piece triplanar: Z and X projections blend by their relative weight,
// then Y is layered on top by its unnormalized weight.
// blend = (x / (x + z), y) with weights = normal^4.
inline void ValheimPieceTriplanarCoords(
	float3 position,
	float3 normal,
	float scale,
	out float2 uvX,
	out float2 uvY,
	out float2 uvZ,
	out float2 blend)
{
	float3 scaledPosition = position * scale;
	float3 signs = sign(normal);
	uvX = float2(scaledPosition.z, -signs.x * scaledPosition.y);
	uvY = float2(scaledPosition.x, -signs.y * scaledPosition.z);
	uvZ = float2(scaledPosition.x, signs.z * scaledPosition.y);
	float3 weights = normal * normal;
	weights *= weights;
	float sideWeight = weights.x + weights.z;
	blend = float2(sideWeight > 0.0 ? weights.x / sideWeight : 0.0, weights.y);
}

inline float4 ValheimPieceTriplanarSample(sampler2D source, float2 uvX, float2 uvY, float2 uvZ, float2 blend)
{
	float4 side = lerp(tex2D(source, uvZ), tex2D(source, uvX), blend.x);
	return lerp(side, tex2D(source, uvY), blend.y);
}

inline float4 ValheimTriplanarColor(
	sampler2D source,
	float3 position,
	float3 normal,
	float scale)
{
	float3 weights = ValheimTriplanarWeights(normal);
	float3 signs = normal < 0.0 ? -1.0 : 1.0;
	float4 x = tex2D(source, position.zy * float2(signs.x, 1.0) * scale);
	float4 y = tex2D(source, position.xz * float2(signs.y, 1.0) * scale);
	float4 z = tex2D(source, position.xy * float2(-signs.z, 1.0) * scale);
	return x * weights.x + y * weights.y + z * weights.z;
}

inline float3 ValheimTriplanarNormal(
	sampler2D source,
	float3 position,
	float3 normal,
	float scale,
	float strength)
{
	float3 weights = ValheimTriplanarWeights(normal);
	float3 signs = normal < 0.0 ? -1.0 : 1.0;
	float3 nx = UnpackScaleNormal(tex2D(source, position.zy * float2(signs.x, 1.0) * scale), strength).zyx;
	float3 ny = UnpackScaleNormal(tex2D(source, position.xz * float2(signs.y, 1.0) * scale), strength).xzy;
	float3 nz = UnpackScaleNormal(tex2D(source, position.xy * float2(-signs.z, 1.0) * scale), strength).xyz;
	nx.x *= signs.x;
	ny.y *= signs.y;
	nz.z *= signs.z;
	return normalize(nx * weights.x + ny * weights.y + nz * weights.z);
}

// WorldGenerator.IsDeepnorth.
inline bool ValheimDeepNorthMask(float3 worldPosition)
{
	float angle = atan2(worldPosition.x, worldPosition.z);
	float polarDistance = length(worldPosition.xz + float2(0.0, 4000.0));
	return sin(angle * 20.0) * 100.0 + 12000.0 < polarDistance;
}

// WorldGenerator.IsDeepnorth, or mountain height.
inline float ValheimSnowBiomeMask(float3 worldPosition)
{
	float deepNorth = ValheimDeepNorthMask(worldPosition) ? 1.0 : 0.0;
	float mountain = smoothstep(90.0, 110.0, worldPosition.y);
	return max(deepNorth, mountain);
}

// Fades out over 25 m into the Ashlands (WorldGenerator.IsAshlands).
inline float ValheimAshlandsSnowFade(float3 worldPosition)
{
	float2 offset = worldPosition.xz - float2(0.0, 4000.0);
	float edge = 11987.5 + sin(atan2(offset.x, offset.y) * 20.0) * 100.0;
	return 1.0 - saturate((length(offset) - edge) * 0.04);
}

// Snow glints: a world-space cell grid that coarsens in 1.3x distance bands,
// shifted by time and view so sparkles twinkle as the camera moves. Vanilla's
// form, shared by Piece, StaticRock and Vegetation: viewDirection is the surface
// shader's tangent-space viewDir.
inline float ValheimSnowGlint(float3 worldPosition, float3 viewDirection)
{
	float3 view = normalize(viewDirection);
	float cameraDistance = distance(worldPosition, _WorldSpaceCameraPos);
	float cellDensity = _SnowGlintDensity * 15.0;
	float threshold = 1.0 - _SnowGlintDensity * _SnowGlintDensity * _SnowGlintSize * 0.2;
	float band = pow(1.3, floor(log(cameraDistance / _ProjectionParams.z * 0.3 + 3.0) / log(1.3)));
	float scale = band * 0.1 - 0.2;
	float frequency = 0.12 / scale;
	float cellFrequency = cellDensity * frequency;
	float noiseFrequency = frequency * _SnowGlintNoiseDensity;
	float3 viewOffset = scale * view;
	float3 viewSign = sign(viewOffset);
	viewOffset = fmod(abs(viewOffset), 1.0) * viewSign;
	float timeOffset = abs(fmod(_SnowGlintTimeAmount * _Time.x, 1.0) - 0.5) * 0.2;
	float3 cellPosition = cellFrequency * worldPosition + timeOffset;
	cellPosition = _SnowGlintViewAmount * normalize(viewOffset) + cellPosition;
	float3 cell = floor(cellPosition);
	float3 local = cellPosition - cell;
	float3 jitter = tex3Dlod(_SnowGlintOffsetNoise, float4(cell * (1.0 / cellFrequency) * noiseFrequency, 0.0)).xyz;
	jitter = fmod(_SnowGlintNoiseAmount * jitter + 0.5, 1.0);
	local = jitter * 0.5 + local - 0.75;
	float distanceSquared = dot(local, local);
	float radiusSquared = 1.0 - threshold;
	float glint = distanceSquared < radiusSquared ? (1.0 - distanceSquared - threshold) / radiusSquared * 20.0 : 0.0;
	return saturate(glint) * _SnowGlintStrength;
}

inline float3 ValheimTexelSnappedPosition(
	float3 position,
	float3 positionDdx,
	float3 positionDdy,
	float2 uv,
	float2 uvDdx,
	float2 uvDdy,
	float4 texelSize)
{
	float2 uvToCentre = floor(uv * texelSize.zw) / texelSize.zw + texelSize.xy * 0.5 - uv;
	float determinant = uvDdx.x * uvDdy.y - uvDdx.y * uvDdy.x;
	float2 screenOffset = float2(
		uvDdy.y * uvToCentre.x - uvDdy.x * uvToCentre.y,
		uvDdx.x * uvToCentre.y - uvDdx.y * uvToCentre.x) / determinant;
	return position + clamp(positionDdx * screenOffset.x + positionDdy * screenOffset.y, -1.0, 1.0);
}

inline float ValheimAshlandsWearGrad(
	float3 position,
	float3 positionDdx,
	float3 positionDdy,
	float2 uv,
	float2 uvOffset,
	float2 uvDdx,
	float2 uvDdy,
	float4 texelSize)
{
	float3 p0 = ValheimTexelSnappedPosition(
		position * 0.5, positionDdx * 0.5, positionDdy * 0.5, uv, uvDdx, uvDdy, texelSize);
	float3 p1 = ValheimTexelSnappedPosition(
		position + float3(0.01, -0.154, 0.01053) * _Time.y,
		positionDdx,
		positionDdy,
		uv + uvOffset,
		uvDdx,
		uvDdy,
		texelSize);
	return tex3Dlod(_AshlandsWearTexture, float4(p0, 0)).r * tex3Dlod(_AshlandsWearTexture, float4(p1, 0)).g;
}

#endif
