#ifndef VPO_DEPTH_PYRAMID_INCLUDED
#define VPO_DEPTH_PYRAMID_INCLUDED

// The camera's farthest-depth pyramid, in one buffer. Depth is reversed Z, so
// the farthest depth is the smallest. Level 0 is half the screen, rounded up,
// and each level after it half the one before, rounded up, down to 1x1: texel
// x of level L covers screen pixels [x << (L + 1), (x + 1) << (L + 1)).
#define DEPTH_PYRAMID_MAX_LEVELS 16
// The nearest depth; leaves a min unchanged.
#define DEPTH_PYRAMID_NEUTRAL 1.0

// Per level: x its first element, y its width, z its height.
float4 _DepthPyramidLevels[DEPTH_PYRAMID_MAX_LEVELS];
// xy the screen size in pixels, z the level count.
float4 _DepthPyramidSize;

#endif
