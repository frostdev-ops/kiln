# Night light and exposure (client)

Build 27410447, static reading; not checked in the running game. Kiln's night light ([services/nightlight.md](../kiln/services/nightlight.md))
is built on this.

`0x121e10 (out, renderer, LightSetup*, overcast)` computes the sun and moon light once per view. `LightSetup`: `+0` sun yaw, `+4` sun pitch, `+8` moon yaw, `+0xc` moon pitch, `+0x10` colour (mode 2), `+0x1c` mode (0 none, 1 world, 2 fixed light). Sun = `2^(6 - 3*smoothstep(overcast))`, white. Moon = `0.125 * (0.25301, 0.39476, 1.0)`, a constant. Sun fade = `clamp(elevation / 3 deg)`, moon fade = `clamp(-elevation / 3 deg)`, both from the sun's elevation.

Output (0x90 bytes): `+0x00` active direction, `+0x0c` active colour with fade, `+0x1c`/`+0x28` sun direction/colour, `+0x34`/`+0x40` moon direction/colour, `+0x4c`/`+0x58` blended direction/colour for clouds, `+0x70` sun fade, `+0x80` moon fade. The fog and sky pass `0x1c0b30` takes `skyColor0` (sun) and `skyColor1` (moon) from it for the sky and for the sky cube.

`0x1265d0` fills the light factors. As used for bounced light (`0x99d30`): `+0x14` sun, `+0x18` point lights, `+0x1c` GI, `+0x20` emissive, `+0x24..+0x2c` sky.

`0xa61e80` is the automatic exposure. 256 bins at `+0x60`; bin n = log2 luminance `(n-1)/255*24 - 12`, bin 0 counts as 0. The average `a` leaves out the darkest 28 % and the brightest 1 %. `f(a)` = -3 for a <= -10; `0.11042a - 1.8958` to -5.2; `0.52323a + 0.25081` to -0.25; then 0.12. `EV = clamp(clamp(a, -9, 4) - f(a), -10, 10)`, exposure = `0.18 / 2^EV`. Output `+0x3c` main, `+0x40` second (average clamped to -7..4), `+0x44` = 1/main. No reader of `nightAdaptationStrength` was found; the shipped value is 0.

## The fog's own glow

`0x1bded0` builds the height fog's parameters from the fog object's `+0xe4..+0xec` (the glow colour). The game's fog update
(`fog/client.FogUpdate`) stores it there on every update, after copying it from the blended situation, so a factor applied right after
the store holds for that update and nothing has to be put back.

## Where Kiln changes it

Five places, all inside the game's functions, after the store and before the first reader (`sigdb/symbols/client.d/night-light.json`;
`native/services/nightlight/tests/nightlight_sigdb_test.py` checks each on every archived client build):

| Name | In | After | Register |
|---|---|---|---|
| `night/client.LightDone` | `night/client.SunMoonLight` (`0x121e10`), the world's path (light mode 1) only | the output block's two fades are stored | `rdi` = the output block |
| `night/client.SkyLightDone` | `night/client.LightFactors` (`0x1265d0`) | the sky colour is stored | `rdx` = the factors |
| `night/client.EyeHistogram` | `night/client.EyeExposure` (`0xa61e80`), where new data is averaged | before the bins are summed | `rdi` = the exposure object |
| `night/client.EyeDone` | the same function | the exposure and its inverse are stored | `rdi` = the exposure object |
| `night/client.FogGlowStored` | `fog/client.FogUpdate` | the glow is stored | `r14` = the fog object |

The offsets inside the blocks are captured from each build's own instructions (the constants `night/*`). The first four run on the
thread that draws the frame, one after another within one picture; the last where the fog is updated.

## Open

Only the running game can show: the brightness and exposure of an ordinary night (sets the default limit), how dark 0.5, 0.25 and 0
look, whether torches stay as bright, the stars and the moon's disc, the glow of a rainy night, caves, the Shroud and under water,
dusk and dawn, the inventory and map, and a second player without Kiln.
