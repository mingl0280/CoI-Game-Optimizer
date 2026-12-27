// Exact b640 plain-product paths. Outbound processing is two phase. Verify
// every live slot first, then commit in port order without managed calls.
// References fetched from game fields are identity tokens, not addresses.
namespace flux_vault {
using flux_pass::read;
using flux_pass::put;
constexpr int OutletSize=20,HeaderSize=8,InputSize=11;
extern "C" int __cdecl mill_vault_advance(const void*,const void*,int) noexcept;

FP_INLINE bool liveStock(const Walk& a,const word* p,int key) noexcept {
    return a.plain(key) && *a.b.proto[key].maximum>0 && read<word>(p[1])==a.b.proto[key].expected &&
           !read<u8>(p[2]) && read<word>(p[3])==p[4];
}
FP_INLINE void remove(const word* p,int current,int sent,bool capacity) noexcept {
    put(p[0],current-sent);
    // ProductStats ignores a reported removal beyond the global balance.
    // If it would go negative, even the automatic capacity stays unchanged.
    auto available=read<i64>(p[5]);
    if(available>=sent) {
        put(p[5],available-sent);
        if(capacity) put(p[6],read<std::uint64_t>(p[6])-static_cast<unsigned>(sent));
    }
}
FP_INLINE int link(const Walk& a,word seal) noexcept {
    auto begin=reinterpret_cast<word>(a.g.latched);
    if(!begin || seal<begin || ((seal-begin)&1)) return -1;
    auto pos=(seal-begin)/sizeof(u16);
    if(pos>=static_cast<word>(a.g.size) || !a.g.cells[pos].left || !a.accepts(static_cast<int>(pos))) return -1;
    return static_cast<int>(pos);
}
#if defined(CSL_VAULT_PLANES)
// A direct peer may be a junction. Compile the port just like a
// transport exit. Validate both physical slots before the sender commits
// any rotation or debit. The reserve may already contain a same-prefix
// overlay. All peers are plain, even after a second offer in this turn.
FP_INLINE int receiver(Walk& a,const Header& h,word seal,int port) noexcept {
    auto base=reinterpret_cast<word>(a.g.latched);
    if(!base || seal<base || ((seal-base)&1)) return -1;
    auto pos=(seal-base)/sizeof(u16);
    if(pos>=static_cast<word>(a.g.size)) return -1;
    auto& cell=a.g.cells[pos];
    if(cell.left) return a.accepts(int(pos))?int(pos):-1;
    auto z=a.b.nodes[pos].hub;
    if(!(h.flags&Portal) || !(a.flags&flux_atlas::ToHub) || !z || !cell.flow || !a.intact(*z) ||
       port<0 || port>=z->capacity || *z->reserve< -1 || *z->reserve>=z->capacity ||
       a.cap<=0 || a.cap>0xffffff || *cell.flow->count<0 || *cell.flow->count>INT32_MAX-8*0xffffff ||
       a.pile(a.b.slots[z->base+port]).amount<0 || a.pile(a.b.slots[z->base+z->capacity]).amount<0)
        return -1;
    return int(pos);
}
FP_INLINE int deliver(Walk& a,Header& h,int target,int port,int key,int amount,bool& stable) noexcept {
    if(a.g.cells[target].left) return a.putLine(target,key,amount,stable);
    const flux_atlas::Edge e{nullptr,target,port};
    int sent=a.putHub(e,key,amount,stable);
    h.tally.reserved+=sent;
    return sent;
}
#endif

struct Offer {
    Walk& a;
    Header& h;
#if defined(CSL_VAULT_NETWORK) && defined(CSL_MILL_BOOK)
    // Layout is guarded by va_layout + mill_abi against the b640 lease.
    // Book has already paid and stepped the recipe. Only rotate outlets
    // here. Returning zero may hand execution back to managed sendOutputs.
    int rotate(const MillRow& r) const noexcept {
        enum {Haul=7,Empty=19,OutputCount=24,OutputList=25,Quantity=32,Connected,Rotation,Name,Peer,Port};
        if(!r.base || !h.meters) return 0;
        i32 d[38];
        std::memcpy(d,h.meters,sizeof d);
        if(load<word>(r.base,d[Haul]) || load<u8>(r.base,d[Empty]) ||
           load<i32>(r.base,d[OutputCount])!=r.count || load<word>(r.base,d[OutputList])!=r.outputs) return 0;
        int touched=0;
        u8* outputs[8]{};
        for(int j=0;j<r.count;++j) {
            MillPort e;
            std::memcpy(&e,reinterpret_cast<const u8*>(r.ports)+j*sizeof(e),sizeof(e));
            auto p=e.origin;
            if(!p || r.slots[j]!=e.id) return 0;
            if(!load<i32>(p,d[Quantity])) continue;
            if(!load<u8>(p,d[Connected]) || !load<u16>(p,d[Name]) ||
               load<word>(p,d[Peer])!=e.peer || load<u8>(p,d[Port])!=e.port) return 0;
            touched|=1<<j;
            outputs[j]=p;
        }
        if(!touched) return 0;
        for(int j=0;j<r.count;++j) if(outputs[j])
            store<u32>(outputs[j],d[Rotation],load<u32>(outputs[j],d[Rotation])+1u);
        return 2048|1|(touched<<2);
    }
#endif
    int machine(const word* data,const word* product
#if defined(CSL_VAULT_NETWORK) && defined(CSL_MILL_BOOK)
                ,bool settled=false,i64* split=nullptr
#endif
                ) noexcept {
        const int count=static_cast<int>(*product++);
        MillRow r;
        std::memcpy(&r,data,sizeof r);
        if(!r.ports || !r.slots || r.count!=count || count<1 || count>8) return 0;
        int destinations[8]{};
#if defined(CSL_VAULT_NETWORK) && defined(CSL_MILL_BOOK)
        unsigned ignored=0;
        int touched=0;
        i32 d[38];
        if(split) {
            if(!settled || !r.base || !h.meters) return 0;
            std::memcpy(d,h.meters,sizeof d);
            if(load<word>(r.base,d[7]) || load<u8>(r.base,d[19]) ||
               load<i32>(r.base,d[24])!=r.count || load<word>(r.base,d[25])!=r.outputs) return 0;
        }
#endif
        for(int j=0;j<count;++j) {
            auto p=product+OutletSize*j;
            MillPort edge;
            std::memcpy(&edge,reinterpret_cast<const u8*>(r.ports)+j*sizeof(edge),sizeof edge);
            if(read<word>(p[18])!=p[19] || p[19]!=edge.id || reinterpret_cast<word>(edge.origin)!=p[0]) return 0;
            const int qty=read<i32>(p[0]);
#if defined(CSL_VAULT_NETWORK) && defined(CSL_MILL_BOOK)
            if(p[17]==word(-1)) {
                if(!split || qty<0 || read<word>(p[8])!=p[9] ||
                   (qty && (read<u8>(p[6]) || (!read<u8>(p[10]) && read<i32>(p[5]))))) return 0;
                ignored|=1u<<j;
                continue;
            }
            if(split && qty) {
                if(!load<u8>(edge.origin,d[33]) || load<word>(edge.origin,d[36])!=edge.peer ||
                   load<u8>(edge.origin,d[37])!=edge.port) return 0;
                touched|=1<<j;
            }
#endif
            if(!qty) continue;
            const int key=static_cast<int>(p[17]);
            if(qty<0 || !liveStock(a,p,key) || read<u8>(p[10]) ||
               read<word>(p[8])!=p[9] || read<word>(p[11])!=p[12] ||
               read<u16>(p[13])!=p[14] || !p[14]) return 0;
#if defined(CSL_VAULT_PLANES)
            const int dst=receiver(a,h,reinterpret_cast<word>(edge.seal),edge.port);
#else
            const int dst=link(a,reinterpret_cast<word>(edge.seal));
#endif
            if(dst<0 || dst!=edge.index) return 0;
            destinations[j]=dst;
        }
        int result;
#if defined(CSL_VAULT_NETWORK) && defined(CSL_MILL_BOOK)
        if(split) {
            for(int j=0;j<count;++j) if(touched&(1<<j)) {
                auto ptr=reinterpret_cast<u8*>(product[OutletSize*j]);
                store<u32>(ptr,d[34],load<u32>(ptr,d[34])+1u);
            }
            if(ignored) ++split[touched?0:1];
            result=2048|1|(touched<<2);
        } else if(settled) result=rotate(r);
        else
#endif
            result=mill_vault_advance(h.meters,data,count);
        if(!(result&2048)) return result;
        bool empty=true;
        for(int j=0;j<count;++j) {
#if defined(CSL_VAULT_NETWORK) && defined(CSL_MILL_BOOK)
            if(ignored&(1u<<j)) continue;
#endif
            auto p=product+OutletSize*j;
            const int qty=read<i32>(p[0]);
            if(!qty) continue;
            bool stable=true;
#if defined(CSL_VAULT_PLANES)
            MillPort edge;
            std::memcpy(&edge,reinterpret_cast<const u8*>(r.ports)+j*sizeof(edge),sizeof edge);
            const int sent=deliver(a,h,destinations[j],edge.port,static_cast<int>(p[17]),(std::min)(qty,a.cap),stable);
#else
            const int sent=a.putLine(destinations[j],static_cast<int>(p[17]),(std::min)(qty,a.cap),stable);
#endif
            ++h.tally.offered;
            if(sent) {
                remove(p,qty,sent,read<u8>(p[7])!=0);
                put(p[16],u8(0));
                h.tally.ship+=sent;
            }
            if(sent!=qty) empty=false;
        }
        put(product[15],u8(empty));
        ++h.tally.outsteps;
        return result&~2048;
    }
    bool storage(const word* p,const word* product) noexcept {
        const word* q=p+flux_pass::Slots;
        if(!q[18] || !q[12] || !q[13] || !q[14]) return false;
        auto& v=*reinterpret_cast<valve::Meter*>(q[0]);
        if(!v.enabled || read<u8>(p[0]) || !read<u8>(p[1]) || read<i32>(p[2])!=3 ||
           read<u8>(p[12]) || read<u8>(p[13]) || read<i32>(p[14]) ||
           read<u32>(p[15]) || read<u32>(p[16]) || read<u32>(p[17]) || read<u32>(p[18]) ||
           read<word>(p[19])!=p[21] || read<word>(p[20])!=p[22] ||
           read<i32>(p[23]) || read<i32>(p[24]) || read<word>(p[8]) ||
           (read<u8>(p[6]) && !read<u8>(p[7])) || read<i32>(p[39])>0 ||
           read<word>(p[9])!=p[25] || read<word>(p[10])!=p[31] || read<u8>(q[14]) ||
           read<word>(p[29])!=q[13] || p[26]!=product[0]) return false;
        const int count=static_cast<int>(p[27]),initial=read<i32>(p[26]);
        const int key=static_cast<int>(product[17]),incoming=read<i32>(p[3]);
        int cursor=read<i32>(p[11]);
        if(count<1 || count>8 || initial<=0 || incoming<0 || cursor< -1 || cursor>=count ||
           !liveStock(a,product,key) || (read<word>(p[5]) && !valve::canPay(q))) return false;
        int destinations[8];
        auto port=reinterpret_cast<const word*>(q[12]);
        for(int j=0;j<count;++j,port+=valve::Stride) {
            if(read<word>(port[0])!=port[1] || read<u8>(port[2])!=port[3] ||
               !read<u8>(port[5]) || read<u8>(port[6]) || read<u16>(port[7])!=port[8] ||
               read<word>(port[9])!=port[10]) return false;
#if defined(CSL_VAULT_PLANES)
            destinations[j]=receiver(a,h,port[4],static_cast<int>(port[3]));
#else
            destinations[j]=link(a,port[4]);
#endif
            if(destinations[j]<0) return false;
        }
        int remaining=initial;
        for(int j=0;j<count && remaining;++j) {
            if(++cursor==count) cursor=0;
            bool stable=true;
#if defined(CSL_VAULT_PLANES)
            auto token=reinterpret_cast<const word*>(q[12])+cursor*valve::Stride;
            const int sent=deliver(a,h,destinations[cursor],static_cast<int>(token[3]),key,(std::min)(remaining,a.cap),stable);
#else
            const int sent=a.putLine(destinations[cursor],key,(std::min)(remaining,a.cap),stable);
#endif
            ++h.tally.offered;
            if(sent) {
                remove(product,remaining,sent,false);
                remaining-=sent;
            }
            ++v.ports;
        }
        put(p[11],cursor);
        put(p[28],read<u32>(p[28])+1u);
        int ticks=read<i32>(p[4]);
        if(incoming || remaining!=initial) {
            ticks=static_cast<int>(q[11]);
            put(p[4],ticks); put(p[3],i32(0));
            if(incoming) ++v.received;
        }
        if(ticks>0 && read<word>(p[5])) {
            valve::pay(q,v);
            put(p[4],ticks-1);
        }
        if(count>1) ++v.multi;
        ++v.stores;
        ++h.tally.outsteps;
        h.tally.stock+=initial-remaining;
        return true;
    }
};
}
#if defined(CSL_VAULT_DOCKS)
#include "Docks.hpp"
#endif
#if defined(CSL_VAULT_NETWORK)
#include "Network.hpp"
#endif
namespace flux_atlas {
int machine_in(const Walk& a,int edge,int key,int amount,bool dry) noexcept {
    using namespace flux_vault;
    auto& h=*static_cast<Header*>(a.vault);
    if(!h.inlets) return -1;
    auto p=h.inlets[edge];
    if(!p || amount<=0 || !a.plain(key)) return -1;
    auto& meter=h.tally;
    if(!dry) ++meter.insteps;
    const int n=static_cast<int>(p[7]);
#if defined(CSL_VAULT_NETWORK)
    if(n>=0 && !(h.flags&Inputs)) { if(!dry) ++meter.defer; return -1; }
#endif
#if defined(CSL_VAULT_DOCKS)
    if(n<0) {
        int result=-1;
#if defined(CSL_VAULT_NETWORK)
        if((h.flags&32768) && n<=-3 && n>=-6) result=Network::receive(a,h,p,n,key,amount,dry);
#endif
        if(h.flags&256) {
            if(n==-1) result=intoStorage(a,h,p,key,amount,dry);
            if(n==-2) result=intoLift(a,h,p,key,amount,dry);
        }
        if(!dry && result<0) ++meter.defer;
        return result;
    }
#endif
    if(!read<u8>(p[0]) || read<u8>(p[1]) || n<1 || n>8 ||
       read<int>(p[3])!=n || read<word>(p[4])!=p[5]) { if(!dry) ++meter.defer; return -1; }
    auto items=reinterpret_cast<const word*>(p[6]);
    auto target=p+HeaderSize;
    for(int j=0;j<n;++j,target+=InputSize) {
        int proto=static_cast<int>(target[9]);
        if(items[j]!=target[8] || read<word>(target[6])!=target[7] ||
           !a.plain(proto) || read<word>(target[4])!=a.b.proto[proto].expected) break;
        if(proto!=key) continue;
        if(!target[10] || read<u8>(target[3])) break;
        int needed=read<i32>(target[2]);
        if(!needed) { if(!dry) ++meter.limit; return 0; }
        if(needed<0 || read<u8>(target[5])) break;
        const int qty=read<i32>(target[0]),cap=read<i32>(target[1]);
        if(qty<0 || cap<0) break;
        if(qty>=cap) { if(!dry) ++meter.limit; return 0; }
        int accepted=(std::min)(amount,cap-qty);
        if(dry) return accepted;
        put(target[0],qty+accepted);
        put(p[2],u8(0));
        meter.deposit+=accepted;
        return accepted;
    }
    if(!dry) ++meter.defer;
    return -1;
}
}
