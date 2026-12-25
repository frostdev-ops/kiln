// SPDX-License-Identifier: MIT
// The real kiln.assets store behind bootpatch_layers_test (bootpatch_layers_assets.cpp): its own translation unit, as the store
// and the boot patch are built against different host shims.
#pragma once
#include <cstddef>
#include <string>

#include "services/kiln_assets.h"

namespace layers {
void start(const KilnAssetKey& key, const void* vanilla, size_t len);  // kiln.assets up; the game has one resource
KilnResult data(const KilnAssetKey* key, const void** ptr, size_t* len);                                          // resource_data
KilnResult put(KilnOwner owner, const KilnAssetKey* key, const void* bytes, size_t len, uint32_t flags);          // resource_put
void mod_replaces(const KilnAssetKey& key, const void* bytes, size_t len);  // a new-SDK mod's whole copy of it
void mod_removed();
std::string served(const KilnAssetKey& key);  // the bytes the game gets
const void* internal_table();                 // kiln.internal.assets: composed_by and serves
bool said(const char* a, const char* b);      // a kiln.log line of kiln.assets with both
}  // namespace layers
