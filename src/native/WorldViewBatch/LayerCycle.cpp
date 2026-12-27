// b640 simulation recovery pages. The managed side retains all list growth,
// callback-bearing work and lifetime management. A refusal is write-free.
#include <cstdint>
#include <cstring>
#include <immintrin.h>

namespace {
using u16=std::uint16_t;
using u32=std::uint32_t;
using u64=std::uint64_t;
using i32=std::int32_t;
struct Tile { u32 xy; i32 id; };
static_assert(sizeof(Tile)==8 && sizeof(void*)==8);

template<int N>
void prefix(u16 (&values)[N]) {
    u16 base=0;
    for(int j=0;j<N;++j) {
        const auto n=values[j];
        values[j]=base;
        base=static_cast<u16>(base+n);
    }
}
}

extern "C" __declspec(dllexport) int wave_cycle_abi() noexcept { return 0x00010808; }

// Equal distinguishable entries must be left to the game's unstable sort.
// Never mutate the input until the final order has been proven.
extern "C" __declspec(dllexport) int wave_cycle_sort(Tile* input,i32 count) noexcept {
    if(count<80 || count>1024 || !input) return 0;
    alignas(64) Tile first[1024],second[1024];
    alignas(64) u16 a[256]{},b[256]{},c[512]{},d[64]{};
    u32 high=0;
    for(int i=0;i<count;i++) {
        const auto key=static_cast<u32>(input[i].id);
        if(key>0x7fffffffu) return 0;
        high|=key;
        ++a[key&255u];
        ++b[(key>>8)&255u];
        ++c[(key>>16)&511u];
        ++d[key>>25];
    }
    prefix(a); prefix(b); prefix(c);
    for(int i=0;i<count;i++) first[a[input[i].id&255]++]=input[i];
    for(int i=0;i<count;i++) second[b[(first[i].id>>8)&255]++]=first[i];
    for(int i=0;i<count;i++) first[c[(second[i].id>>16)&511]++]=second[i];
    auto sorted=first;
    if(high>>25) {
        prefix(d);
        for(int i=0;i<count;i++) second[d[first[i].id>>25]++]=first[i];
        sorted=second;
    }
    for(int i=1;i<count;i++)
        if(sorted[i-1].id==sorted[i].id && sorted[i-1].xy!=sorted[i].xy) return 0;
    std::memcpy(input,sorted,sizeof(Tile)*count);
    return high>>24 ? 2:1;
}

// Destinations are already offset to their current list lengths. Every
// lane has ceil(n/8) free slots and cannot alias the source. New tiles are
// assigned in arrival order using the global number waiting after enqueue.
extern "C" __declspec(dllexport) int wave_cycle_enqueue(const Tile* input,i32 n,u64* bits,i32 words,
    i32 total,Tile** streams,i32* added) noexcept {
    if(!input || !bits || !streams || !added || words<=0 || n<32 || n>1048576) return -1;
    const auto hi=static_cast<u32>(words);
    for(int i=0;i<8;i++) if(!streams[i]) return -1;
    for(int i=0;i<n;i++) {
        const auto key=static_cast<u32>(input[i].id);
        if(key>0x7fffffffu || (key>>6)>=hi) return -1;
        if(i<16) _mm_prefetch(reinterpret_cast<const char*>(bits+(key>>6)),_MM_HINT_T0);
    }
    int count=0;
    for(int i=0;i<n;i++) {
        if(i+16<n) _mm_prefetch(reinterpret_cast<const char*>(bits+(input[i+16].id>>6)),_MM_HINT_T0);
        auto key=input[i].id;
        auto& word=bits[key>>6];
        auto flag=u64{1}<<(key&63);
        if(word&flag) continue;
        word|=flag;
        auto slot=(static_cast<u32>(total)+static_cast<u32>(++count))&7u;
        streams[slot][added[slot]++]=input[i];
    }
    return count;
}
