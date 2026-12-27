cmake_minimum_required(VERSION 3.20)
project(SimOptimizerNative LANGUAGES CXX)

if(NOT MSVC OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8 OR NOT CMAKE_VS_PLATFORM_NAME STREQUAL "x64")
    message(FATAL_ERROR "Use a Visual Studio generator with -A x64.")
endif()

find_package(OpenMP REQUIRED COMPONENTS CXX)

# The included implementation files are compiled via the owning source.
# Keep these translation units and switches paired with the managed b640 ABI.
add_library(FluxLive SHARED
    FluxRange/RangeLive.cpp
    Exchange/Exchange.cpp
    Exchange/Mill.cpp
    FluxVault/Vault.cpp
    FleetShift/ShiftMotor.cpp
    FleetMotor/Ridge.cpp
)
target_compile_features(FluxLive PRIVATE cxx_std_20)
target_compile_options(FluxLive PRIVATE /W4 /permissive-)
target_compile_definitions(FluxLive PRIVATE
    CSL_VAULT_MILL=1 CSL_VAULT_DOCKS=1 CSL_VAULT_PLANES=1 CSL_VAULT_NETWORK=1
    CSL_MILL_BOOK=1 CSL_RANGE=1 CSL_STORAGE_PLAN=1
)
target_link_libraries(FluxLive PRIVATE OpenMP::OpenMP_CXX)

add_library(CoISimWave SHARED
    WaveNative/grid.cpp
    WaveNative/rock.cpp
    WorldViewBatch/LayerStream.cpp
    WorldViewBatch/LayerCycle.cpp
)
target_compile_features(CoISimWave PRIVATE cxx_std_17)
target_compile_options(CoISimWave PRIVATE /W4 /permissive-)
target_compile_definitions(CoISimWave PRIVATE
    CSL_AREA_FOLD CSL_TERRAIN_STREAM CSL_TERRAIN_PACKET CSL_TILE_ATLAS CSL_UPHILL
)
set_property(TARGET CoISimWave PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
