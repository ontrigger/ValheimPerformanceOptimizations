#ifndef VALHEIM_VEGETATION_INCLUDED
#define VALHEIM_VEGETATION_INCLUDED

// Custom/Vegetation's vertex animation: wind sway and ripple, and the local
// player pushing plants aside. Shared by VPO/Vegetation and the multi-draw
// shadow caster, which pass their own matrices and material values.

// Set by ClutterSystem: the local player's feet, and a position trailing
// behind them.
float3 _PlayerPosition;
float3 _PlayerOldPosition;
// EnvMan blends between two winds; xyz is the direction, w the intensity.
float4 _GlobalWind1;
float4 _GlobalWind2;
float _GlobalWindAlpha;

struct ValheimVegetationParameters
{
	float height;
	float swaySpeed;
	float swayDistance;
	float rippleSpeed;
	float rippleDistance;
	float rippleDeadzoneMin;
	float rippleDeadzoneMax;
	float pushDistance;
	float pushClothMode;
	// Non-zero: the height comes from UV2's y instead of the mesh.
	float uv2Height;
	float sphereNormals;
	float sphereOffset;
};

// One wind's sway (a slow lean of the whole plant, phased by its position so
// neighbors move out of step) and ripple (fast flutter that fades in over the
// deadzone around the pivot, so stems stay planted).
void ValheimVegetationWind(
	float4 wind,
	float3 position,
	float height,
	float3 origin,
	float3x3 worldToObject,
	ValheimVegetationParameters parameters,
	out float3 sway,
	out float3 ripple)
{
	float2 speed = (wind.w * 0.5 + 0.5) * float2(parameters.swaySpeed, parameters.rippleSpeed);
	float swayX = sin(_Time.x * speed.x + origin.x);
	float swayZ = sin(speed.x * _Time.x * 0.61234 + origin.z);
	float3 phase = position * 10.0;
	float crossWave = sin(speed.y * _Time.x * 0.61234 + phase.x + phase.y);
	ripple = float3(
		crossWave * sin(_Time.x * speed.y + phase.x + phase.y),
		sin(_Time.x * speed.y + phase.z + phase.x),
		crossWave * sin(_Time.x * speed.y + phase.z + phase.y)) * parameters.rippleDistance;
	float deadzone = saturate((length(position.xz) - parameters.rippleDeadzoneMin)
		/ (parameters.rippleDeadzoneMax - parameters.rippleDeadzoneMin));
	ripple = ripple * deadzone * wind.w * float3(0.1, 0.05, 0.1);
	// Only UV2 heights scale the ripple; mesh heights leave it whole.
	ripple = parameters.uv2Height != 0.0 ? ripple * height : ripple;

	float3 direction = mul(worldToObject, wind.xyz);
	float heightSquared = height * height;
	sway = swayX * direction * swayZ * parameters.swayDistance * heightSquared * wind.w
		+ direction * parameters.swayDistance * heightSquared * wind.w * 0.5;
}

// Distance from a point to the segment between the player and their
// trailing position.
float ValheimVegetationPushDistance3D(float3 position, float3 start, float3 end)
{
	float endDistance = distance(end, position);
	float3 toPosition = normalize(position - start);
	float startDistance = distance(start, position);
	float segmentLength = distance(start, end);
	float3 segment = normalize(end - start);
	float3 across = normalize(cross(segment, cross(segment, toPosition)));
	float along = dot(segment, position - start);
	float acrossDistance = abs(dot(across, position - start));
	float distanceToSegment = segmentLength < along ? endDistance : acrossDistance;
	return segmentLength < 0.01 || along < 0.0 ? startDistance : distanceToSegment;
}

float ValheimVegetationPushDistance2D(float2 position, float2 start, float2 end)
{
	float endDistance = distance(end, position);
	float2 segment = normalize(end - start);
	float2 across = normalize(float2(segment.y, -segment.x));
	float along = dot(segment, position - start);
	float acrossDistance = abs(dot(across, position - start));
	float segmentLength = distance(start, end);
	float distanceToSegment = segmentLength < along ? endDistance : acrossDistance;
	return along < 0.0 || segmentLength < 0.01 ? distance(start, position) : distanceToSegment;
}

// Moves an object-space vertex by the wind and the player's push, and bends
// its normal toward the sphere around the pivot. uv2Y is the mesh's UV2 y.
void ValheimVegetationDisplace(
	inout float4 position,
	inout float3 normal,
	float uv2Y,
	float4x4 objectToWorld,
	float4x4 worldToObject,
	ValheimVegetationParameters parameters)
{
	float height = saturate(position.y / parameters.height);
	height = parameters.uv2Height != 0.0 ? saturate(uv2Y) : height;
	float3 origin = objectToWorld._m03_m13_m23;
	float3 sway1, ripple1, sway2, ripple2;
	ValheimVegetationWind(_GlobalWind1, position.xyz, height, origin, (float3x3)worldToObject, parameters, sway1, ripple1);
	ValheimVegetationWind(_GlobalWind2, position.xyz, height, origin, (float3x3)worldToObject, parameters, sway2, ripple2);
	float3 ripple = lerp(ripple1, ripple2, _GlobalWindAlpha);
	float3 sway = lerp(sway1, sway2, _GlobalWindAlpha);
	// Sway bends around the pivot instead of stretching the mesh.
	float4 displaced = float4(normalize(position.xyz + sway) * length(position.xyz) + ripple, position.w);

	// The player pushes the plant away along the path they just walked,
	// measured 1 m above their feet in cloth mode.
	float4 worldPosition = mul(objectToWorld, displaced);
	float pushDistance = parameters.pushClothMode > 0.5
		? ValheimVegetationPushDistance3D(
			worldPosition.xyz,
			_PlayerPosition + float3(0.0, 1.0, 0.0),
			_PlayerOldPosition + float3(0.0, 1.0, 0.0))
		: ValheimVegetationPushDistance2D(worldPosition.xz, _PlayerPosition.xz, _PlayerOldPosition.xz);
	if (!(1.0 < pushDistance || worldPosition.y < _PlayerPosition.y))
	{
		float3 pushDirection = float3(0.0, 0.0, 0.0);
		pushDirection.xz = normalize(origin.xz - _PlayerPosition.xz);
		float push = 1.0 - min(pushDistance, 1.0);
		// Cloth bulges outward; plants also bend down toward the ground.
		float3 clothPosition = worldPosition.xyz + pushDirection * pow(push, 0.5) * parameters.pushDistance;
		float plantPush = height * push;
		float3 plantPosition = worldPosition.xyz + pushDirection * plantPush * parameters.pushDistance;
		plantPosition.y -= plantPush * parameters.pushDistance;
		float3 pushedPosition = parameters.pushClothMode > 0.5 ? clothPosition : plantPosition;
		// Back to object space, keeping the vertex's distance from the pivot.
		// Vanilla normalizes all four components, so w changes too.
		float scale = length(displaced);
		displaced = normalize(mul(worldToObject, float4(pushedPosition, worldPosition.w))) * scale;
	}
	position = displaced;

	float3 sphereNormal = normalize(displaced.xyz - float3(0.0, parameters.sphereOffset, 0.0));
	normal = lerp(normal, sphereNormal, parameters.sphereNormals);
}

#endif
