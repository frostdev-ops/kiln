# SPDX-License-Identifier: MIT
# Sample native mod with its own code in the glide step (docs/kiln/services/rules.md, "Your own code in the glide step"):
# bin/samples/native-glide-push/{kiln-native-glide-push.dll,native.json}.
# Added by native/CMakeLists.txt.
add_library(kiln-native-glide-push SHARED mod.cpp)
target_include_directories(kiln-native-glide-push PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(kiln-native-glide-push PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/samples/native-glide-push")
configure_file(native.json "${CMAKE_BINARY_DIR}/bin/samples/native-glide-push/native.json" COPYONLY)
