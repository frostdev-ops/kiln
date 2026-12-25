// SPDX-License-Identifier: MIT
#include "../action_holds_state.h"

#include <cassert>

using namespace kiln::actionholds;

int main() {
    Holds holds;
    const PlayerKey player{1, 2, 3};
    const PlayerKey rejoined{1, 2, 5};
    const PlayerKey restarted{2, 2, 3};
    assert(!holds.active());
    assert(!holds.acquire(11, player, Move | Build, Move | Glide));
    assert(!holds.active());
    const auto both = holds.acquire(11, player, Move | Glide, Move | Glide);
    const auto second = holds.acquire(22, player, Glide, Move | Glide);
    assert(both && second && both != second);
    assert(holds.mask(player) == (Move | Glide));
    assert(holds.cut_mask(player) == 0);
    assert(!holds.mask(rejoined) && !holds.mask(restarted));
    assert(!holds.release(22, both));
    assert(holds.release(11, both));
    assert(holds.release(11, both));
    assert(holds.mask(player) == Glide);
    holds.retire(11);
    assert(holds.mask(player) == Glide);
    holds.retire(22);
    assert(!holds.active() && !holds.mask(player));

    assert(holds.acquire(22, player, Move, Move));
    holds.remove(player);
    assert(!holds.active());
    const auto next = holds.acquire(22, rejoined, Move, Move);
    assert(next && next != second && !holds.mask(player));
    holds.clear();
    assert(!holds.active());

    // Cut mask union across overlapping holds (one LetFinish, one Cut)
    const auto let_hold = holds.acquire(11, player, Attack | Block, All, false, false);
    const auto cut_hold = holds.acquire(22, player, Cast | Block, All, false, true);
    assert(let_hold && cut_hold);
    assert(holds.mask(player) == (Attack | Cast | Block));
    assert(holds.cut_mask(player) == (Cast | Block));
    assert(holds.release(22, cut_hold));
    assert(holds.mask(player) == (Attack | Block));
    assert(holds.cut_mask(player) == 0);
    holds.clear();

    const auto local = holds.acquire(11, player, Move, Move | Glide);
    assert(local);
    assert(holds.acquire(22, player, Glide, Move | Glide, true));
    assert(holds.acquire(22, rejoined, Glide, Move | Glide, true));
    holds.remove_remote(player.entity, player.connection);
    assert(holds.mask(player) == Move && holds.mask(rejoined) == Glide);
    holds.clear_remote();
    assert(holds.mask(player) == Move && !holds.mask(rejoined));
    holds.clear();

    // 33.x / vanilla / 1.0 availability & confirmation rules
    assert(effective_available(All, All, true, All) == All);                     // 1.0 peer: all 8 actions
    assert(effective_available(All, ClientRequired, true, All) == All);          // 33.x peer (15): 4 projected + 4 server-enforced
    assert(effective_available(All, 0, true, All) == ServerEnforceable);         // vanilla peer (0): 4 server-enforced only
    assert(effective_available(All, 0, true, Move | Attack) == Attack);          // vanilla peer: Move refused, Attack available
    assert(effective_available(All, 0, false, All) == All);                      // host / lab bot: all 8 available

    Holds projected;
    const auto remote = projected.acquire(11, player, Move | Attack, All, true, true);
    const auto baseline = projected.snapshot(player);
    assert(remote && baseline.newest == remote && baseline.actions == (Move | Attack) && baseline.cut == (Move | Attack));
    const Confirmation ack33{player, baseline.newest, 14, Move};                 // 33.x peer only confirms Move
    assert(ack33.covers(*projected.find(11, remote), 14, Move));                 // projected subset satisfied
    assert(!ack33.covers(*projected.find(11, remote), 14, Move | Attack));       // full 1.0 subset not yet confirmed
    assert(!ack33.covers(*projected.find(11, remote), 15, Move));
    assert(!projected.find(22, remote));
    const auto overlap = projected.acquire(22, player, Move, Move, true);
    assert(projected.snapshot(player).newest == overlap);
    assert(!ack33.covers(*projected.find(22, overlap), 14, Move));
    const auto another_world = projected.acquire(11, restarted, Move, Move, true);
    assert(!ack33.covers(*projected.find(11, another_world), 14, Move));
    assert(projected.release(11, remote) && !projected.find(11, remote));

    // InputRearm including Block latching
    constexpr uint64_t jump = uint64_t{1} << 32;
    constexpr uint64_t glide = uint64_t{1} << 37;
    constexpr uint64_t sprint = uint64_t{1} << 54;
    constexpr uint64_t evade = uint64_t{1} << 31;
    constexpr uint64_t block = uint64_t{1} << 30;
    constexpr uint64_t jump_and_glide = jump | glide;
    constexpr uint64_t move_bits = jump | sprint;

    InputRearm keys;
    assert(keys.filter(jump_and_glide, glide, jump_and_glide) == jump);
    assert(keys.filter(jump_and_glide, glide, jump_and_glide) == jump);
    assert(keys.filter(jump_and_glide, 0, jump_and_glide) == jump);
    assert(keys.filter(jump, 0, jump_and_glide) == jump);
    assert(keys.empty());
    assert(keys.filter(jump_and_glide, 0, jump_and_glide) == jump_and_glide);
    assert(keys.filter(sprint | evade, move_bits, jump_and_glide) == evade);
    assert(keys.filter(sprint | evade, 0, jump_and_glide) == (sprint | evade));

    InputRearm block_keys;
    block_keys.latch(block);
    assert(!block_keys.empty());
    assert(block_keys.filter(block, 0, block) == 0);
    assert(block_keys.filter(0, 0, block) == 0 && block_keys.empty());
    assert(block_keys.filter(block, 0, block) == block);

    InputRearm build_keys;
    constexpr uint64_t main = uint64_t{1} << 1, main_release = uint64_t{1} << 2;
    constexpr uint64_t contextual = uint64_t{1} << 3, contextual_hold = uint64_t{1} << 4;
    constexpr uint64_t primary_action = main | main_release, contextual_action = contextual | contextual_hold;
    const std::array build_groups{primary_action, contextual_action};
    const uint64_t building_edges = primary_action | contextual_action;
    assert(!build_keys.filter(main, primary_action, building_edges, build_groups));
    assert(!build_keys.filter(main_release, 0, building_edges, build_groups));
    assert(!build_keys.filter(0, 0, building_edges, build_groups) && build_keys.empty());
    assert(build_keys.filter(main, 0, building_edges, build_groups) == main);
    assert(!build_keys.filter(contextual, contextual_action, building_edges, build_groups));
    assert(build_keys.filter(contextual | contextual_hold | main, 0, building_edges, build_groups) == main);
    assert(!build_keys.filter(0, 0, building_edges, build_groups) && build_keys.empty());
    assert(build_keys.filter(contextual_hold, 0, building_edges, build_groups) == contextual_hold);

    // Projection with cut_mask
    Projection incoming;
    assert(!incoming.update(3, 8, 10, 0, Glide, Move | Glide));
    assert(incoming.update(3, 8, 10, 1, Glide, Move | Glide));
    assert(incoming.mask(3, 8, 10) == Glide && incoming.cut_mask(3, 8, 10) == 0);
    assert(!incoming.mask(4, 8, 10) && !incoming.mask(3, 9, 10) && !incoming.mask(3, 8, 11));
    assert(!incoming.update(3, 8, 10, 1, Move, Move | Glide));
    assert(!incoming.update(3, 8, 10, 2, Build, Move | Glide));
    assert(!incoming.update(3, 8, 10, 2, Move, All, Cast));  // cut bit not subset of actions -> refused
    assert(incoming.update(3, 8, 10, 2, Attack | Cast, All, Attack));
    assert(incoming.mask(3, 8, 10) == (Attack | Cast) && incoming.cut_mask(3, 8, 10) == Attack);
    assert(incoming.matches(3, 8, 10, 2, Attack | Cast, Attack));
    assert(!incoming.matches(3, 8, 10, 2, Attack | Cast, 0));
    assert(incoming.update(3, 8, 10, 3, 0, All));
    assert(!incoming.mask(3, 8, 10) && !incoming.cut_mask(3, 8, 10));
    assert(!incoming.update(3, 8, 10, 2, Glide, All));
    assert(incoming.update(3, 9, 10, 4, Move, Move | Glide));
    assert(incoming.mask(3, 9, 10) == Move && !incoming.mask(3, 8, 10));
    assert(incoming.update(4, 8, 11, 1, Move, Move | Glide));
    assert(incoming.mask(4, 8, 11) == Move);
    incoming.clear();
    assert(!incoming.mask(4, 8, 11));

    // Action classification: equipment slots + running sequences + non-cancellable HitReaction/Death/Respawn
    const EquipmentSlotIds sids{};
    const RangedWeaponIds rids{};
    const ActionTriggerIds tids{};
    assert(classify_equipment_slot(sids.melee_weapon, RangedWeaponIds::Unknown, sids, rids) == Attack);
    assert(classify_equipment_slot(sids.tool, RangedWeaponIds::Unknown, sids, rids) == Attack);
    assert(classify_equipment_slot(sids.invalid, RangedWeaponIds::Unknown, sids, rids) == Attack);
    assert(classify_equipment_slot(sids.spell, RangedWeaponIds::Unknown, sids, rids) == Cast);
    assert(classify_equipment_slot(sids.consumable, RangedWeaponIds::Unknown, sids, rids) == UseItem);
    assert(classify_equipment_slot(sids.mid_range_weapon, RangedWeaponIds::Unknown, sids, rids) == Cast);
    assert(classify_equipment_slot(sids.range_weapon, RangedWeaponIds::Unknown, sids, rids) == Attack);
    assert(classify_equipment_slot(sids.range_weapon, rids.staff, sids, rids) == Cast);
    assert(classify_equipment_slot(sids.mid_range_weapon, rids.bow, sids, rids) == Attack);

    assert(classify_running_action(tids.block, 0, false, RangedWeaponIds::Unknown, tids, sids, rids) == Block);
    assert(classify_running_action(tids.parry, 0, false, RangedWeaponIds::Unknown, tids, sids, rids) == Block);
    assert(classify_running_action(tids.evade, 0, false, RangedWeaponIds::Unknown, tids, sids, rids) == Dodge);
    assert(classify_running_action(tids.glider, 0, false, RangedWeaponIds::Unknown, tids, sids, rids) == Glide);
    assert(classify_running_action(tids.primary, sids.melee_weapon, true, RangedWeaponIds::Unknown, tids, sids, rids) == Attack);
    assert(classify_running_action(tids.primary, sids.consumable, true, RangedWeaponIds::Unknown, tids, sids, rids) == UseItem);
    assert(classify_running_action(tids.primary, sids.spell, true, RangedWeaponIds::Unknown, tids, sids, rids) == Cast);
    // A special ability follows its own item, not the last ranged weapon held.
    assert(classify_running_action(tids.special_ability, 0, false, rids.staff, tids, sids, rids) == Attack);
    assert(classify_running_action(tids.special_ability, sids.melee_weapon, true, rids.staff, tids, sids, rids) == Attack);
    assert(classify_running_action(tids.special_ability, sids.range_weapon, true, rids.bow, tids, sids, rids) == Attack);
    assert(classify_running_action(tids.special_ability, sids.range_weapon, true, rids.staff, tids, sids, rids) == Cast);
    // HitReaction (20), Respawn (21), Death (25), Jump (10), Interact (12) must NEVER be cut!
    for (uint16_t safe : {uint16_t{10}, uint16_t{12}, uint16_t{18}, uint16_t{19}, uint16_t{20}, uint16_t{21}, uint16_t{24}, uint16_t{25}})
        assert(classify_running_action(safe, sids.melee_weapon, true, rids.staff, tids, sids, rids) == 0);

    // Ranged state machine filtering: Bow -> Attack, Staff/Wand -> Cast; LetFinish vs Cut
    {
        uint8_t in[4] = {1, 1, 1, 1}, fh = 0;
        apply_ranged_hold(rids.state_aim_and_charge, rids.bow, Cast, Cast, rids, in, fh);  // Cast hold ignores Bow
        assert(fh == 0 && in[0] == 1 && in[1] == 1);
    }
    {
        uint8_t in[4] = {1, 1, 1, 1}, fh = 0;
        apply_ranged_hold(rids.state_aim, rids.staff, Cast, 0, rids, in, fh);  // LetFinish blocks starting from Aim
        assert(fh == 0 && in[0] == 0 && in[1] == 0 && in[2] == 0 && in[3] == 0);
    }
    {
        uint8_t in[4] = {1, 1, 1, 1}, fh = 0;
        apply_ranged_hold(rids.state_aim_and_charge, rids.staff, Cast, 0, rids, in, fh);  // LetFinish lets charge finish
        assert(fh == 0 && in[0] == 1 && in[1] == 1 && in[2] == 1 && in[3] == 0);  // no new special beside the charge
    }
    {
        uint8_t in[4] = {1, 1, 1, 1}, fh = 0;
        apply_ranged_hold(rids.state_fire, rids.wand, Cast, 0, rids, in, fh);  // LetFinish stops repeat charge after Fire
        assert(fh == 0 && in[0] == 0 && in[1] == 0 && in[2] == 1 && in[3] == 0);
    }
    {
        uint8_t in[4] = {1, 1, 1, 1}, fh = 0;
        apply_ranged_hold(rids.state_aim_and_charge, rids.staff, Cast, Cast, rids, in, fh);  // Cut forces holster immediately
        assert(fh == 1 && in[0] == 0 && in[1] == 0 && in[2] == 0 && in[3] == 0);
    }
}
