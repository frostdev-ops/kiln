/* SPDX-License-Identifier: MIT
 * kiln.wind (since 0.2.0-dev.33.34): the server weather's cloud drift, the weather at a place, and Kiln's own wind number
 * worked out from them. Served by kiln-time.dll in a table of its own (not at the tail of kiln.time).
 *
 * The game has NO wind: every player's picture shows one fixed breeze, and the server has no wind code. The cloud drift is
 * real game data; the wind number (strength, force) is Kiln's own, by the rule below, and the trees do not follow it.
 *
 * Server world only (a dedicated server, or the game that hosts the world). On a joined client every call answers
 * KILN_ERR_UNAVAILABLE. Nothing here changes anything the game or a player sees.
 *
 * The rule (strength 0..1; drift in metres per second of the weather's clock; rain, snow, blizzard are the weights of
 * weather_at at that place):
 *   d        = clamp01((drift - 10) / 25), and 0 when there is no drift
 *   strength = clamp01(0.10 + 0.40 * d + 0.30 * (rain + snow) + 0.65 * blizzard)
 *   force    = CALM below 0.25, BREEZY below 0.55, STRONG below 0.75, STORM from 0.75
 * The direction is the drift's; with no drift there is none (has_direction 0, dir 0 0), never a made-up one.
 *
 * Directions: world metres, x east, z north; heading 0 north (+z), 90 east (+x). A direction says where the clouds (and
 * Kiln's wind) go TO, not where they come from. */
#ifndef KILN_WIND_H
#define KILN_WIND_H
#include <stdint.h>
#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_WIND_SERVICE "kiln.wind"
#define KILN_WIND_VERSION 1u

enum { KILN_WIND_CALM = 0, KILN_WIND_BREEZY = 1, KILN_WIND_STRONG = 2, KILN_WIND_STORM = 3 };

typedef struct KilnCloudDrift {
    uint32_t size;       /* set by the caller: sizeof(KilnCloudDrift) */
    uint32_t reserved;
    float heading_deg;   /* 0..360 */
    float speed_mps;     /* metres per second of the weather's clock (the day/night clock) */
    float dir_x, dir_z;  /* the unit vector of heading_deg: where the clouds go TO */
} KilnCloudDrift;

typedef struct KilnWeatherAt {
    uint32_t size; /* set by the caller: sizeof(KilnWeatherAt) */
    /* the game's own weights at that place, 0..1, adding up to 1 (keen::WeatherState order) */
    float clear, rain, snow, blizzard;
} KilnWeatherAt;

typedef struct KilnWindAt {
    uint32_t size;          /* set by the caller: sizeof(KilnWindAt) */
    uint32_t force;         /* KILN_WIND_* */
    float strength;         /* 0..1 */
    uint32_t has_direction; /* 0: no cloud drift, heading and dir are 0 */
    float heading_deg;      /* the drift's: where the wind blows TO */
    float dir_x, dir_z;
} KilnWindAt;

typedef struct KilnWindApi {
    KilnServiceHeader header; /* { sizeof(KilnWindApi), KILN_WIND_VERSION } */
    /* The drift of the cloud layer over the whole world, as of the last weather update. Any thread.
     * KILN_ERR_UNAVAILABLE: no server world or its weather has not run yet; KILN_ERR_NOT_FOUND: no cloud layer runs. */
    KilnResult(KILN_CALL* drift)(KilnCloudDrift* out);
    /* The game's own weather sample at a world position (metres). Tick thread (it calls the game).
     * KILN_ERR_UNAVAILABLE as drift; KILN_ERR_WRONG_THREAD; KILN_ERR_INVALID_ARGUMENT (a position that is not finite or is
     * farther than 1,000,000 m from the origin); KILN_ERR_INTERNAL (the game's call faulted: once, then the place reads are
     * off with KILN_ERR_UNAVAILABLE until a restart, and kiln.log says so). */
    KilnResult(KILN_CALL* weather_at)(double x, double y, double z, KilnWeatherAt* out);
    /* Kiln's own wind at a position: the rule above. Tick thread. Same errors as weather_at. */
    KilnResult(KILN_CALL* wind_at)(double x, double y, double z, KilnWindAt* out);
} KilnWindApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnCloudDrift) == 24, "KilnCloudDrift v1");
static_assert(sizeof(KilnWeatherAt) == 20, "KilnWeatherAt v1");
static_assert(sizeof(KilnWindAt) == 28, "KilnWindAt v1");
#endif
#endif
