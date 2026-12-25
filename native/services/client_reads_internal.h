/* SPDX-License-Identifier: MIT
 * kiln.internal.client_reads.characters and kiln.internal.client_reads.time v1 (Kiln-internal, since 1.0): Kiln.Host says
 * which reads of the game client an installed mod uses, before the main menu (managed/Kiln.Host/GameplayBuildDemand.cs).
 * Until somebody does, or calls the read itself, the service follows nothing of the game for it: no hook, no step.
 * docs/kiln/services/README.md "Kiln-internal tables". */
#pragma once
#include "kiln_api.h"

#define KILN_CLIENT_READS_CHARACTERS_SERVICE "kiln.internal.client_reads.characters" /* kiln-characters.dll */
#define KILN_CLIENT_READS_TIME_SERVICE "kiln.internal.client_reads.time"             /* kiln-time.dll */
#define KILN_CLIENT_READS_VERSION 1u

enum {
    KILN_CLIENT_READ_CHARACTER = 1u, /* KilnCharactersApi.local: Client.TryGetCharacter */
    KILN_CLIENT_READ_PLAYERS = 2u,   /* KilnCharactersApi.client_players: Client.TryGetOtherPlayers */
    KILN_CLIENT_READ_WEATHER = 4u,   /* KilnTimeApi.client_weather: ClientWeather */
};

typedef struct KilnClientReadsApi {
    KilnServiceHeader header;
    /* Starts the reads whose bits this service knows and ignores the others. Any thread; again changes nothing. */
    void(KILN_CALL* demand)(uint32_t reads);
} KilnClientReadsApi;
