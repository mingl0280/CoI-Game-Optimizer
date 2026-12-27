#include <cstdint>
#include <cstddef>
#include <cstring>

// Scalar-only transactions attached to a real roster position. Identity
// tokens from reference fields are compared, never used for address math.
// Every base address is a pinned field supplied separately by the caller.
namespace mill {
using u8=std::uint8_t;
using u16=std::uint16_t;
using u32=std::uint32_t;
using i32=std::int32_t;
using word=std::uintptr_t;
template<class T> inline T get(const u8* p, i32 delta) noexcept {
    T v;
    std::memcpy(&v,reinterpret_cast<const void*>(reinterpret_cast<word>(p)+delta),sizeof(T));
    return v;
}
template<class T> inline void set(u8* p,i32 delta,T v) noexcept {
    std::memcpy(reinterpret_cast<void*>(reinterpret_cast<word>(p)+delta),&v,sizeof(T));
}

enum Field {
    State,Enabled,Workers,Requested,Boosted,Assigned,Computing,Haul,Need,Missing,Speed,
    Maintenance,Power,Recipe,Duration,Done,Waiting,Recipes,Cached,Empty,
    UntilMonth,B,C,D,OutputCount,OutputList,Destroyed,
    Charged,Cost,Surplus,NoPower,Ticks,
    Quantity,Connected,Rotation,Name,Peer,Port,
    FieldCount
};
struct Layout { i32 d[FieldCount]; i32 hundred; };
struct Outlet {
    word id,target;
    u8* base;
    const u16* seal;
    i32 port,index;
};
struct Run;
struct Row {
    u8* base;
    const u8* broken;
    u8* charge;
    word maintenance,meter,outputs;
    const word* slots;
    const Outlet* ports;
    i32 length,reserved;
    const Run* run;
};
static_assert(sizeof(Outlet)==40 && sizeof(Row)==80 && sizeof(word)==8);

// Return a bitmap of the outputs with a provably closed receiver.
// Zero means the list was drained. -1 leaves every field unmodified.
inline int flush(const Layout& l,const Row& r) noexcept {
    const auto d=l.d;
    auto p=r.base;
    if(get<word>(p,d[Haul])) return -1;
    if(get<u8>(p,d[Empty])) return 0;
    if(!r.ports || !r.slots || r.length<=0 || r.length>8 ||
       get<i32>(p,d[OutputCount])!=r.length || get<word>(p,d[OutputList])!=r.outputs) return -1;
    int touched=0;
    for(int j=0;j<r.length;j++) {
        const auto& edge=r.ports[j];
        auto o=edge.base;
        if(!o || r.slots[j]!=edge.id) return -1;
        if(get<i32>(o,d[Quantity])<=0) continue;
        if(!edge.seal || *edge.seal!=edge.port+1 || !get<u8>(o,d[Connected]) ||
           !get<u16>(o,d[Name]) || get<word>(o,d[Peer])!=edge.target ||
           get<u8>(o,d[Port])!=edge.port) return -1;
        touched|=1<<j;
    }
    for(int j=0;j<r.length;j++) if(touched&(1<<j)) {
        auto o=r.ports[j].base;
        set(o,d[Rotation],get<u32>(o,d[Rotation])+1u);
    }
    if(!touched) set(p,d[Empty],u8(1));
    return touched;
}

// Optional b640 stable work commit. Separate addresses are pinned for each
// owner. Object tokens are equality checks only, including array elements.
// All callbacks, recipe ends, special products, dynamic states and recovery
// notifications stop the native cursor before ANY write.
struct Item {
    word identity;
    u8 *destination,*arg,*mult;
    i32 kind,reserved;
};
struct Run {
    u8 *animRef,*statesRef,*paused,*util,*hasUtil,*progress,*hasProgress;
    u8 *utilization,*speed,*category,*lowPower,*lowCompute,*refillPower,*refillCompute;
    u8 *consumed,*bucket;
    word animator,states;
    const word* elements;
    const Item* items;
    i32 count,maxPower,maxCompute,reserved;
};
static_assert(sizeof(Item)==40 && sizeof(Run)==176);
inline bool scale(i32 left,i32 right,i32& value) noexcept {
    std::int64_t q=static_cast<std::int64_t>(left)*right/100000;
    if(q>INT32_MAX || q<INT32_MIN) return false;
    value=static_cast<i32>(q);
    return true;
}
inline int work(const Layout& l,const Row& r,int n,int length,int flags) noexcept {
    const auto& a=*r.run;
    const auto d=l.d;
    auto p=r.base;
    if(a.count<0 || a.count>8 || get<word>(a.animRef,0)!=a.animator ||
       get<word>(a.statesRef,0)!=a.states || get<u32>(p,d[UntilMonth])==1u) return 0;
    i32 velocity;
    if(!scale(get<i32>(a.utilization,0),get<i32>(a.speed,0),velocity)) return 0;
    const auto rounded=static_cast<i32>((100000LL*n+length/2)/length);
    const i32 progress=rounded>=99900?0:rounded;
    i32 values[8];
    for(int j=0;j<a.count;j++) {
        const auto& f=a.items[j];
        if(f.identity!=a.elements[j]) return 0;
        if(f.kind==1) values[j]=progress;
        else if(f.kind==2) {
            i32 mid;
            if(!scale(get<i32>(f.arg,0),velocity,mid)) return 0;
            // The second overload takes an integer direction, not Percent.
            values[j]=static_cast<i32>(static_cast<u32>(mid)*get<u32>(f.mult,0));
        } else if(f.kind==3 || f.kind==4) {
            const auto span=get<i32>(f.arg,0);
            if(span<0 || (f.kind==4 && span==0)) return 0;
            values[j]=static_cast<i32>((static_cast<std::int64_t>(span)*progress+50000)/100000);
        } else return 0;
    }
    const auto charge=get<i32>(a.lowPower,0);
    const auto compute=get<i32>(a.lowCompute,0);
    if(charge<0 || compute<0 || charge>INT32_MAX-2 || compute>INT32_MAX-2 ||
       (r.meter && get<i32>(r.charge,d[Cost])<0)) return 0;
    // flush() validates the entire list before any rotation. All remaining
    // operations are scalar stores on disjoint objects, with no callbacks.
    const int hits=flush(l,r);
    if(hits<0 && !(flags&32)) {
#if defined(CSL_VAULT_PLANES)
        if(flags&64) return -1;
#endif
        return 0;
    }
    set(p,d[Done],n);
    for(int j=0;j<a.count;j++) set(a.items[j].destination,0,values[j]);
    set(a.paused,0,u8(0));
    set(a.util,0,velocity); set(a.hasUtil,0,u8(1));
    set(a.progress,0,progress); set(a.hasProgress,0,u8(1));
    if(r.meter) {
        const u32 cost=get<u32>(r.charge,d[Cost]);
        set(r.charge,d[Charged],get<u32>(r.charge,d[Charged])-cost);
        set(a.consumed,0,u8(1));
        set(a.bucket,0,get<u32>(a.bucket,0)+cost);
    }
    if(get<i32>(a.refillPower,0)>0 && charge<a.maxPower) set(a.lowPower,0,i32(charge+2));
    if(get<i32>(a.refillCompute,0)>0 && compute<a.maxCompute) set(a.lowCompute,0,i32(compute+2));
    // A live handoff can invoke arbitrary code. Return to the exact send
    // continuation, which also owns the post-callback statistics update.
    if(hits<0) return 2048|3;
    set(a.category,0,u16(get<u16>(a.category,0)+1));
    set(p,d[UntilMonth],get<u32>(p,d[UntilMonth])-1u);
    return 3|(hits<<2)|(r.meter?1024:0);
}

// 0 = untouched, 1 = idle commit, 2 = resume before animation, 3 = work commit.
// Higher bits identify physical inlets for live rejection checks.
inline int tick(const Layout& l,const Row& r,int flags) noexcept {
    auto p=r.base;
    const auto d=l.d;
    if(!p || !r.broken || get<u8>(p,d[Destroyed]) || !get<u8>(p,d[Enabled]) || !get<u8>(p,d[Workers]) ||
       get<u8>(p,d[Requested]) || get<u8>(p,d[Boosted]) || !get<i32>(p,d[Assigned]) ||
       get<word>(p,d[Computing]) || get<word>(p,d[Haul]) || get<u32>(p,d[Need]) ||
       get<u32>(p,d[Missing]) || get<i32>(p,d[Speed])!=l.hundred ||
       get<word>(p,d[Maintenance])!=r.maintenance || *r.broken ||
       get<word>(p,d[Power])!=r.meter) return 0;
    if(r.meter) {
        const auto c=r.charge;
        if(!c || get<i32>(c,d[Charged])<get<i32>(c,d[Cost]) || get<u8>(c,d[Surplus]) ||
           get<u32>(c,d[NoPower]) || get<i32>(c,d[Ticks])) return 0;
    }
    int state=get<i32>(p,d[State]);
    if(get<word>(p,d[Recipe])) {
        if(state!=10 || (!(flags&2) && (!r.run || r.reserved))) return 0;
        int n=get<i32>(p,d[Done]);
        if(n<0 || n>=INT32_MAX-1 || n+1>=get<i32>(p,d[Duration])) return 0;
        if(r.run && !r.reserved) return work(l,r,n+1,get<i32>(p,d[Duration]),flags);
        set(p,d[Done],i32(n+1));
        return 2;
    }
    if(!(flags&1) || state==10 || state!=get<i32>(p,d[Waiting]) ||
       !get<u8>(p,d[Cached]) || get<i32>(p,d[Recipes])<=0) return 0;
    u32 left=get<u32>(p,d[UntilMonth]);
    if(left==1) return 0; // keep the original monthly history/notification boundary
    if(!(flags&4) && !get<u8>(p,d[Empty])) return 0;
    int hits=flush(l,r);
#if defined(CSL_VAULT_PLANES)
    if(hits<0 && (flags&64)) return -1;
#endif
    if(hits<0) return (flags&32)?(2048|1):0;
    auto category=d[state==6?B:state==8?C:D];
    set(p,category,u16(get<u16>(p,category)+1));
    set(p,d[UntilMonth],left-1u);
    return 1|(hits<<2);
}
}
#if defined(CSL_MILL_BOOK)
#include "MillBook.hpp"
#endif
extern "C" __declspec(dllexport) int __cdecl mill_abi(int layout,int row,int port,int fields) noexcept {
    using namespace mill;
    return layout==sizeof(Layout) && row==sizeof(Row) && port==sizeof(Outlet) && fields==FieldCount?0x6407:0;
}
extern "C" __declspec(dllexport) int __cdecl mill_work_abi(int item,int run) noexcept {
    using namespace mill;
    return item==sizeof(Item) && run==sizeof(Run) ? 0x6407:0;
}
extern "C" __declspec(dllexport) int __cdecl mill_idle(const void* layout,const void* row) noexcept {
    if(!layout || !row) return 0;
    return mill::tick(*static_cast<const mill::Layout*>(layout),*static_cast<const mill::Row*>(row),5);
}
#if defined(CSL_VAULT_MILL)
#if defined(CSL_VAULT_PLANES)
// Distinguish a physical output dependency from a failed machine state
// guard. Retrying the latter cannot become legal at this same cursor.
extern "C" int __cdecl mill_vault_probe(const void* layout,const void* row) noexcept {
    if(!layout || !row) return 0;
    return mill::tick(*static_cast<const mill::Layout*>(layout),*static_cast<const mill::Row*>(row),69);
}
#endif
// All send destinations and ledgers have already been checked by Vault.
// Verify the *current* mill layout too, before tick can write any fields.
// No callback or refusal is possible after the continuation is granted.
extern "C" int __cdecl mill_vault_advance(const void* layout,const void* row,int count) noexcept {
    using namespace mill;
    if(!layout || !row || count<1 || count>8) return 0;
    const auto& l=*static_cast<const Layout*>(layout);
    const auto& r=*static_cast<const Row*>(row);
    const auto d=l.d;
    const auto p=r.base;
    if(!p || r.length!=count || !r.ports || !r.slots ||
       get<i32>(p,d[OutputCount])!=count || get<word>(p,d[OutputList])!=r.outputs ||
       get<u8>(p,d[Empty]) || get<word>(p,d[Haul])) return 0;
    int touched=0;
    for(int j=0;j<count;++j) {
        const auto& edge=r.ports[j];
        const auto o=edge.base;
        if(!o || r.slots[j]!=edge.id) return 0;
        if(!get<i32>(o,d[Quantity])) continue;
        if(!get<u8>(o,d[Connected]) || !get<u16>(o,d[Name]) ||
           get<word>(o,d[Peer])!=edge.target || get<u8>(o,d[Port])!=edge.port) return 0;
        touched|=1<<j;
    }
    if(!touched) return 0;
    int result=tick(l,r,37);
    if(!(result&2048)) return result;
    const bool active=(result&3)==3;
    const auto state=get<i32>(p,d[State]);
    auto category=active?r.run->category:p+d[state==6?B:state==8?C:D];
    set(category,0,u16(get<u16>(category,0)+1));
    set(p,d[UntilMonth],get<u32>(p,d[UntilMonth])-1u);
    for(int j=0;j<count;++j) if(touched&(1<<j)) {
        auto o=r.ports[j].base;
        set(o,d[Rotation],get<u32>(o,d[Rotation])+1u);
    }
    return result|(touched<<2)|(active&&r.meter?1024:0);
}
#endif
extern "C" __declspec(dllexport) int __cdecl mill_resume(const mill::Layout* l,const mill::Row* row,int) noexcept {
    return l && row ? mill::tick(*l,*row,37) : 0;
}
extern "C" __declspec(dllexport) int __cdecl mill_run(const mill::Layout* l,const mill::Row* row,int flags) noexcept {
    if(!l || !row || !row->base) return 0;
    if(flags==8) {
        int touched=mill::flush(*l,*row);
        return touched<0 ? 0 : 1|(touched<<2);
    }
    return mill::tick(*l,*row,flags);
}
