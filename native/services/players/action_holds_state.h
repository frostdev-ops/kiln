// SPDX-License-Identifier: MIT
#pragma once

#include <array>
#include <cstdint>

namespace kiln::actionholds {

inline constexpr uint32_t Move = 1, Glide = 2, Dodge = 4, Build = 8;
inline constexpr uint32_t Attack = 16, Cast = 32, Block = 64, UseItem = 128;
inline constexpr uint32_t ClientRequired = Move | Glide | Dodge | Build;
inline constexpr uint32_t ServerEnforceable = Attack | Cast | Block | UseItem;
inline constexpr uint32_t All = ClientRequired | ServerEnforceable;

// Availability combines the server's installed gates with what the peer advertises. ClientRequired gates need a ready
// matching projection on remote peers; ServerEnforceable gates are authoritative on the server even when an older or
// vanilla peer cannot project them locally.
inline uint32_t effective_available(uint32_t installed, uint32_t peer, bool remote, uint32_t requested) {
    const uint32_t peer_supported = remote ? (peer | (installed & ServerEnforceable)) : installed;
    return installed & peer_supported & requested;
}

struct EquipmentSlotIds {
    uint8_t invalid = 0;
    uint8_t melee_weapon = 1;
    uint8_t tool = 2;
    uint8_t build_tool = 3;
    uint8_t mid_range_weapon = 4;
    uint8_t range_weapon = 5;
    uint8_t spell = 7;
    uint8_t consumable = 36;
};

struct RangedWeaponIds {
    uint8_t bow = 0;
    uint8_t staff = 1;
    uint8_t wand = 2;
    uint8_t state_holster = 0;
    uint8_t state_aim = 1;
    uint8_t state_aim_and_charge = 2;
    uint8_t state_fire = 3;
    uint8_t state_fire_ease_out = 4;
    static constexpr uint8_t Unknown = 0xff;  // kiln-game-value: not a game value: Kiln's own "none yet" mark
};

struct ActionTriggerIds {
    uint16_t primary = 1;
    uint16_t primary_tap = 2;
    uint16_t primary_hold = 3;
    uint16_t heavy = 4;
    uint16_t secondary = 5;
    uint16_t tool = 6;
    uint16_t evade = 7;
    uint16_t block = 8;
    uint16_t parry = 9;
    uint16_t glider = 11;
    uint16_t special_ability = 15;
};

inline uint32_t ranged_action_for(uint8_t weapon_type, const RangedWeaponIds& ids) {
    if (weapon_type == ids.staff || weapon_type == ids.wand) return Cast;
    if (weapon_type == ids.bow) return Attack;
    return 0;
}

inline uint32_t classify_equipment_slot(uint8_t slot, uint8_t last_ranged_type,
                                        const EquipmentSlotIds& sids, const RangedWeaponIds& rids) {
    if (slot == sids.consumable) return UseItem;
    if (slot == sids.spell) return Cast;
    if (slot == sids.mid_range_weapon) {
        const uint32_t ranged = ranged_action_for(last_ranged_type, rids);
        return ranged ? ranged : Cast;
    }
    if (slot == sids.range_weapon) {
        const uint32_t ranged = ranged_action_for(last_ranged_type, rids);
        return ranged ? ranged : Attack;
    }
    if (slot == sids.melee_weapon || slot == sids.tool || slot == sids.build_tool || slot == sids.invalid)
        return Attack;
    return 0;
}

// Classifies an already-running action sequence for Cut enforcement. Returns 0 for non-player-action sequences such as
// HitReaction, Death, Respawn, Jump, Sit, Climb, and Interact so staggers and lifecycle sequences are never aborted.
inline uint32_t classify_running_action(uint16_t trigger, uint8_t item_slot, bool has_item, uint8_t last_ranged_type,
                                        const ActionTriggerIds& tids, const EquipmentSlotIds& sids,
                                        const RangedWeaponIds& rids) {
    if (trigger == tids.block || trigger == tids.parry) return Block;
    if (trigger == tids.evade) return Dodge;
    if (trigger == tids.glider) return Glide;
    // A special ability counts as what its weapon is: the last ranged weapon says nothing about a sword or an axe.
    if (trigger == tids.primary || trigger == tids.primary_tap || trigger == tids.primary_hold ||
        trigger == tids.heavy || trigger == tids.secondary || trigger == tids.tool || trigger == tids.special_ability) {
        if (!has_item) return Attack;
        return classify_equipment_slot(item_slot, last_ranged_type, sids, rids);
    }
    return 0;
}

// Filters RangedWeaponStateMachine::update input and forceHolster flag.
inline void apply_ranged_hold(uint8_t state, uint8_t weapon_type, uint32_t hold_mask, uint32_t cut_mask,
                              const RangedWeaponIds& rids, uint8_t input[4], uint8_t& force_holster) {
    const uint32_t act = ranged_action_for(weapon_type, rids);
    if (!act || !(hold_mask & act)) return;
    if (cut_mask & act) {
        force_holster = 1;
        input[0] = input[1] = input[2] = input[3] = 0;
        return;
    }
    // LetFinish: block starting a new charge/shot from Holster or Aim; allow an in-flight charge/fire to finish
    // without auto-starting a follow-up shot. The special ability (input[3]) is a new action in every state.
    input[3] = 0;
    if (state == rids.state_holster || state == rids.state_aim) {
        input[0] = input[1] = input[2] = 0;
    } else if (state == rids.state_fire || state == rids.state_fire_ease_out) {
        input[0] = 0;
        input[1] = 0;
    }
}

struct PlayerKey {
    uint64_t world = 0;
    uint32_t entity = 0;
    uint64_t connection = 0;
    bool operator==(const PlayerKey&) const = default;
};

// Native entry points and programs share a mutex around this store. The hot path has an independent empty check.
class Holds {
public:
    struct Hold {
        uint64_t id = 0, owner = 0;
        PlayerKey player;
        uint32_t actions = 0;
        uint32_t cut = 0;
        bool remote = false;
    };

    const Hold* find(uint64_t owner, uint64_t id) const {
        if (!owner || !id) return nullptr;
        for (const auto& hold : slots_)
            if (hold.id == id && hold.owner == owner) return &hold;
        return nullptr;
    }

    uint64_t acquire(uint64_t owner, PlayerKey player, uint32_t actions, uint32_t available, bool remote = false,
                     bool cut_running = false) {
        if (!owner || !player.world || !player.entity || !player.connection || !actions || (actions & ~available))
            return 0;
        for (auto& slot : slots_) {
            if (slot.id) continue;
            if (!next_) return 0;
            slot = {next_++, owner, player, actions, cut_running ? actions : 0u, remote};
            ++count_;
            return slot.id;
        }
        return 0;
    }

    bool release(uint64_t owner, uint64_t id) {
        if (!owner || !id) return false;
        for (auto& slot : slots_) {
            if (slot.id != id) continue;
            if (slot.owner != owner) return false;
            erase(slot);
            break;
        }
        return true;
    }

    uint32_t mask(PlayerKey player) const {
        uint32_t result = 0;
        for (const auto& slot : slots_)
            if (slot.id && slot.player == player) result |= slot.actions;
        return result;
    }

    uint32_t cut_mask(PlayerKey player) const {
        uint32_t result = 0;
        for (const auto& slot : slots_)
            if (slot.id && slot.player == player) result |= slot.cut;
        return result;
    }

    struct Snapshot {
        uint64_t newest = 0;
        uint32_t actions = 0;
        uint32_t cut = 0;
    };

    Snapshot snapshot(PlayerKey player) const {
        Snapshot result{};
        for (const auto& hold : slots_) {
            if (!hold.id || !hold.remote || hold.player != player) continue;
            if (hold.id > result.newest) result.newest = hold.id;
            result.actions |= hold.actions;
            result.cut |= hold.cut;
        }
        return result;
    }

    template <class Gone> void remove_if(Gone gone) {
        for (auto& slot : slots_)
            if (slot.id && gone(slot.player)) erase(slot);
    }

    void remove(PlayerKey player) { remove_if([&](PlayerKey key) { return player == key; }); }
    void remove_remote(uint32_t entity, uint64_t connection) {
        for (auto& slot : slots_)
            if (slot.id && slot.remote && slot.player.entity == entity && slot.player.connection == connection)
                erase(slot);
    }
    void clear_remote() {
        for (auto& slot : slots_)
            if (slot.id && slot.remote) erase(slot);
    }
    void retire(uint64_t owner) {
        for (auto& slot : slots_)
            if (slot.id && slot.owner == owner) erase(slot);
    }
    void clear() {
        slots_ = {};
        count_ = 0;
    }
    bool active() const { return count_ != 0; }

private:
    void erase(Hold& slot) {
        slot = {};
        --count_;
    }
    std::array<Hold, 256> slots_{};
    uint64_t next_ = 1;
    uint32_t count_ = 0;
};

// A confirmation covers only the same player incarnation and the holds that existed when it was sent.
// `required_actions` defaults to all actions in `hold` (for peers advertising every bit) or the peer-advertised
// subset (for 33.x peers that project Move|Glide|Dodge|Build while the server enforces Attack|Cast|Block|UseItem).
struct Confirmation {
    PlayerKey player;
    uint64_t newest = 0;
    uint32_t machine = 0, actions = 0;

    bool covers(const Holds::Hold& hold, uint32_t current_machine, uint32_t required_actions = 0) const {
        const uint32_t need = required_actions ? required_actions : hold.actions;
        return hold.remote && machine == current_machine && player == hold.player &&
               hold.id <= newest && (actions & need) == need;
    }
};

// An input held during the hold is never replayed as a new press. Axes and continuous levels can resume immediately.
class InputRearm {
public:
    uint64_t filter(uint64_t raw, uint64_t suppressed, uint64_t edge_actions,
                    std::array<uint64_t, 2> groups = {}) {
        const uint64_t pending = latched_ | (suppressed & edge_actions);
        latched_ = pending & raw;
        // Tap, hold and release may arrive in later frames of the same physical press.
        for (const auto group : groups)
            if ((pending & group) && (raw & group)) latched_ |= group;
        return raw & ~(suppressed | latched_);
    }
    void latch(uint64_t bits) { latched_ |= bits; }
    bool empty() const { return latched_ == 0; }

private:
    uint64_t latched_ = 0;
};

// Only the currently negotiated server link may call update. The receiver supplies its local session and link
// stamps (not properties of a packet). A zero mask remains a revision tombstone until that link or session ends.
class Projection {
public:
    bool update(uint64_t session, uint32_t entity, uint64_t link, uint64_t revision, uint32_t actions,
                uint32_t installed, uint32_t cut = 0) {
        if (!session || !entity || !link || !revision || (actions & ~installed) || (cut & ~actions)) return false;
        if (session < session_ || link < link_) return false;
        if (session == session_ && link == link_ && revision <= revision_) return false;
        session_ = session;
        entity_ = entity;
        link_ = link;
        revision_ = revision;
        actions_ = actions;
        cut_ = cut;
        return true;
    }
    uint32_t mask(uint64_t session, uint32_t entity, uint64_t link) const {
        return session == session_ && entity == entity_ && link == link_ ? actions_ : 0;
    }
    uint32_t cut_mask(uint64_t session, uint32_t entity, uint64_t link) const {
        return session == session_ && entity == entity_ && link == link_ ? cut_ : 0;
    }
    bool matches(uint64_t session, uint32_t entity, uint64_t link, uint64_t revision, uint32_t actions,
                 uint32_t cut = 0) const {
        return session == session_ && entity == entity_ && link == link_ && revision == revision_ &&
               actions == actions_ && cut == cut_;
    }
    uint32_t entity() const { return entity_; }
    void clear() { *this = {}; }

private:
    uint64_t session_ = 0, link_ = 0, revision_ = 0;
    uint32_t entity_ = 0, actions_ = 0, cut_ = 0;
};

}  // namespace kiln::actionholds
