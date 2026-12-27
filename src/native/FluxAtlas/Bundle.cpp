// Compile this single translation unit in place of the two original sources.
// Preserve both dispatchers and their exported ABI, including fallback.
#include "../FluxPinned/Pinned.cpp"
#include "../FluxPass/Pass.cpp"
#include "Atlas.hpp"
