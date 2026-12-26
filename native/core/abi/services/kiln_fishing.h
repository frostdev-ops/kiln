/* SPDX-License-Identifier: MIT
 * kiln.fishing v1 (since 1.0): server-authoritative fishing catch count factors, layered rules and cancelable
 * FishCaughtEvent, published by kiln-items.dll next to kiln.items. Server world only (a dedicated server, or the
 * server world of a hosting client); works with 33.x and unmodified clients without any wire-format change.
 *
 * The mid-hook at fishing/WaitForLootFishAddItemCall installs lazily on the first non-default registry catchCountFactor,
 * catch rule, or catch-event subscriber. When no subscriber is registered, the hook applies registry factors and catch
 * rules directly in the handout step with zero delay. When a subscriber is registered, the hook holds the catch for one
 * tick (leaving WaitForLootFish transition == 0), dispatches subscribers on the tick thread so handlers can inspect the
 * player/spot/item/kind, adjust count, or cancel the catch, and applies the verdict on the next step (with a safety
 * timeout so a player is never stuck in state 37).
 *
 * No hard upper cap is imposed on catch count factors or counts; values above 100 log one warning per owner and run as
 * asked (docs/kiln/modding/limits.md). Every mutator has a matching reader (get_rule, list_rules, get_registry_factor,
 * status).
 *
 * Threads: set_rule, remove_rule, clear_owner, set_registry_factor, register_catch_template, subscribe_catch and
 * unsubscribe_catch on the tick thread (KILN_ERR_WRONG_THREAD elsewhere); available, get_rule, list_rules,
 * get_registry_factor and status on any thread. */
#ifndef KILN_FISHING_H
#define KILN_FISHING_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_FISHING_SERVICE "kiln.fishing"
#define KILN_FISHING_VERSION 1u

/* Classification of a caught item (KilnFishingCatchEvent.catch_kind). */
enum {
    KILN_FISHING_KIND_OTHER = 0,    /* unclassified catch */
    KILN_FISHING_KIND_FISH = 1,     /* Fishable.isFish == true */
    KILN_FISHING_KIND_BOOT = 2,     /* boot / shoe catch (TreasureContainer_Shoe or shoe item) */
    KILN_FISHING_KIND_TREASURE = 3, /* treasure / junk container catch (non-fish, non-boot) */
};

/* Bitmask of catch kinds a rule matches (KilnFishingRule.kind_mask). */
enum {
    KILN_FISHING_MASK_FISH = 1u,
    KILN_FISHING_MASK_BOOT = 2u,
    KILN_FISHING_MASK_TREASURE = 4u,
    KILN_FISHING_MASK_OTHER = 8u,
    KILN_FISHING_MASK_ALL = 15u,
};

typedef struct KilnFishingRule {
    uint32_t size;          /* set by caller: sizeof(KilnFishingRule) */
    uint32_t kind_mask;     /* KILN_FISHING_MASK_* bitmask (non-zero; 15 = all kinds) */
    KilnEntity player;      /* 0 = any player, else exact player entity id */
    uint32_t item_id;       /* 0 = any item, else exact ItemId */
    float factor;           /* count multiplier (>= 0, finite; e.g. 3.0f for 3x; ignored when override_count >= 0) */
    int32_t flat_add;       /* flat count added after factor (may be negative; clamped >= 0) */
    int32_t override_count; /* >= 0 sets count directly; -1 uses factor and flat_add */
    uint32_t reserved;      /* 0 */
} KilnFishingRule;          /* 32 bytes */

typedef struct KilnFishingRuleEntry {
    uint32_t size;          /* sizeof(KilnFishingRuleEntry) */
    uint32_t reserved;      /* 0 */
    uint64_t handle;        /* rule handle returned by set_rule */
    KilnOwner owner;        /* owner that registered the rule */
    KilnFishingRule rule;   /* rule body */
} KilnFishingRuleEntry;     /* 56 bytes */

typedef struct KilnFishingCatchEvent {
    uint32_t size;                /* sizeof(KilnFishingCatchEvent) */
    uint32_t catch_kind;          /* KILN_FISHING_KIND_* */
    KilnEntity player;            /* player entity id */
    uint32_t item_id;             /* caught ItemId */
    uint32_t base_count;          /* game's original count (1) */
    uint32_t count;               /* mutable: pre-populated with effective count; handler may change (0 cancels) */
    uint32_t canceled;            /* mutable: set to 1 to cancel handout */
    uint32_t reserved;            /* 0 */
    uint8_t spawn_table_guid[16]; /* ServerFishing.selectedSpawnTable GUID (game byte order, zero if unknown) */
} KilnFishingCatchEvent;          /* 48 bytes */

typedef void(KILN_CALL* KilnFishingCatchFn)(KilnFishingCatchEvent* ev, void* user);

typedef struct KilnFishingStatus {
    uint32_t size;                    /* set by caller: sizeof(KilnFishingStatus) */
    uint32_t available;               /* 1 when fishing.catch_count resolved and has not faulted */
    uint32_t hooked;                  /* 1 when the WaitForLootFish mid-hook is installed */
    uint32_t faulted;                 /* 1 when hook installation or execution faulted */
    uint32_t active_registry_factors; /* catch templates with a registry catchCountFactor != 1 */
    uint32_t active_rules;            /* active catch rules */
    uint32_t subscribers;             /* active catch event subscribers */
    uint32_t reserved;                /* 0 */
    uint64_t catches_seen;            /* catches processed by the hook */
    uint64_t catches_modified;        /* catches whose count differed from base_count */
    uint64_t catches_canceled;        /* catches canceled (count == 0 or canceled == 1) */
    uint64_t held_timeouts;           /* held catches released on safety timeout */
    uint64_t faults;                  /* SEH faults caught in the hook */
    KilnStr detail;                   /* static diagnostic text ("" when available and healthy) */
} KilnFishingStatus;                  /* 88 bytes */

typedef struct KilnFishingApi {
    KilnServiceHeader header; /* { sizeof(KilnFishingApi), KILN_FISHING_VERSION } */
    /* 1 when fishing.catch_count resolved on this build and has not faulted. Any thread. */
    uint32_t(KILN_CALL* available)(void);
    /* Adds an owner-scoped catch count rule and lazily installs the hook. Tick thread. */
    KilnResult(KILN_CALL* set_rule)(KilnOwner owner, const KilnFishingRule* rule, uint64_t* out_handle);
    /* Removes a rule by handle. Tick thread. */
    KilnResult(KILN_CALL* remove_rule)(uint64_t handle);
    /* Drops every rule and catch-event subscriber owned by owner. Tick thread. */
    KilnResult(KILN_CALL* clear_owner)(KilnOwner owner);
    /* Reads a single active rule by handle (KILN_ERR_NOT_FOUND if absent). Any thread. */
    KilnResult(KILN_CALL* get_rule)(uint64_t handle, KilnFishingRule* out);
    /* Lists all active rules; writes total count to out_count (may pass capacity=0 to query count). Any thread. */
    KilnResult(KILN_CALL* list_rules)(KilnFishingRuleEntry* buf, uint32_t capacity, uint32_t* out_count);
    /* Registry back-end setter for fishing.catchCountFactor: factor < 0 removes the registry layer for template_guid;
     * >= 0 sets it (1.0 is game default; non-1 lazily installs hook). NaN/Inf -> KILN_ERR_INVALID_ARGUMENT. Tick thread. */
    KilnResult(KILN_CALL* set_registry_factor)(const uint8_t template_guid[16], float factor, KilnOwner owner);
    /* Reads the registry catchCountFactor for template_guid (*out_has_registry = 0 and *out_factor = 1.0f if unset). Any thread. */
    KilnResult(KILN_CALL* get_registry_factor)(const uint8_t template_guid[16], float* out_factor, uint32_t* out_has_registry);
    /* Registers catch kind (KILN_FISHING_KIND_*) for a catch template GUID (optional metadata cache). Tick thread. */
    KilnResult(KILN_CALL* register_catch_template)(const uint8_t template_guid[16], uint32_t catch_kind);
    /* Subscribes to cancelable/mutable catch events on the tick thread; lazily installs hook. Tick thread. */
    KilnResult(KILN_CALL* subscribe_catch)(KilnOwner owner, KilnFishingCatchFn fn, void* user, uint64_t* out_handle);
    /* Removes a catch-event subscription by handle. Tick thread. */
    KilnResult(KILN_CALL* unsubscribe_catch)(uint64_t handle);
    /* Diagnostics snapshot. Any thread. */
    KilnResult(KILN_CALL* status)(KilnFishingStatus* out);
} KilnFishingApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnFishingRule) == 32 && sizeof(KilnFishingRuleEntry) == 56 &&
                  sizeof(KilnFishingCatchEvent) == 48 && sizeof(KilnFishingStatus) == 88,
              "kiln.fishing v1 records");
#endif
#endif /* KILN_FISHING_H */
