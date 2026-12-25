// SPDX-License-Identifier: MIT
// Compass strip size and limit holds (since 1.0, kiln#427): applies to Kiln's own drawn compass strip only, never the
// game's own compass. Pure, header-only, shared by markers.cpp, surfaces.cpp and host tests (surfaces_test.cpp).
// Newest-set hold wins across owners; dropping or retiring an owner falls back to the previous owner's hold, then
// defaults (scale 1.0, no limit). Scale and holder reads on the render frame are single atomic loads.
#ifndef KILN_MARKERS_COMPASS_CONTROL_H
#define KILN_MARKERS_COMPASS_CONTROL_H
#include <atomic>
#include <cmath>
#include <cstdint>
#include <limits>
#include <mutex>
#include <unordered_set>
#include <utility>
#include <vector>

#include "compass.h"
#include "services/kiln_markers.h"

namespace kmk {

constexpr uint32_t kCompassLimitFlags =
    KILN_MARKER_COMPASS_MAX_COUNT | KILN_MARKER_COMPASS_MAX_DISTANCE | KILN_MARKER_COMPASS_KEEP_PRIORITY;

// What an owner is warned about once each (note_scale_warn).
enum ScaleWarning : uint32_t { kWarnMapScale = 0, kWarnMarkerScale = 1, kWarnSentScale = 2, kWarnStripScale = 3, kScaleWarnings = 4 };

struct CompassLimitState {
    bool active = false;
    uint32_t flags = 0;
    uint32_t max_count = 0;
    float max_distance = 0;
    int32_t keep_priority_at_least = 1;
    KilnOwner holder = 0;
};

class CompassControl {
public:
    // scale == 0 drops the owner's hold; any other value is normalized to [kMinMarkerScale, kMaxMarkerScale]
    // (negative/NaN/-Inf -> 1.0) so a bad scale never crashes or breaks the strip.
    KilnResult set_scale(KilnOwner owner, double scale, bool* adjusted = nullptr, double* applied = nullptr) {
        if (adjusted) *adjusted = false;
        if (applied) *applied = 0.0;
        if (!owner) return KILN_ERR_INVALID_ARGUMENT;
        const bool drop = (scale == 0.0);
        bool adj = false;
        const double norm = drop ? 0.0 : normalize_scale_d(scale, &adj);
        std::lock_guard lk(mu_);
        if (retired_.count(owner)) return KILN_ERR_REVOKED;
        erase_owner(scales_, owner);
        if (!drop) scales_.emplace_back(owner, norm);
        publish_scale_locked();
        if (adjusted) *adjusted = adj;
        if (applied) *applied = norm;
        return KILN_OK;
    }

    double scale() const { return scale_.load(std::memory_order_relaxed); }
    KilnOwner scale_holder() const { return scale_holder_.load(std::memory_order_relaxed); }
    void get_scale(double* scale, KilnOwner* holder) const {
        std::lock_guard lk(mu_);
        if (scale) *scale = scales_.empty() ? 1.0 : scales_.back().second;
        if (holder) *holder = scales_.empty() ? 0 : scales_.back().first;
    }

    // limit == nullptr drops the owner's hold; non-null sets or replaces it as newest.
    KilnResult set_limit(KilnOwner owner, const KilnMarkerCompassLimit* limit) {
        if (!owner) return KILN_ERR_INVALID_ARGUMENT;
        CompassLimitState next{};
        if (limit) {
            if (limit->size < sizeof(KilnMarkerCompassLimit)) return KILN_ERR_INVALID_ARGUMENT;
            if ((limit->flags & ~kCompassLimitFlags) != 0 || limit->reserved != 0) return KILN_ERR_INVALID_ARGUMENT;
            if (limit->flags & KILN_MARKER_COMPASS_MAX_DISTANCE) {
                if (!std::isfinite(limit->max_distance) || !(limit->max_distance > 0.0f)) return KILN_ERR_INVALID_ARGUMENT;
                next.max_distance = limit->max_distance + 0.0f;
            }
            if (limit->flags & KILN_MARKER_COMPASS_MAX_COUNT) next.max_count = limit->max_count;
            if (limit->flags & KILN_MARKER_COMPASS_KEEP_PRIORITY) {
                if (limit->keep_priority_at_least < -32768 || limit->keep_priority_at_least > 32767) return KILN_ERR_INVALID_ARGUMENT;
                next.keep_priority_at_least = limit->keep_priority_at_least;
            }
            next.active = true;
            next.flags = limit->flags;
            next.holder = owner;
        }
        std::lock_guard lk(mu_);
        if (retired_.count(owner)) return KILN_ERR_REVOKED;
        erase_owner(limits_, owner);
        if (limit) limits_.emplace_back(owner, next);
        has_limit_.store(!limits_.empty(), std::memory_order_relaxed);
        if (limits_.empty()) hidden_.store(0, std::memory_order_relaxed);
        return KILN_OK;
    }

    bool has_limit() const { return has_limit_.load(std::memory_order_relaxed); }

    CompassLimitState limit() const {
        std::lock_guard lk(mu_);
        return limits_.empty() ? CompassLimitState{} : limits_.back().second;
    }

    KilnResult get_limit(KilnMarkerCompassLimit* out, KilnOwner* holder, uint32_t* hidden_count) const {
        if (out && out->size < sizeof(KilnMarkerCompassLimit)) return KILN_ERR_INVALID_ARGUMENT;
        CompassLimitState st = limit();
        if (out) {
            const uint32_t sz = out->size;
            *out = KilnMarkerCompassLimit{};
            out->size = sz;
            if (st.active) {
                out->flags = st.flags;
                out->max_count = st.max_count;
                out->max_distance = st.max_distance;
                out->keep_priority_at_least = st.keep_priority_at_least;
            }
        }
        if (holder) *holder = st.active ? st.holder : 0;
        if (hidden_count) *hidden_count = st.active ? hidden_.load(std::memory_order_relaxed) : 0;
        return KILN_OK;
    }

    void set_hidden(uint32_t count) { hidden_.store(count, std::memory_order_relaxed); }
    uint32_t hidden() const { return hidden_.load(std::memory_order_relaxed); }

    // Returns true the first time a given (owner, kind) pair triggers a scale warning, until the owner is dropped.
    bool note_scale_warn(KilnOwner owner, uint32_t kind) {
        std::lock_guard lk(mu_);
        return scale_warned_.insert(warn_key(owner, kind)).second;
    }

    void drop_owner(KilnOwner owner, bool retiring) {
        if (!owner) return;
        std::lock_guard lk(mu_);
        if (retiring) retired_.insert(owner);
        erase_owner(scales_, owner);
        erase_owner(limits_, owner);
        for (uint32_t k = 0; k < kScaleWarnings; ++k) scale_warned_.erase(warn_key(owner, k));
        publish_scale_locked();
        has_limit_.store(!limits_.empty(), std::memory_order_relaxed);
        if (limits_.empty()) hidden_.store(0, std::memory_order_relaxed);
    }

    void reset_for_tests() {
        std::lock_guard lk(mu_);
        scales_.clear();
        limits_.clear();
        retired_.clear();
        scale_warned_.clear();
        publish_scale_locked();
        has_limit_.store(false, std::memory_order_relaxed);
        hidden_.store(0, std::memory_order_relaxed);
    }

private:
    template <class T>
    static void erase_owner(std::vector<std::pair<KilnOwner, T>>& v, KilnOwner owner) {
        for (auto it = v.begin(); it != v.end(); ++it) {
            if (it->first == owner) {
                v.erase(it);
                return;
            }
        }
    }

    void publish_scale_locked() {
        scale_.store(scales_.empty() ? 1.0 : scales_.back().second, std::memory_order_relaxed);
        scale_holder_.store(scales_.empty() ? 0 : scales_.back().first, std::memory_order_relaxed);
    }

    mutable std::mutex mu_;
    std::vector<std::pair<KilnOwner, double>> scales_;
    std::vector<std::pair<KilnOwner, CompassLimitState>> limits_;
    std::unordered_set<KilnOwner> retired_;
    static uint64_t warn_key(KilnOwner owner, uint32_t kind) { return (owner << 2) ^ static_cast<uint64_t>(kind); }
    std::unordered_set<uint64_t> scale_warned_;
    std::atomic<double> scale_{1.0};
    std::atomic<KilnOwner> scale_holder_{0};
    std::atomic<bool> has_limit_{false};
    std::atomic<uint32_t> hidden_{0};
};

inline CompassControl& compass_control() {
    static CompassControl* c = new CompassControl;
    return *c;
}

}  // namespace kmk
#endif
