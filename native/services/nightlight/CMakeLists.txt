# kiln.nightlight: how bright the game's night is drawn (docs/kiln/services/nightlight.md). Client only.
kiln_service(nightlight nightlight.cpp)
target_include_directories(kiln-nightlight PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}")
