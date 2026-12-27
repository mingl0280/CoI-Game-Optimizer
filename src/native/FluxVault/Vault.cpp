// Build in place of Orbit.cpp. The old exports are kept for A/B and for
// parked lanes. No native thread follows a managed reference. This unit
// keeps one compiled image per host lease, with no global owning pointer.
#define CSL_VAULT_NATIVE 1
#if defined(CSL_VAULT_PLANES)
#include <mutex>
#endif
#include "../FluxOrbit/Orbit.cpp"
extern "C" int __cdecl mill_abi(int,int,int,int) noexcept;
#if defined(CSL_VAULT_PLANES)
extern "C" int __cdecl mill_vault_probe(const void*,const void*) noexcept;
#endif
namespace flux_vault {
using namespace flux_pinned;
using flux_pass::Window;
using flux_atlas::Board;
using flux_atlas::Walk;
using flux_atlas::Slot;
using flux_atlas::Junction;
using i64=std::int64_t;
enum Mode : int { Stream=1, Fuse=2, Reenter=4, Prove=8, Adaptive=16, Outputs=32, Inputs=64, Retry=128 };
#if defined(CSL_VAULT_PLANES)
enum ColumnMode : int { Columns=512, Helper=1024, Retain=2048, Journal=4096, Portal=8192, Fused=16384 };
#endif
struct Tally {
    i64 calls,rows,stable,sleep,translated,changed,probed,sealed;
    i64 machines,lifts,stores,denied,callback,merged,queue,invalid;
    i64 outsteps,insteps,ship,stock,deposit,limit,defer,discard;
    i64 hoists,elevated,admitted,pairs,dirty,offered,retried,reserved;
#if defined(CSL_VAULT_DOCKS)
    i64 received,taken;
#endif
#if defined(CSL_VAULT_PLANES)
    i64 posted,remote,cached,fenced,faults,scanned,staged,sweeps;
#endif
#if defined(CSL_VAULT_NETWORK)
    i64 netClosed,netZipped,netSorted,netCommands;
#if defined(CSL_SLEEP)
    i64 passive,folds,wakeups,activeHints;
    i64 stops[8];
#endif
#endif
};
struct Header {
    Tally tally;
    const Board* board;
    Window* lease;
    const Cell* cells;
    const void* meters;
    const word* const* outlets;
    const word* const* inlets;
    int flags,resume,size,count;
    int first,last;
#if defined(CSL_VAULT_NETWORK)
    int netHead,netTail;
#endif
};
// Resident record, ordered by *physical* ID in the mutable enumerator.
// For T/Z the command register is captured from the live wake plane when
// its value changes. It is also updated on local advancement. Physical
// counters are write-through. No out-of-band tick is silently discarded.
struct Record {
    u8* left;
    const word* payload;
    u8* stored;
    int end,command;
};
#if defined(CSL_VAULT_NETWORK)
static_assert(sizeof(Record)==32 && sizeof(Header)==sizeof(Tally)+80);
#else
static_assert(sizeof(Record)==32 && sizeof(Header)==sizeof(Tally)+72);
#endif
struct MillPort { word id,peer;u8* origin; const u16* seal;int port,index; };
struct MillRow {
    u8* base;
    const u8* broken;
    u8* charge;
    word maintenance,meter,outputs;
    const word* slots;
    const MillPort* ports;
    int count,skip;
    const void* active;
};
static_assert(sizeof(MillRow)==80 && sizeof(MillPort)==40);
}
#include "Cargo.hpp"
#include "Elevator.hpp"
namespace flux_vault {
FP_INLINE Board* board(Window* w) noexcept {
    Board* b;
    std::memcpy(&b,reinterpret_cast<const u8*>(w)+sizeof(Window),sizeof(b));
    return b;
}
FP_INLINE Header* state(Window* w) noexcept {
    Header* h;
    std::memcpy(&h,reinterpret_cast<const u8*>(w)+sizeof(Window)+sizeof(void*),sizeof(h));
    return h;
}
FP_INLINE Record* image(Header* h) noexcept { return reinterpret_cast<Record*>(h+1); }
#if defined(CSL_VAULT_PLANES)
#include "Planes.hpp"
#if defined(CSL_VAULT_NETWORK)
#include "Receipt.hpp"
#endif
#endif
static int bytes(int n) noexcept {
    size_t width=sizeof(Record);
#if defined(CSL_VAULT_PLANES)
    width+=Plane::Width;
#endif
    return n>0 && n<4*1024*1024?int(sizeof(Header)+width*n):0;
}
static bool compile(Window& w,Header* h,Board& b) noexcept {
    auto& g=*w.graph;
    if(!w.actual || !w.owners || !w.rows || !g.cells || !g.modes ||
       !b.nodes || !b.tally || b.size!=g.size || g.size<=0) return false;
    *h={};
    auto program=image(h);
    int k=0,end=0;
    for(int i=0;i<w.size;++i) {
        auto& op=program[i];
        auto& row=w.rows[i];
        int tag=row.type&7;
        if(tag!=1) {
            if(end>i || tag>4 || (tag && !row.data)) return false;
            op={nullptr,row.data,nullptr,-tag,0};
            continue;
        }
        if(row.end<=i || row.end>w.size || (end>i && end!=row.end) || k>=g.size) return false;
        end=row.end;
        auto& c=g.cells[k];
        if(!c.flow) return false;
        op={c.left,reinterpret_cast<const word*>(c.gate),c.stored,end,g.modes[k]};
        ++k;
    }
    if(k!=g.size) return false;
    h->board=&b; h->lease=&w; h->cells=g.cells; h->meters=w.layout;
    h->size=w.size; h->count=g.size;
#if defined(CSL_VAULT_PLANES)
    if(!Plane::bind(*h)) return false;
#endif
    return true;
}
// Physical inlets may be closed before the first managed proof. Look at
// the real queue or the in-flight CLR slot overlay, at the same cursor.
// A mobile inlet gets a temporary seal. Only sleeping and verified
// stable inlets can retain a seal until their next Wake, as at Dock.
struct Proof {
    u16* address[8]{};
    u16 saved[8]{};
    int used=0;
    bool ready=false;
    FP_INLINE void undo() const noexcept {
        for(int j=used-1;j>=0;--j) *address[j]=saved[j];
    }
    static bool shut(Walk& a,int i,int port) noexcept {
        auto& g=a.g;
        auto& node=a.b.nodes[i];
        auto& cell=g.cells[i];
        auto f=cell.flow;
        if(!f || port<0 || port>255) return false;
        if(node.line) {
            auto& l=*node.line;
            if(!cell.left || *l.queue!=l.queueId || !a.valid(*f) || *f->count<=0 ||
               !*l.enabled || *l.gone || !*l.connected || *l.clearing || *l.state!=3) return false;
            const auto tail=a.read(*f,a.at(*f,*f->count-1));
            const int pos=load<i32>(cell.left,g.delta[Origin]);
            return f->spacing>0 && f->limit>0 && f->limit<=3 &&
                (tail.bits&3)>=f->limit && i64(tail.rel)+pos<f->spacing;
        }
        if(!node.hub || !a.intact(*node.hub) || port>=node.hub->capacity) return false;
        auto& z=*node.hub;
        auto& slot=a.b.slots[z.base+port];
        if(a.pile(slot).amount<=0) return false;
        // Mixed members can stack. Unknown representations decline.
        if(*slot.time==a.step) return false;
        auto& reserve=a.b.slots[z.base+z.capacity];
        return a.pile(reserve).amount>0 && (*z.reserve!=port || *reserve.time!=a.step);
    }
    FP_INLINE void tryOne(Walk& a,word seal,int port,Tally& tally) noexcept {
        auto first=reinterpret_cast<word>(a.g.latched);
        if(!first || seal<first || ((seal-first)&1) || used>=8 || port<0 || port>255) return;
        auto ix=(seal-first)/sizeof(u16);
        if(ix>=static_cast<word>(a.g.size)) return;
        auto dest=a.g.latched+ix;
        if(*dest==port+1) return;
        ++tally.probed;
        if(!shut(a,int(ix),port)) return;
        ready=true;
        if(a.g.modes[ix]<=0) { address[used]=dest; saved[used]=*dest; ++used; }
        *dest=static_cast<u16>(port+1);
        ++tally.sealed;
    }
    void prove(Walk& a,int tag,const word* p,int version,Tally& tally) noexcept {
        if(tag==2) {
            MillRow r;
            std::memcpy(&r,p,sizeof r);
            if(!r.ports || !r.slots || r.count<=0 || r.count>8) return;
            for(int k=0;k<r.count;k++) {
                MillPort edge;
                std::memcpy(&edge,reinterpret_cast<const u8*>(r.ports)+k*sizeof(edge),sizeof edge);
                if(edge.seal) tryOne(a,reinterpret_cast<word>(edge.seal),edge.port,tally);
            }
        } else if(tag==3) tryOne(a,p[25],int(p[24]),tally);
        else if(tag==4) {
            const auto count=p[27];
            if(count==1) tryOne(a,p[36],int(p[35]),tally);
            if(count>=1 && count<=8 && version==valve::Marker) {
                auto line=reinterpret_cast<const word*>(p[flux_pass::Slots+12]);
                if(!line) return;
                for(word k=0;k<count;k++,line+=valve::Stride) tryOne(a,line[4],int(line[3]),tally);
            }
        }
    }
};
struct Streamer {
    Header& h;
    Window& w;
    Walk& a;
#if defined(CSL_VAULT_PLANES)
    bool canProbe=true;
#endif

    // No game call here. A missed precondition necessarily occurs before
    // any motor charge, ownership/queue change or monthly accounting.
    FP_INLINE bool settled(Record& op,int ix,int raw) noexcept {
        auto& g=a.g;
        if(raw==4) { ++h.tally.sleep; ++g.stats.idle; return true; }
        int kind=raw;
        bool move=raw<0;
        if(move) {
            if(!(w.flags&4)) return false;
            kind=int((0u-static_cast<u32>(raw))&7u);
        } else if(raw>4) {
            if(!(w.flags&2) || !op.payload) return false;
            auto gate=reinterpret_cast<const Binding*>(op.payload);
            int evaluated=0;
            for(;;++gate) {
                if(gate->reserved&255) {
                    if(!(w.flags&64) || !device(*gate)) return false;
                    ++evaluated;
                } else if(!closed(g,*gate,raw>>3)) return false;
                if(!(gate->reserved&256)) break;
            }
            g.stats.checks+=evaluated;
            if(!op.left) { ++h.tally.sleep; ++g.stats.idle; if(raw>7) ++g.stats.proof; return true; }
            kind&=3;
        }
        if((kind!=1 && kind!=2) || !op.left) return false;
        auto p=op.left;
#if defined(CSL_VAULT_PLANES)
        const bool stage=(h.flags&Columns)!=0;
        const auto tick=stage?plane.remainder(ix,p):load<u32>(p,0);
#else
        const auto tick=load<u32>(p,0);
#endif
        if(tick==1) return false;
        auto d=g.delta;
        if(kind==2) {
            auto& cell=g.cells[ix];
            auto meter=op.stored;
            if(!meter || !cell.meter || *cell.meter!=cell.expectedMeter) return false;
            int balance=load<i32>(meter,0),need=load<i32>(meter,d[Required]);
            bool missing=balance<need;
            if(move && !missing) {
                if(load<i32>(meter,d[Unpaid]) || load<u32>(meter,d[Notification])) return false;
                store<u32>(meter,0,static_cast<u32>(balance)-static_cast<u32>(need));
                store<u8>(meter,d[Paid],1);
                store<u32>(meter,d[Ledger],load<u32>(meter,d[Ledger])+static_cast<u32>(need));
                ++g.stats.spent;
            }
            store<u8>(p,d[Low],static_cast<u8>(missing));
            ++g.stats.power;
        }
        if(move) {
            g.modes[ix]=op.command=raw> -16?0:raw+8;
            store<u32>(p,d[Origin],load<u32>(p,d[Origin])+1u);
            store<u32>(p,d[Moved],load<u32>(p,d[Moved])+1u);
            store<u8>(p,d[Moving],1);
            ++h.tally.translated; ++g.stats.glide;
        } else {
            ++h.tally.stable; ++g.stats.quiet;
            if(raw>7) ++g.stats.proof;
        }
#if defined(CSL_VAULT_PLANES)
        if(stage) {
            plane.post(ix,move,tick);
            return true;
        }
#endif
        int offset=d[move?MonthA:MonthB];
        store<u16>(p,offset,static_cast<u16>(load<u16>(p,offset)+1u));
        store<u32>(p,0,tick-1u);
        return true;
    }
#if defined(CSL_VAULT_PLANES)
    // No device or gate can read a belt's monthly accumulators. Scan
    // their live wake codes in transport order, without fetching the
    // full pointer-rich physical record for every inactive transport.
    // A failed prediction stops before the first uncommitted actor.
    FP_INLINE int compact(int first,int last) noexcept {
        auto& g=a.g;
        int sleep=0,i=first;
        for(;i<last;++i) {
            const auto state=g.modes[i];
            if(state==4) { ++sleep; continue; }
            if(state!=1 || !plane.address[i]) break;
            auto left=plane.remainder(i,plane.address[i]);
            if(left==1u) break;
            plane.post(i,false,left);
        }
        int n=i-first;
        h.tally.sleep+=sleep;
        g.stats.idle+=sleep;
        h.tally.stable+=n-sleep;
        g.stats.quiet+=n-sleep;
        h.tally.staged+=n;
        return n;
    }
#endif
    int lines(int start,int end,int sent) noexcept {
        auto& g=a.g;
        auto program=image(&h);
        auto first=sent;
        int index=start;
        if(start>=end || end>w.size || sent<0 || sent>g.size-(end-start)) {
            ++h.tally.invalid; ++w.mismatch; return 0;
        }
        if(end-start>1 && std::memcmp(w.actual+start+1,w.owners+start+1,sizeof(word)*(end-start-1))!=0) {
            ++w.mismatch; return 0;
        }
        ++g.stats.calls;
#if defined(CSL_VAULT_PLANES)
        const bool hot=(h.flags&Fused)!=0;
        if(hot) h.tally.scanned+=end-start;
#endif
        while(index<end) {
#if defined(CSL_VAULT_PLANES)
            if(hot) {
                if(h.flags&Columns) {
                    int n=compact(sent,sent+end-index);
                    index+=n; sent+=n;
                    if(index==end) break;
                } else {
                    // No column writer requested. The existing whole-run
                    // pump has one tally reduction and one stop per edge.
                    int next=fp_pump(&g,sent,sent+end-index,w.flags);
                    index+=next-sent; sent=next;
                    if(index==end) break;
                    const int before=g.modes[sent];
                    if(before>4 && a.vault) g.modes[sent]=0;
                    if(!a.service(sent)) { g.modes[sent]=before; break; }
                    ++h.tally.queue;
                    ++index; ++sent;
                    continue;
                }
            }
#endif
            auto& r=program[index];
            int live=g.modes[sent];
            if(live!=r.command) { r.command=live; ++h.tally.changed; }
            if(live && (h.flags&Fuse)) {
                if(!settled(r,sent,r.command)) {
                    // A full consumer may have freed a slot earlier this
                    // tick. Revalidate its inputs at the cursor, rather than
                    // handing an entire unchanged suffix back to the host.
                    if(live<=4 || !a.vault) break;
                    g.modes[sent]=0;
                    if(!a.service(sent)) { g.modes[sent]=live; break; }
                    r.command=g.modes[sent];
                    ++h.tally.queue;
                }
            } else {
#if defined(CSL_VAULT_PLANES)
                int next=fp_pump(&g,sent,sent+(hot?1:end-index),w.flags);
#else
                int next=fp_pump(&g,sent,sent+end-index,w.flags);
#endif
                if(next>sent) {
                    index+=next-sent; sent=next;
                    continue;
                }
                // Physical callbacks and partial transfers must stop the
                // native stream. Atlas validates the complete action first.
                if(!a.service(sent)) break;
                r.command=g.modes[sent];
                ++h.tally.queue;
            }
            ++sent; ++index;
        }
        if(index==end) ++w.runs;
        else {
            ++h.tally.callback;
            if(a.flags&128) a.halt(sent,end-index);
            if(h.flags&Reenter) {
                // Only suggest a continuation. Host runs the missed row(s)
                // on the actual mutable iterator. Ignore this hint after a
                // cancellation or a different cursor.
                int through=index+1;
                if(h.flags&Adaptive) {
                    const auto last=(std::min)(end-4,index+12);
                    while(through<=last) {
                        int j=sent+through-index;
                        if(g.modes[j] && g.modes[j+1] && g.modes[j+2]) break;
                        ++through;
                    }
                    if(end-through<4) through=end;
                }
                h.resume=through;
            }
        }
        return sent-first;
    }
    FP_INLINE bool machine(const word* data,const word* outlet) noexcept {
#if defined(CSL_VAULT_PLANES)
        int result;
        if(h.flags&Fused) {
            result=mill_vault_probe(w.layout,data);
            if(!result) { canProbe=false; return false; }
            if(result<0) result=0;
        } else result=mill_idle(w.layout,data);
#else
        int result=mill_idle(w.layout,data);
#endif
        if(!result && outlet) result=Offer{a,h}.machine(data,outlet);
        if(result==0) return false;
        ++w.mills; ++h.tally.machines;
        if((result&3)==3) {
            ++w.working;
            if(result&1024) ++w.drawing;
            result&=1023;
        }
        for(int mask=result>>2;mask;mask&=mask-1) ++w.rotation;
        return true;
    }
    FP_INLINE bool lift(const word* data,int version,int i,const word* outlet) noexcept {
        if(!flux_pass::lift(data,w)) {
            if(version!=valve::Marker) return false;
            auto& v=*reinterpret_cast<valve::Meter*>(data[flux_pass::Slots]);
            if(!v.enabled || (!valve::liftExtended(data,v) && (!outlet || !Elevator{a,h,i,data,outlet}.run()))) return false;
        }
        ++w.lifts; ++h.tally.lifts;
        return true;
    }
    FP_INLINE bool storage(const word* data,int version,const word* outlet) noexcept {
        constexpr int n=flux_pass::Slots;
        if((version==valve::Marker && data[n+18]) || !flux_pass::storage(data,w)) {
            if(version!=valve::Marker) return false;
            auto& v=*reinterpret_cast<valve::Meter*>(data[n]);
            if(!v.enabled || (!valve::storeExtended(data,v) && (!outlet || !Offer{a,h}.storage(data,outlet)))) return false;
        }
        ++w.stores; ++h.tally.stores;
        return true;
    }
    FP_INLINE bool execute(int tag,const word* data,int version,const word* outlet=nullptr,int i=-1) noexcept {
        if(tag==2) return machine(data,outlet);
        if(tag==3) return lift(data,version,i,outlet);
        return tag==4 && storage(data,version,outlet);
    }
    bool resume(int tag,const word* data,int version) noexcept {
        Proof gate;
        gate.prove(a,tag,data,version,h.tally);
        bool ran=gate.ready && execute(tag,data,version);
        gate.undo();
        if(ran) ++h.tally.merged;
        return ran;
    }
    int drive(int i,int sent) noexcept {
        ++w.calls; ++h.tally.calls; ++a.c.steps;
        auto program=image(&h);
        int initial=i;
        bool seen=false;
        h.resume=-1;
        while(i<h.size) {
            auto& op=program[i];
            if(!op.end) break;
            if(w.actual[i]!=w.owners[i]) { ++w.mismatch; break; }
            if(op.end>0) {
                int n=lines(i,op.end,sent);
                if(n) {
                    w.lanes+=n;
                    if(seen) ++w.joined;
                    seen=true;
                    i+=n; sent+=n;
                }
                if(i!=op.end) break;
            } else {
                int tag=-op.end;
                auto& row=w.rows[i];
                auto outlet=(h.flags&Outputs) && h.outlets?h.outlets[i]:nullptr;
#if defined(CSL_VAULT_PLANES)
                canProbe=true;
#endif
                bool ok=execute(tag,op.payload,row.end,outlet,i);
#if defined(CSL_VAULT_PLANES)
                if(canProbe && !ok && (h.flags&Prove) && a.g.latched) ok=resume(tag,op.payload,row.end);
#else
                if(!ok && (h.flags&Prove) && a.g.latched) ok=resume(tag,op.payload,row.end);
#endif
                bool retry=!ok && outlet && (h.flags&Retry);
                if(retry) ++h.tally.retried;
                row.type=(ok || retry)?tag:(tag|8);
                if(!ok) { ++h.tally.denied; break; }
                ++i;
            }
        }
        if(i==initial) ++w.miss;
        h.tally.rows+=i-initial;
        return i;
    }
};
}
#if defined(CSL_VAULT_NETWORK)
#include "Queue.hpp"
#include "Cycle.hpp"
#if defined(CSL_MILL_BOOK)
extern "C" int __cdecl va_book_ship(const void* row,int pos,int ports,std::int64_t* stats) noexcept {
    using namespace flux_vault;
    auto a=flux_atlas::shipping;
    if(!a || !a->vault || !row || !(a->flags&flux_atlas::ToLine)) {
        ++stats[4]; return 0;
    }
    auto& h=*static_cast<Header*>(a->vault);
    if((h.flags&(65536|Retry|Outputs))!=(65536|Retry|Outputs) || !h.outlets ||
       u32(pos)>=u32(h.size) || !h.outlets[pos]) { ++stats[3]; return 0; }
    const auto& slot=h.lease->rows[pos];
    if((slot.type&7)!=2 || slot.data!=row || h.lease->owners[pos]!=h.lease->actual[pos]) return 0;
    int result=Offer{*a,h}.machine(static_cast<const word*>(row),h.outlets[pos],true,ports?stats:nullptr);
    if(!result) ++stats[2];
    return result;
}
#endif
#endif
TP_EXPORT int va_layout(int length,int window,int head,int tally) noexcept {
    using namespace flux_vault;
    if(sizeof(Window)!=window || sizeof(Header)!=head || sizeof(Tally)!=tally ||
       mill_abi(156,sizeof(MillRow),sizeof(MillPort),38)!=0x6407) return 0;
    return bytes(length);
}
#if defined(CSL_VAULT_NETWORK)
namespace flux_atlas {
bool connect_network(Walk& a,Window& w) noexcept {
    using namespace flux_vault;
    auto h=state(&w);
    if(!h || h->lease!=&w || h->board!=&a.b || h->cells!=a.g.cells || h->count!=a.g.size ||
       h->size!=w.size || h->meters!=w.layout || h->first || h->netHead ||
       ((h->flags&Prove) && h->resume>=0)) return false;
    ++h->tally.calls;
#if defined(CSL_SLEEP)
    if(h->flags&4194304) a.stops=h->tally.stops;
    if((h->flags&2097152) && h->tally.calls==1) {
        auto& t=flux_pinned::ticker;
        if(t.dimension!=h->count || u32(a.step)!=t.prior+1) {
            if(!t.hints.bind(h->count)) { ++h->tally.invalid; return false; }
            t.dimension=h->count;
        }
        t.prior=u32(a.step);
        t.hints.begin(16,[&](int i){readiness(a.g,i);});
        w.flags|=Ticker::Ahead;
    }
#endif
    if(h->inlets || h->outlets) { a.vault=h; a.receivers=h->inlets; }
    a.cache=(h->flags&Fuse)!=0;
    if(h->flags&524288) {
        a.single=&h->tally.callback;
        a.full=&h->tally.merged;
    }
    return true;
}
bool deliver_queue(Walk& a,int index) noexcept {
    return flux_vault::QueueStep::update(a,index);
}
// The wake mode stores only the product of the blocked head, never an
// assertion about the destination. Query its live inlet at the same cursor
// every step. Configuration, arrivals and any actual transfer invalidate
// these modes through the ordinary Flux wake paths.
bool retry_network(Walk& a,int i,int prior) noexcept {
    using namespace flux_vault;
    auto& g=a.g;
    auto& n=a.b.nodes[i];
    auto& row=g.cells[i];
    int kind=prior&7;
    if(row.gate || !row.left || !n.line || prior<8 || kind<1 || kind>2 ||
       n.end!=n.start+1 || a.b.exits[n.start].to>=0) return false;
    auto& m=static_cast<Header*>(a.vault)->tally;
    ++m.scanned;
    if(machine_in(a,n.start,(prior>>3)-1,1,true)!=0) return false;
    const auto tick=load<u32>(row.left,0);
    if(tick==1) return false;
    const auto d=g.delta;
    if(kind==2) {
        if(!row.stored || *row.meter!=row.expectedMeter) return false;
        store<u8>(row.left,d[Low],u8(load<i32>(row.stored,0)<load<i32>(row.stored,d[Required])));
        ++g.stats.power;
    }
    store<u16>(row.left,d[MonthB],u16(load<u16>(row.left,d[MonthB])+1u));
    store<u32>(row.left,0,tick-1u);
    ++g.stats.quiet; ++g.stats.proof;
    ++m.staged;
    return true;
}
}
#endif
TP_EXPORT int va_compile(flux_pass::Window* w,void* buffer,int capacity) noexcept {
    using namespace flux_vault;
    if(!w || !w->graph || !buffer || capacity<=0 || bytes(w->size)!=capacity) return 0;
    auto b=board(w);
    if(!b || b->used || !(w->flags&32)) return 0;
    return compile(*w,static_cast<Header*>(buffer),*b)?1:0;
}
TP_EXPORT int va_run(flux_pass::Window* w,int index,int sent) noexcept {
    using namespace flux_vault;
    if(!w || index<0 || index>=w->size) return index;
    auto h=state(w);
    auto b=board(w);
    // This dispatcher only receives an active frame. A mismatch is a
    // barrier, never a reason to follow pointers from an earlier lease.
    if(!h || h->lease!=w || h->size!=w->size || !b || b!=h->board || !w->graph ||
        w->graph->cells!=h->cells || h->meters!=w->layout || w->graph->size!=h->count || b->used ||
#if defined(CSL_VAULT_NETWORK)
        h->netHead ||
#endif
        h->first) {
        if(h) ++h->tally.invalid;
        ++w->mismatch;
        return index;
    }
    if(auto orbit=flux_orbit::engine;orbit && orbit->live && orbit->mode>=2 && sent>=orbit->sent+32) {
        orbit->sent=sent;
        orbit->primary.advance(sent);
        if((orbit->mode-2)&flux_orbit::Separate) orbit->extra.advance(sent);
    }
    if(!(w->flags&32) || !(b->flags&flux_atlas::Travel) || b->transfer<=0) {
        h->resume=-1;
        return tp_pump(w,index,sent);
    }
    Walk a{*b,*w->graph,*b->tally,b->stamp,b->transfer,b->flags};
    if((h->flags&Inputs) && h->inlets) a.vault=h;
#if defined(CSL_VAULT_PLANES)
    if(a.vault) a.receivers=h->inlets;
    std::unique_lock<std::mutex> guard(visibility,std::defer_lock);
    if(h->flags&Journal) guard.lock();
#endif
    int stop=Streamer{*h,*w,a}.drive(index,sent);
#if defined(CSL_VAULT_PLANES)
    if((h->flags&Columns) && !(h->flags&Journal)) plane.flush();
#endif
    return stop;
}
#if defined(CSL_VAULT_PLANES)
TP_EXPORT int va_planes(flux_pass::Window* w,int event,int serial) noexcept {
    using namespace flux_vault;
    std::lock_guard<std::mutex> guard(visibility);
#if defined(CSL_VAULT_NETWORK)
    if(event==4 && w && state(w)) return receipt.start(*state(w),serial);
    if(event==5 && w && state(w)) return receipt.end(*state(w),serial!=0);
    if(event==6) return receipt.observe();
    if(event==7) return receipt.release();
#if defined(CSL_SLEEP)
    if(event==8 && w && state(w)) {
        if(w->flags&flux_pinned::Ticker::Ahead) {
            auto& t=flux_pinned::ticker;
            state(w)->tally.activeHints=t.hints.events();
            t.hints.finish();
            w->flags&=~flux_pinned::Ticker::Ahead;
        }
        return 1;
    }
#endif
#endif
    if(event==3) {
        if(plane.active() && (plane.flags&Journal)) plane.flush();
        return 1;
    }
    if(event==2 && !plane.active()) { plane.release(); return 1; }
    if(!w || !state(w)) return 0;
    if(event==0) return plane.start(*state(w),static_cast<u32>(serial));
    if(!plane.active() || plane.h!=state(w)) return 0;
    if(event==1) plane.stop();
    else return 0;
    return 1;
}
#endif
