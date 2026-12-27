#include <cstdint>
#include <cstring>
#include <cstddef>
#if defined(_MSC_VER)
#define TP_EXPORT extern "C" __declspec(dllexport)
#define TP_INLINE __forceinline
#else
#define TP_EXPORT extern "C" __attribute__((visibility("default")))
#define TP_INLINE inline
#endif

namespace flux_pinned { struct Image; }
extern "C" int fp_pump(flux_pinned::Image*,int,int,int) noexcept;
extern "C" int __cdecl mill_idle(const void* layout,const void* row) noexcept;
#ifdef CSL_MILL_BOOK
extern "C" int __cdecl mb_cursor(const void* layout,const void* row,int position) noexcept;
#if defined(CSL_TIDE)
extern "C" int __cdecl mb_coast(const void*,const void*,int) noexcept;
#endif
#endif

namespace flux_pass {
using word=std::uintptr_t;
using u8=std::uint8_t;
using u16=std::uint16_t;
using u32=std::uint32_t;
using i32=std::int32_t;
struct Row {
    int type, end;  // 0 observer, 1 T/Z, 2 mill, 3 lift, 4 store
    const word* data;
};
struct Window {
    flux_pinned::Image* graph;
    Row* rows;
    const word* actual;
    const word* owners;
    const void* layout;
    int size,flags;
    int calls,lanes,runs,mills,lifts,stores,rotation,liftHeld,storeHeld,miss,joined,mismatch;
    int working,drawing;
};
static_assert(sizeof(Row)==16 && sizeof(Window)==104);
constexpr int Slots=44;

// The table contains addresses of individually pinned values. Never treat
// an object identity read from a slot as an address.
template<class T> TP_INLINE T read(word p) noexcept {
    T v; std::memcpy(&v,reinterpret_cast<const void*>(p),sizeof(T)); return v;
}
template<class T> TP_INLINE void put(word p,T v) noexcept {
    std::memcpy(reinterpret_cast<void*>(p),&v,sizeof(T));
}
TP_INLINE bool gate(const word* p) noexcept {
    return p[4] && read<u16>(p[4])==p[3]+1 && read<word>(p[0])==p[1] && read<u8>(p[2])==p[3];
}
TP_INLINE bool lift(const word* p,Window& w) noexcept {
    if(read<u8>(p[0]) || read<int>(p[2])!=3 || read<word>(p[7])!=p[8] ||
       read<word>(p[10])!=p[11] || (p[12] && read<word>(p[12])!=p[13])) return false;
    if(read<u8>(p[1])) {
        const int amount=read<i32>(p[3]);
        if(read<i32>(p[4])>0 || (read<u32>(p[5]) && amount<read<i32>(p[6]))) return false;
        if(amount>0) {
            // Exactly one queued item cannot merge. If it is not due yet
            // stock does nothing. If due, its sealed inlet rejects it and
            // enqueue-first restores the same head and count (no version).
            if(!p[15] || !p[20] || read<word>(p[15])!=p[16] || read<i32>(p[17])!=1 ||
               read<word>(p[18])!=p[19] || !read<u8>(p[20]) || !gate(p+21)) return false;
            ++w.liftHeld;
        }
    }
    // Every supported animation state Pause() is either a no-op or
    // resets its speed. Pause never clears utilization or progress.
    if(p[14]) put<i32>(p[14],0);
    put<u8>(p[9],1);
    return true;
}
TP_INLINE bool storage(const word* p,Window& w) noexcept {
    if(read<u8>(p[0]) || read<int>(p[2])!=3 || read<i32>(p[3]) ||
       read<u8>(p[12]) || read<u8>(p[13]) || read<i32>(p[14]) ||
       read<u32>(p[15]) || read<u32>(p[16]) || read<u32>(p[17]) || read<u32>(p[18]) ||
       read<word>(p[19])!=p[21] || read<word>(p[20])!=p[22] ||
       read<i32>(p[23]) || read<i32>(p[24])) return false;
    if(!read<u8>(p[1])) return true;
    if(read<i32>(p[4])>0 && read<word>(p[5])) return false;
    if(read<word>(p[8])) return false;
    if(read<u8>(p[6]) && !read<u8>(p[7])) return true;
    auto buffer=read<word>(p[9]);
    if(!buffer) return true;
    if(buffer!=p[25] || !p[26] || read<i32>(p[39])>0) return false;
    if(read<i32>(p[26])<=0) return true;
    if(read<word>(p[10])!=p[31]) return false;
    if(!p[27]) return true; // No connected outputs
    if(p[27]!=1 || !p[28] || read<word>(p[29])!=p[30] || !gate(p+32) ||
       !read<u8>(p[37]) || read<u8>(p[38]) || read<u16>(p[40])!=p[41] || read<word>(p[42])!=p[43]) return false;
    // A full failed rotation through the single port still writes both
    // cursors, even for a plain product.
    put<i32>(p[11],0);
    put<u32>(p[28],read<u32>(p[28])+1u);
    ++w.storeHeld;
    return true;
}
}
#include "Valve.hpp"
TP_EXPORT int tp_check(int window,int row,int slots) noexcept {
    using namespace flux_pass;
    return window==sizeof(Window) && row==sizeof(Row) && slots==Slots ? 0x4612:0;
}

// Called at a real roster cursor. All lookups of mutable data occur in
// roster order. On any uncertainty return the first unvisited item, with
// no write at that item and no deferred work for any visited item.
TP_EXPORT int tp_pump(flux_pass::Window* state,int i,int sent) noexcept {
    using namespace flux_pass;
    if(!state || i<0 || i>=state->size || sent<0 || !state->graph) return i;
    Window& w=*state;
    ++w.calls;
    bool seen=false;
    const int start=i;
    while(i<w.size) {
        auto& r=w.rows[i];
        const int tag=r.type&7;
        if(!tag) break;
        if(w.actual[i]!=w.owners[i]) { ++w.mismatch; break; }
        if(tag==1) {
            const auto end=r.end;
            if(end<=i || end>w.size) break;
            // No managed execution can alter this backing array while
            // the native prefix runs. Check every identity, not just the
            // first one in a speculative range.
            if(end-i>1 && std::memcmp(w.actual+i+1,w.owners+i+1,(end-i-1)*sizeof(word))!=0) {
                ++w.mismatch;
                break;
            }
            int next=fp_pump(w.graph,sent,sent+(end-i),w.flags);
            int n=next-sent;
            if(n>0) {
                w.lanes+=n;
                if(i+n==end) ++w.runs;
                if(seen) ++w.joined;
                seen=true;
                sent=next;
                i+=n;
            }
            if(i!=end) break;
            continue;
        }
        bool done=false;
        if(tag==2) {
#ifdef CSL_MILL_BOOK
            int result=
#if defined(CSL_TIDE)
                r.end==-771?mb_coast(w.layout,r.data,i):
#endif
                mb_cursor(w.layout,r.data,i);
#else
            int result=mill_idle(w.layout,r.data);
#endif
            if(result) {
                ++w.mills;
                if((result&3)==3) {
                    ++w.working;
                    if(result&1024) ++w.drawing;
                    result&=1023;
                }
                for(int mask=result>>2;mask;mask&=mask-1) ++w.rotation;
                done=true;
            }
        } else if(tag==3) {
            if((done=lift(r.data,w))) ++w.lifts;
        } else if(tag==4) {
            // q[18] is the b640 StorageBuffer subtype. It only participates
            // in the extended path with live product and port-list guards.
            if((r.end!=valve::Marker || !r.data[Slots+18]) && (done=storage(r.data,w))) ++w.stores;
        }
        if(!done && r.end==valve::Marker && (tag==3 || tag==4)) {
            auto& v=*reinterpret_cast<valve::Meter*>(r.data[Slots]);
            if(v.enabled) {
                if(tag==3 && valve::liftExtended(r.data,v)) { ++w.lifts; done=true; }
                if(tag==4 && valve::storeExtended(r.data,v)) { ++w.stores; done=true; }
            }
        }
        // This bit only controls starting a future burst. Never use it
        // to assume a result or to bypass a live check.
        r.type=done?tag:tag|8;
        if(!done) break;
        ++i;
    }
    if(start==i) ++w.miss;
    return i;
}
