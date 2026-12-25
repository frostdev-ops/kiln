# The wind, the cloud drift and the weather at a place

Static work only: disassembly, the game's own type data and the game archive. **Nothing here was seen in a running
game.** Tags: [dis] disassembly, [refl] the game's type data, [data] game archive, [spv] shader code, [guess] not
proven. Kiln's side: `native/services/time/wind.cpp`, `wind_core.h`, the table `kiln.wind`
([time.md](../kiln/services/time.md#how-windy-is-it-since-020-dev3334)), feature `time.wind`.

## In short

1. The game has no simulated wind. The player's PC draws one fixed breeze (always the same direction, always 4 m/s, in
   every place, height, weather and hour). The server knows no wind at all.
2. The nearest true thing the server has is the **drift of the cloud layer**: a heading and a speed of 10 to 35 m/s,
   new every one to five minutes of game time, one for the whole world; and how much rain, snow or blizzard there is at
   any place.
3. Kiln reads both and works out a number of its own from them. The picture's plants do not follow it.

## The drawn wind (client)

S = server 27410843, C = client 27410447.

| Fact | Where | How |
|---|---|---|
| All drawn wind comes from one function, `WindData* f(WindData* out)`: direction from a maker, velocity = max(table[force], 0.0001) | C `0x123730` | [dis] |
| The direction is a constant: angle 1 degree, (-sin, 0, cos) = (-0.0175, 0, 0.9998), practically +Z | C `0x100ff0`, literal `0x1406518` | [dis] |
| The force is a constant (`mov al, 4; ret`, `BeaufortWindForce::ModerateBreeze`); the Beaufort table's speed for it is 4.0 m/s | C `0x10cd40`, `0x10e7b0`, table `0x1405af0` | [dis][refl] |
| Its six calls fill the effects buffer (`globalWindDirection`), G-buffer, transparent, depth and shadow passes | C `0x1351fd`, `0x13927f`, `0x142285`, `0x14405f`, `0x144a69`, `0x14513d` | [dis] |
| Four more users take the same direction with the constant range 4 to 6.5 m/s (two CPU simulations, cloth [guess]; the fog's drifting noise [guess]; one unnamed) | C `0xee0b0`, `0xef800`, `0x1cc700`, `0x1f9520`; range `0x10d480` | [dis] |
| The only thing that varies: `0xef800` swings the speed, 4 + 2.5 × the mean of three cosines (0.945 s, 2.327 s, 5.872 s) = 1.5 to 6.5 m/s: a ripple, the same everywhere, not weather | C `0xefb49`..`0xefbe0` | [dis] |
| Shaders: small plants use the speed only; models use direction and speed; billboards, voxel terrain and buildings neither | `renderer/renderer.gpc` | [spv] |
| Small plants: `sin(speed/35 · 2π · (position + time))`, so a change of speed shifts the phase by time × change and plants would jump | `Model_GBuffer_DetailScattering` | [spv] |

**The server has no wind code**: the direction maker, the Beaufort table and the speed lookup are not in its exe (their
names there are only type data). A windmill's power reads no wind or weather (`energy_windmill`, S `0x144b30`).
`wind_motors` (C `0x324810`, null on the server) is the player's push on the volumetric fog; only the player templates
carry the component.

A setter of the visible wind would be an after-hook on C `0x123730` (and, for cloth and fog, `0x100ff0` and
`0x10d480`). Kiln has none: a change of strength would make plants jump, and nothing of it was tried.

## `WeatherSample` and the sampler

`WeatherSample` is `{clear, rain, snow, blizzard}`: float weights that add up to 1, in the order of
`keen::WeatherState` (S `0xa33b90`, C `0xab13e0`; writes at S `0xa341da`..`0xa341e9`). blizzard = min(1, Σ effect
Blizzard), rain = max(0, min(1, Σ effect Rain) − blizzard); with s the snow line (a height ramp times
`snowBorderMask`): out = {1 − rain − blizzard, (rain + blizzard)(1 − s), rain·s, blizzard·s}. Per running phenomenon:
fade × region mask × (1 − exclude mask) × rain mask, then (x − `rainThreshold`)/(1 − `rainThreshold`).

On the server `fuel_setup`, `actor_wet_soaked_apply`, `extinguish` and two unnamed programs ask it (S `0xf95d2`,
`0x21d936`, `0x21f0e2`, `0x11c986`, `0x2208c7`); the named ones read the rain (+4). The game's own rule for flames in
rain, program `extinguish`: rain × (1 − a float of the entity, the cover over it [guess]), below 0.1 a branch of its
own.

It is the game function `weather.sampleAt` (sigdb `weather/SampleAt`, feature `weather.sample`). It takes and drops a
reference to the resource: call it on the tick thread. Of the `WorldTransform` it reads the position (32.32 fixed, y
up).

## Weather instances and the cloud drift

A running instance is found by its handle (the layer's `cur` and `prev`, [time.md](time.md)) in a table of the
`WeatherSystem`: slot = low 16 bits, page = slot >> the byte at `+0x50`, entry = slot & `+0x60`, pages `+0x28`, page
count `+0x30`; a page record is 64 B (entries `+8`, count `+0x10`); an entry is 72 B in the server exe and **80 B in
the client exe's copy** of the sampler; its first u32 (low 31 bits) must equal the handle's high 16; the instance
follows at `+8`. [dis]

| Instance offset | Field |
|---|---|
| `+0x00` | layer (u8; 0 = the clouds over the whole world) |
| `+0x01` | phenomenon (u8, the index in the resource's table) |
| `+0x08` | spawn place (three s64, 32.32) |
| `+0x20` | rotation (f32, radians, rolled 0 to 2π) |
| `+0x24` | radius (f32) |
| `+0x28` | move speed (f32, m/s of the weather's clock) |
| `+0x30`, `+0x38` | spawn and despawn time (s64, the weather's clock) |

Its place is spawn place + (cos r, 0, sin r) × speed × age, so the compass heading (0 north +z, 90 east +x) is
atan2(cos r, sin r) (`cosf` S `0xb76780`, `sinf` S `0xb76f60`). The same fields as
`weather::save_v0::WeatherSavedLayerInstance`, so it is saved with the world (not checked after a restart).

Speeds [data] (`WeatherSystemResource` `2dcf7ad7-…`): clouds 10 to 35; rain and snow fronts 0 to 5; debug entries 0.
The only phenomenon with the Blizzard effect, `debug_blizzard`, lies in no layer's roll.

**Fade.** The game fades an instance in over its phenomenon's spawn fade (`+0x58` of the 176-byte record) and out,
towards its despawn time, over the despawn fade (`+0x60`): clamp(to − from, 0, duration) / duration, the subtraction
saturating at the ends of s64 (S `0x1c87f0`); 1 without a fade. Kiln's drift is the layer's `prev` and `cur` blended by
these weights, the heading the shorter way round, so it turns over the game's fade instead of jumping.

## Signatures

Probe `@time.weather_instances`, inside `weather/SampleAt`, captures `time/weather.inst_shift`, `inst_mask`,
`inst_page_count`, `inst_pages`, `inst_phenomenon`, `inst_rotation`, `inst_speed`, `inst_spawned`, `inst_despawn`;
`inst_stride` is pinned by the pattern itself (72, client 80). The same probe captures the phenomenon record's fade
times, `res_phen_spawn_fade` and `res_phen_despawn_fade`, where the sampler reads them; the record's size is
`res_phenomenon_stride`, `kiln.time`'s. The page records (64 B, entries `+8`, count `+0x10`) are bytes of the pattern:
a build where they differ has no `time.wind`. The client exe calls out for an instance's place and
fade where the server computes them in line, so `client.d/time.json` has its own patterns and two captured helpers.
Each pattern matches exactly once on server 26430253, 27054986, 27094742, 27235125 and 27410843 and on client
26430625, 27054636, 27063612, 27093864, 27234833 and 27410447, with the same offsets on all.

## Only the real game can show

- Whether the clouds in the sky go the way the drift's heading says.
- The drift over ten minutes of held `clouds_overcast`: the same within an entry, turning at a roll.
- `WeatherAt` inside and outside a rain front against the rain seen, and up a snowy mountain.
- Whether the drift is the same after a save and a restart.
- Whether the world setting "weather frequency: disabled" also stops the cloud entries.
