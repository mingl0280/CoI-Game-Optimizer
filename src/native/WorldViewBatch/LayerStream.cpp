// Verified non-callback rows of one b640 material page. Input arrays are
// owned by the simulation and pinned only for this synchronous call.
// The caller splits on 64-tile word boundaries and validates every tile
// index in the page. It alone owns overflow IDs, events and queue order.
#include <cstdint>
#include <cstddef>
#include <immintrin.h>
namespace {
using u32=std::uint32_t;
using i32=std::int32_t;
using u64=std::uint64_t;
using u16=std::uint16_t;
using u8=std::uint8_t;
struct Tile { u32 xy; i32 id; };
struct Layers { i32 count; u32 raw[4]; i32 overflow; };
struct Row { i32 kind; u32 enqueue,spill; Layers next; };
static_assert(sizeof(Tile)==8 && sizeof(Layers)==24 && sizeof(Row)==36);
enum Kind { Barrier=-2, Stock=-1, Idle=0, Move=1, Insert=2, Remove=3, Replace=4, Push=5 };

inline bool grow(u32& raw,u32 amount) {
    if ((raw>>8)+amount>0xffffffu) return false;
    raw+=amount<<8;
    return true;
}
inline void collapse(Layers& m,int k) {
    for(int i=k;i<3;++i) m.raw[i]=m.raw[i+1];
    m.raw[3]=0;
    --m.count;
}
inline int change(Layers& m,int i,u32 height,u32 dst,u32 amount,i32 limit,u32& spill) {
    const bool above=i>0 && (m.raw[i-1]&255u)==dst;
    const bool below=i<3 && (m.raw[i+1]&255u)==dst;
    if(height>amount) {
        if(above || (below && static_cast<i32>(height)<=limit)) {
            if(!grow(m.raw[above?i-1:i+1],amount)) return Barrier;
            m.raw[i]-=amount<<8;
            return Move;
        }
        if(m.count==INT32_MAX) return Barrier;
        m.raw[i]-=amount<<8;
        if(m.count>=4) spill=m.raw[3];
        for(int k=3;k>i;--k) m.raw[k]=m.raw[k-1];
        m.raw[i]=(amount<<8)|dst;
        return ++m.count>4 ? Push : Insert;
    }
    if(m.count>4) return Stock;
    if(!above && !below) {
        m.raw[i]=(height<<8)|dst;
        return Replace;
    }
    if(!grow(m.raw[above?i-1:i+1],height)) return Barrier;
    collapse(m,i);
    if(above && below) {
        if(!grow(m.raw[i-1],m.raw[i]>>8)) return Barrier;
        collapse(m,i);
    }
    return Remove;
}

inline int classify(Row& out,const i32* rates,const u8* target,const u8* callbacks,
    int types,i32 depth,i32 limit) {
    auto& m=out.next;
    if(m.count<=0) return Barrier;
    for(int k=0;k<4 && k<m.count && depth>0;++k) {
        const u32 raw=m.raw[k];
        const i32 id=raw&255;
        if(id>=types) return Barrier;
        const auto rate=rates[id];
        if(rate>0) {
            if(callbacks[id] || !target[id] || !(raw>>8)) return Barrier;
            return change(m,k,raw>>8,target[id],static_cast<u32>(rate),limit,out.spill);
        }
        depth-=static_cast<i32>(raw>>8);
    }
    return Idle;
}
inline void fetch(const void* p) { _mm_prefetch(static_cast<const char*>(p),_MM_HINT_T0); }
inline u64 mask(int id) { return u64{1}<<(id&63); }
} // namespace

extern "C" __declspec(dllexport) int wave_layer_abi() noexcept {
    return 0x10000 | (static_cast<int>(sizeof(Row))<<8) | static_cast<int>(sizeof(Layers));
}

extern "C" __declspec(dllexport) void wave_layer_read(const Tile* tiles,int n,
    const u16* flags,const Layers* maps,const u64* pending,const i32* dry,const i32* wet,
    const u8* targets,const u8* callbacks,int types,int depth,int limit,Row* output,int lead) noexcept {
    for(int i=0;i<n;++i) {
        if(lead>0 && i+lead<n) {
            const int next=tiles[i+lead].id;
            fetch(flags+next);
            fetch(maps+next);
            fetch(pending+(next>>6));
        }
        const int id=tiles[i].id;
        auto& r=output[i];
        r.spill=0;
        r.next=maps[id];
        r.kind=classify(r,(flags[id]&4)?wet:dry,targets,callbacks,types,depth,limit);
        r.enqueue=(r.kind>Idle && !(pending[id>>6]&mask(id)))?1u:0u;
    }
}

// All lanes receive disjoint words. A stock row was already written by
// the original converter. The dirty bit survives frame boundaries: avoid
// taking exclusive ownership of a line that would not change.
extern "C" __declspec(dllexport) int wave_layer_commit(const Tile* tiles,int n,
    const Row* plan,Layers* maps,u64* inQueue,u64* changed,u64* pending,int lead,int* spared) noexcept {
    int groups=0,unchanged=0;
    for(int i=0;i<n;) {
        int key=tiles[i].id>>6;
        u64 clear=0,set=0;
        do {
            if(lead>0 && i+lead<n) {
                int j=tiles[i+lead].id;
                fetch(inQueue+(j>>6));
                fetch(changed+(j>>6));
                fetch(pending+(j>>6));
            }
            int id=tiles[i].id;
            const auto& r=plan[i];
            if(r.kind>=Idle) {
                clear|=mask(id);
                if(r.kind>Idle) {
                    maps[id]=r.next;
                    set|=mask(id);
                }
            }
            ++i;
        } while(i<n && (tiles[i].id>>6)==key);
        if(clear) inQueue[key]&=~clear;
        if(set) {
            if((changed[key]&set)==set) ++unchanged;
            else changed[key]|=set;
            if((pending[key]&set)!=set) pending[key]|=set;
        }
        ++groups;
    }
    *spared=unchanged;
    return groups;
}
