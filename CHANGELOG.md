# Changes in 2.5.1

* Improved shadow rendering performance at dusk and dawn
* Fixed shrub shadows becoming elongated when the player touches them

# Changes in 2.5.0

* Added 2-pass occlusion culling to the indirect renderer: objects behind walls and other geometry are no longer drawn (new "Occlusion culling" option)
* Improved GPU frustum culling performance
* Fixed snow glint and rocks, and brought more shaders in line with vanilla visuals
* Prefab registration is now time-sliced and allocates less at runtime

# Changes in 2.4.1

* Forgot to include a file in a previous release

# Changes in 2.4.0

* Made VPO visuals more in line with vanilla
* Fixed potential performance regression in ZoneSystem
* Improved shadow rendering performance by ~1ms 

# Changes in 2.3.0

* Updated to support Valheim version 1.0.30
* LightFlicker performance improvements

# Changes in 2.2.0

* Fixed fish leaving duplicated copies behind when dropping them or toggling indirect rendering
* Faster Mistlands mist updates (roughly 6 ms down to 1.5 ms in testing)
* Improved perf in swamp by around 1ms
* ZNetScene object destruction is now time sliced (budget configurable via config, default 100)
* Faster creature spawning by about 3ms

# Changes in 2.1.0

* Fixed building piece highlights being too dark
* Fixed stone floors and other building pieces not getting wet in the rain
* Possible fix for a phantom triangle casting shadows on DX11
* Improved compatibility with mods such as PlanBuild
* Fixed yellow mushrooms and potentially other items being invisible on item stands

# Changes in 2.0.0

* Added the indirect renderer: building pieces, trees, rocks, pickables and dropped items are now culled and drawn
  on the GPU, which takes most of their rendering cost off the CPU.
* Press F8 to switch between the indirect renderer and vanilla rendering in game
* Reflection probes now draw building pieces through the indirect renderer
* Fixed lagspikes in ZoneSystem when vanilla wanted to unload a zone
* Character animations skip animator calls when the values have not changed
* Added character transform lookups
* Significantly reduced hitches caused by terrain
* Mod files moved to `BepInEx/plugins/VPO`

# Changes in 1.2.3

* Added Linux server support
* Fixed infinite loading when entering dungeons due to vanilla incorrectly destroying non owned zdos

# Changes in 1.2.2

* Speculative fix for reflection probe flickering

# Changes in 1.2.1

* Added Linux support

# Changes in 1.2.0

* Improved GetZoneLocation performance; -10ms on Blue Hills

# Changes in 1.1.0

* Added support for the Deep North update

# Changes in 1.0.3

* Added compatibility with Badgers HD Terrain 2.0

# Changes in 1.0.2

* New physics patch that saves ~50kb of allocations per frame

# Changes in 1.0.1

* Fixed certain objects being erroneously marked as transparent, causing them to fall through the floor

# Changes in 1.0.0

Major rewrite for current Valheim:

* Rewritten ZNetScene object streaming - no per-frame overhead when creating/destroying world objects when not needed
* Burst-accelerated water wave jobs - cheaper wave math for floaters, fish, and surface queries
* Burst terrain vertex color generation with fewer Color[] allocations
* Modernized threaded terrain collision baking - less hitching while exploring
* ZSFX optimizations for audiosources that keep playing while outside audible range
* Light flicker culling - skip expensive flicker updates for point lights outside the camera
* WearNTear support caching - slightly lower structural integrity CPU cost in large bases
* Time-sliced reflection renderer - render cubemap faces over multiple frames
* Prefab/particle cleanup - fire particles no longer render outside view frustum
* Faster server-side ZDO ownership release scans
* VisEquipment ZDO int caching and BinarySearchDictionary allocation fix

# Changes in 0.7.6

* Fixed conflict with SharedMap
* Fixed pickable objects sometimes not visually appearing as regrown
* Fixed camps never respawning enemies within them

# Changes in 0.7.5

* Jotunn is no longer required to use the mod
* Fixed more EffectArea errors

# Changes in 0.7.4

* Fixed crazy spawnrates
* Fixed being unable to breed animals
* ValheimRaft compatibility (at the cost of performance)
* Fix errors after logging out/quitting

# Changes in 0.7.3

* Another attempt at fixing the roof checks

# Changes in 0.7.2

* Fixed the 'Collection was modified' error
* Potential fix for leaking roofs

# Changes in 0.7.1

* Fixed snow storm particles appearing inside buildings
* Fixed being unable to sleep
* Fixed other related AOE effects not working

# Changes in 0.7

* Optimizations for structural integrity
* New object pooling system for build pieces - less lag when entering bases
* New smoke rendering solution - less lag rendering smoke puffs
* Snow storms no longer tank fps
* Fixed grass not appearing in the main menu
* Fixed objects spawning at 0 0

# Changes in 0.6.1

* Fixed an incompatibility with BetterWards causing mobs inside the ward radius to flee
* Fixed the GPU being invoked on the server causing an exception at startup

# Changes in 0.6.0

* Optimized rendering of build pieces with straw materials
* Rewrote the threaded terrain collision baking to use all cores (enable it in the config)
* Fixed incompatibility with ValheimRAFT
* Fixed crash when only terrain collision baking was enabled

# Changes in 0.5.2

* Fixed certain objects respawning upon relog

# Changes in 0.5.1

* Fixed certain objects disappearing

# Changes in 0.5.0

* Object pooling makes loading vegetation in new and old chunks much smoother

# Changes in 0.4.2

* Fixed incompatibility with EpicLoot

# Changes in 0.4.1

* Fixed optimized terrain disappearing upon relogging 

# Changes in 0.4.0

* Threaded terrain collision generation
* Threaded world loading
* Smoke rendering performance improvements
* Small memory allocation and performance improvements for chunk generation

# Changes in 0.3.1

* Fixed multiple crashes caused by logging out and back in into any world
* Tiny performance improvement for comfort level calculation

# Changes in 0.3.0

* First public release
