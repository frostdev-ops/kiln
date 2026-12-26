# SPDX-License-Identifier: MIT
# Sample native mod that wraps one call of the game by its name (kiln.gate.functions wrap_call):
# bin/samples/native-wrap-call/{native-wrap-call.dll, native.json}. Install as a drop-in:
# <game>/kiln/native/native-wrap-call/. It changes play: a body falls at half its fastest speed.
add_library(kiln-native-wrap-call SHARED mod.cpp)
target_include_directories(kiln-native-wrap-call PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(kiln-native-wrap-call PROPERTIES OUTPUT_NAME native-wrap-call
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/samples/native-wrap-call")
configure_file(native.json "${CMAKE_BINARY_DIR}/bin/samples/native-wrap-call/native.json" COPYONLY)
