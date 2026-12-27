// Optional b640 machine scheduler. The only asynchronous work here reads
// and writes private native value columns. No object pointers, pins, game
// clocks or callbacks are accessible through the solver inputs.
#include <atomic>
#include <thread>
#include <vector>
#include <limits>

#include <memory>
#include <immintrin.h>
namespace mill {
#include "Station.hpp"
#if defined(CSL_VAULT_NETWORK)
extern "C" int __cdecl va_book_ship(const void*,int,int,std::int64_t*) noexcept;
#endif
struct ComputeRow {
    word token;
    u8 *charged,*required,*consumed,*bucket,*notification,*ticks,*enabled;
    int position,pad;
};
static_assert(sizeof(ComputeRow)==72);
struct ComputeMeter {
    ComputeRow port;
    u32 available,usage;
    bool canTake() const noexcept {
        auto& p=port;
        int cost=get<i32>(p.required,0);
        return cost>=0 && get<i32>(p.charged,0)>=cost && get<u8>(p.enabled,0) &&
               !get<u32>(p.notification,0) && !get<i32>(p.ticks,0);
    }
    bool take() noexcept {
        auto& p=port;
        const auto supply=get<u32>(p.charged,0),current=get<u32>(p.bucket,0),cost=get<u32>(p.required,0);
        const bool adjusted=available!=supply || usage!=current;
        available=supply-cost;
        usage=current+cost;
        set(p.charged,0,available);
        set(p.consumed,0,u8(1));
        set(p.bucket,0,usage);
        return adjusted;
    }
};
struct Kinematics {
    i32 done, duration, utilization, speed;
    struct Channel { i32 kind,arg,direction; } channel[8];
    i32 count;
    i32 progress,velocity,values[8];
    bool next() noexcept {
        if(done<0 || done>=INT32_MAX-1 || done+1>=duration ||
           !scale(utilization,speed,velocity)) return false;
        ++done;
        progress=i32((100000LL*done+duration/2)/duration);
        if(progress>=99900) progress=0;
        for(int i=0;i<count;++i) {
            const auto& c=channel[i];
            if(c.kind==1) values[i]=progress;
            else if(c.kind==2) {
                i32 mid;
                if(!scale(c.arg,velocity,mid)) return false;
                values[i]=i32(u32(mid)*u32(c.direction));
            } else if(c.kind==3 || c.kind==4) {
                if(c.arg<0 || (c.kind==4 && !c.arg)) return false;
                values[i]=i32((std::int64_t(c.arg)*progress+50000)/100000);
            } else return false;
        }
        return true;
    }
};
struct Entry {
    Kinematics state;
    bool ready;
    // These are the committed state of the previous successful tick.
    // Rebase individually on commands, power distribution and month rollover.
    u32 charged,bucket,month;
    u16 tally;
    int stateCode;
    ComputeMeter* processor;
};
struct Store {
    std::vector<Entry> entries;
    std::vector<int> active;
    std::vector<Transition> plan;
    std::vector<int> issue;
    void advance() noexcept {
        for(int id:active) {
            auto& e=entries[id];
            e.ready=e.state.next();
        }
        for(int id:issue) plan[id].predict();
    }
};
// A single producer supplies a work list at the end of a roster. Resolving
// it between simulation ticks requires no game memory or priority changes.
struct Solver {
    Store& store;
    std::atomic<int> phase{0};
    std::thread worker;
    explicit Solver(Store& data):store(data),worker([this]{
        for(;;) {
            phase.wait(0,std::memory_order_acquire);
            if(phase.load(std::memory_order_acquire)==2) return;
            store.advance();
            signal(0);
        }
    }) {}
    void signal(int next) noexcept {
        phase.store(next,std::memory_order_release);
        phase.notify_one();
    }
    void join() noexcept { phase.wait(1,std::memory_order_acquire); }
    ~Solver() { join(); signal(2); worker.join(); }
};
enum Metric { Epochs, Accepted, Work, Idle, ChargedRows, Deferred, Blocked, Rebased,
              Forecast, ThreadRows, Imports, Reused, Forced, Checks, Changed,
              Invalid, Disabled, Staff, Boost, Product, Compute, PowerFail, Maint,
              SpeedFail, EndRecipe, WaitCache, ChangedState, Unsupported, Month,
              Running, Cold, CpuReady, CpuWork, CpuFail, CpuReset, SentWork, SentWait, CpuActive, CpuChange, Count };
struct Shared {
    std::int64_t stats[Count];
    i32 position,result;
};
static_assert(sizeof(Shared)==320);
#if defined(CSL_TIDE)
#include "Shore.hpp"
static constexpr int ValidModes=2047;
#else
static constexpr int ValidModes=255;
#endif
struct Book {
#if defined(CSL_TIDE)
    Shore shore;
#endif
    const Layout* layout;
    const Row* base;
    int capacity;
    std::vector<int> index;
    std::vector<int> order;
    Store store;
    StationStats owned{};
    StationStats* meter=&owned;
    std::vector<ComputeMeter> compute;
    Solver* solver=nullptr;
    Shared* ledger=nullptr;
    int mode=0;
    Book(const Layout* l,const Row* r,int n):layout(l),base(r),capacity(n),index(n,-1) {
        int count=0;
        for(int i=0;i<n;++i) if(r[i].base) {
            index[i]=count++;
            order.push_back(i);
        }
        store.entries.resize(count);
        store.active.reserve(count);
        store.plan.resize(count);
        store.issue.reserve(count);
    }
    ~Book() { delete solver; }
    bool bind(const ComputeRow* links,int n) {
        compute.resize(n);
        for(int i=0;i<n;++i) {
            auto& c=links[i];
            if(c.position<0 || c.position>=capacity || index[c.position]<0 ||
               !c.token || !c.charged || !c.required || !c.bucket || !c.consumed ||
               !c.ticks || !c.notification || !c.enabled) return false;
            auto& e=store.entries[index[c.position]];
            if(e.processor) return false;
            compute[i].port=c;
            e.processor=&compute[i];
        }
        return true;
    }
    void count(Metric m) noexcept { ++ledger->stats[m]; }
    bool open(Shared* s,int flags) {
        if(ledger || !s || s->result || (flags!=1 && ((flags&3)!=3 || (flags&~ValidModes)!=0))) return false;
        if(solver) solver->join();
        if((flags&4) && !solver) solver=new Solver(store);
        if(mode!=flags) for(auto& c:store.plan) c.ready=false;
        store.issue.clear();
        store.active.clear();
        mode=flags; ledger=s;
#if defined(CSL_TIDE)
        shore.info[0]+=shore.water.size();
#endif
        count(Epochs);
        return true;
    }
    bool close() noexcept {
        if(!ledger) return false;
        bool ok=ledger->result==0;
        if(ok && (mode&2) && (!store.active.empty() || !store.issue.empty())) {
            auto n=std::int64_t(store.active.size());
            meter->issued+=store.issue.size();
            ledger->stats[Forecast]+=n;
            if(mode&4) {
                ledger->stats[ThreadRows]+=n;
                solver->signal(1);
            } else store.advance();
        }
        ledger=nullptr;
        return ok;
    }
    int execute(const Row& r,int id) noexcept;
    int dispatch(const Row& r,int id) noexcept;
    int commit(const Row& r,int id,Transition& c) noexcept;
    void remember(const Row& r,int id,Transition& c,int value) noexcept;
    void touch(int id) const noexcept;
    int reject(Metric why) noexcept { count(why); return 0; }
    int active(const Row& r,Entry& e,int id,int n,int length,ComputeMeter* cpu) noexcept;
    int output(const Row& r,int hits,bool running) noexcept {
#if defined(CSL_VAULT_NETWORK)
        if(hits<0 && (mode&16)) {
            const int shipped=va_book_ship(&r,int(&r-base),mode&128,meter->ship);
            if(shipped>0) {
                count(running?SentWork:SentWait);
                return (shipped&1023)>>2;
            }
        }
#else
        (void)r; (void)running;
#endif
        return hits;
    }
    int report(const Row& r,Entry& e,int state,u8* category,int hits) noexcept {
        auto p=r.base; const auto d=layout->d;
        const auto month=get<u32>(p,d[UntilMonth]);
        const auto last=get<u16>(category,0);
        if(e.stateCode!=state || e.month!=month || e.tally!=last) {
            count(Rebased);
            e.stateCode=state; e.month=month; e.tally=last;
        }
        ++e.tally; --e.month;
        set(category,0,e.tally);
        set(p,d[UntilMonth],e.month);
        return (state==10?3:1)|(hits<<2)|((r.meter && state==10)?1024:0);
    }
};
static thread_local Book* operating=nullptr;

int Book::active(const Row& r,Entry& e,int id,int n,int length,ComputeMeter* cpu) noexcept {
    auto& k=e.state;
    const auto& a=*r.run;
    auto p=r.base; const auto d=layout->d;
    if(store.active.size()>=store.entries.size() || a.count<0 || a.count>8 || get<word>(a.animRef,0)!=a.animator ||
       get<word>(a.statesRef,0)!=a.states) return reject(Unsupported);
    int util=get<i32>(a.utilization,0),speed=get<i32>(a.speed,0);
    bool present=e.ready && n+1==k.done && k.duration==length && util==k.utilization &&
                 k.speed==speed && k.count==a.count;
    e.ready=false;
    for(int j=0;j<a.count;++j) {
        const auto& f=a.items[j];
        if(f.identity!=a.elements[j]) return reject(Changed);
        if(f.kind<1 || f.kind>4) return reject(Unsupported);
        int arg=f.kind==1?0:get<i32>(f.arg,0);
        int dir=f.kind==2?get<i32>(f.mult,0):0;
        auto& c=k.channel[j];
        if(c.kind!=f.kind || c.arg!=arg || c.direction!=dir) {
            present=false;
            c={f.kind,arg,dir};
        }
    }
    if(!present) {
        k.done=n; k.duration=length; k.utilization=util; k.speed=speed; k.count=a.count;
        if(!k.next()) return reject(Unsupported);
        count(Imports);
    } else count(Reused);
    const int low=get<i32>(a.lowPower,0),reserve=get<i32>(a.lowCompute,0);
    if(low<0 || reserve<0 || low>INT32_MAX-2 || reserve>INT32_MAX-2 ||
       (r.meter && get<i32>(r.charge,d[Cost])<0)) return reject(PowerFail);

    // All possible declines precede the very first write. A non-negative
    // flush is the physical latch proof and also advances the turn counters.
    int hits=flush(*layout,r);
    set(p,d[Done],k.done);
    for(int j=0;j<k.count;++j) set(a.items[j].destination,0,k.values[j]);
    set(a.paused,0,u8(0)); set(a.util,0,k.velocity); set(a.hasUtil,0,u8(1));
    set(a.progress,0,k.progress); set(a.hasProgress,0,u8(1));
    if(r.meter) {
        auto current=get<u32>(r.charge,d[Charged]),total=get<u32>(a.bucket,0);
        auto cost=get<u32>(r.charge,d[Cost]);
        if(current!=e.charged || total!=e.bucket) {
            e.charged=current; e.bucket=total;
            count(Forced);
        }
        e.charged-=cost; e.bucket+=cost;
        set(r.charge,d[Charged],e.charged);
        set(a.consumed,0,u8(1)); set(a.bucket,0,e.bucket);
        count(ChargedRows);
    }
    if(get<i32>(a.refillPower,0)>0 && low<a.maxPower) set(a.lowPower,0,i32(low+2));
    if(cpu) {
        if(cpu->take()) count(CpuReset);
        count(CpuWork);
    }
    if(get<i32>(a.refillCompute,0)>0 && reserve<a.maxCompute) set(a.lowCompute,0,i32(reserve+2));
    store.active.push_back(id);
    count(Work);
    hits=output(r,hits,true);
    if(hits<0) { count(Deferred); return 2048|3; }
    return report(r,e,10,a.category,hits);
}

int Book::execute(const Row& r,int id) noexcept {
    auto p=r.base;
    const auto d=layout->d;
    count(Checks);
    if(!p || get<u8>(p,d[Destroyed]) || !get<u8>(p,d[Enabled])) return reject(Disabled);
    if(!get<u8>(p,d[Workers])) return reject(Staff);
    if(get<u8>(p,d[Requested]) || get<u8>(p,d[Boosted])) return reject(Boost);
    if(!get<i32>(p,d[Assigned]) || get<word>(p,d[Haul]) ||
       get<u32>(p,d[Need]) || get<u32>(p,d[Missing])) return reject(Product);
    auto& e=store.entries[id];
    ComputeMeter* cpu=nullptr;
    if(auto current=get<word>(p,d[Computing])) {
        if(!(mode&8)) return reject(Compute);
        cpu=e.processor;
        if(!cpu || current!=cpu->port.token) return reject(CpuChange);
        if(!cpu->canTake()) return reject(CpuFail);
        count(CpuReady);
    }
    if(get<i32>(p,d[Speed])!=layout->hundred) return reject(SpeedFail);
    if(!r.broken || get<word>(p,d[Maintenance])!=r.maintenance || *r.broken) return reject(Maint);
    if(get<word>(p,d[Power])!=r.meter) return reject(Changed);
    if(r.meter) {
        auto c=r.charge;
        if(!c || get<i32>(c,d[Charged])<get<i32>(c,d[Cost]) || get<u8>(c,d[Surplus]) ||
           get<u32>(c,d[NoPower]) || get<i32>(c,d[Ticks])) return reject(PowerFail);
    }
    if(get<u32>(p,d[UntilMonth])==1) return reject(Month);
    const auto state=get<i32>(p,d[State]);
    if(get<word>(p,d[Recipe])) {
        if(state!=10) return reject(ChangedState);
        if(!r.run || r.reserved) return reject(Unsupported);
        auto n=get<i32>(p,d[Done]),length=get<i32>(p,d[Duration]);
        if(n<0 || n>=INT32_MAX-1 || n+1>=length) return reject(EndRecipe);
        count(Running);
        if(cpu) count(CpuActive);
        return active(r,e,id,n,length,cpu);
    }
    if(state==10 || state!=get<i32>(p,d[Waiting])) return reject(ChangedState);
    if(!get<u8>(p,d[Cached]) || get<i32>(p,d[Recipes])<=0) return reject(WaitCache);
    int hits=output(r,flush(*layout,r),false);
    count(Idle);
    if(hits<0) { count(Deferred); return 2048|1; }
    return report(r,e,state,p+d[state==6?B:state==8?C:D],hits);
}
#include "StationDispatch.hpp"
}
// Only the in-order dispatcher can resume an unresolved real send. It
// consumes this handshake at the exact position before calling another actor.
#define BOOK_API extern "C" __declspec(dllexport)
BOOK_API mill::Book* __cdecl mb_open(const mill::Layout* l,const mill::Row* rows,int n,int bytes,
    const mill::ComputeRow* cpus,int count,int stride) noexcept {
    if(!l || !rows || n<1 || bytes!=sizeof(mill::Shared) || count<0 || count>n ||
       (count && !cpus) || stride!=sizeof(mill::ComputeRow)) return nullptr;
    try {
        auto b=std::make_unique<mill::Book>(l,rows,n);
        if(!b->bind(cpus,count)) return nullptr;
        return b.release();
    } catch(...) { return nullptr; }
}
BOOK_API int __cdecl mb_enter(mill::Book* b,mill::Shared* s,int flags) noexcept {
    try {
        if(!b || mill::operating || !b->open(s,flags)) return 0;
        mill::operating=b;
        return 1;
    } catch(...) { return 0; }
}
BOOK_API int __cdecl mb_counters(mill::Book* b,mill::StationStats* stats,int size) noexcept {
    if(!b || b->ledger || size!=sizeof(mill::StationStats) || !stats) return 0;
    b->meter=stats;
    return 1;
}
BOOK_API int __cdecl mb_leave(mill::Book* b) noexcept {
    if(!b || b!=mill::operating) return 0;
    mill::operating=nullptr;
    return b->close()?1:0;
}
BOOK_API void __cdecl mb_free(mill::Book* b) noexcept {
    if(b && b==mill::operating) mill::operating=nullptr;
    delete b;
}
namespace mill {
int visit(Book& b,const Row& r,int pos,bool suspend) noexcept {
    if(pos<0 || pos>=b.capacity || &r!=b.base+pos || b.index[pos]<0 || b.ledger->result) return 0;
    int id=b.index[pos];
#if defined(CSL_TIDE)
    const bool coast=!b.shore.at.empty() && b.shore.at[pos]>=0;
    if(coast && !(b.mode&256))return 0;
    int value=coast && !b.shore.allow(pos)?0:b.mode==1?tick(*b.layout,r,37):b.dispatch(r,id);
    if(coast) {
        ++b.shore.info[value?((value&3)==3?3:4):5];
        if(value&2048)++b.shore.info[6];
    }
#else
    int value=b.mode==1?tick(*b.layout,r,37):b.dispatch(r,id);
#endif
    if(value) b.count(Accepted);
    if(!suspend) return value;
    if(value && (value&2048)==0) return value;
    // Report a decline too. No need to check the same state a second
    // time when the native loop drops into the managed continuation.
    b.ledger->position=pos;
    b.ledger->result=value?value:-1;
    if(!value) b.count(Blocked);
    return 0;
}
}
extern "C" int __cdecl mb_cursor(const void* l,const void* row,int pos) noexcept {
    auto b=mill::operating;
    auto r=static_cast<const mill::Row*>(row);
    if(!b || l!=b->layout) return mill::tick(*static_cast<const mill::Layout*>(l),*r,5);
    return mill::visit(*b,*r,pos,true);
}
#if defined(CSL_TIDE)
BOOK_API int __cdecl mb_shore(mill::Book* b,const mill::Shore::Area* links,int n,int stride,std::int64_t* stats,int bytes) noexcept {
    if(!b || b->ledger || n<0 || n>b->capacity || stride!=sizeof(mill::Shore::Area) || bytes!=128) return 0;
    try { return b->shore.bind(b->index,links,n,stats)?1:0; } catch(...) { return 0; }
}
extern "C" int __cdecl mb_coast(const void* l,const void* row,int pos) noexcept {
    auto b=mill::operating;
    if(!b || l!=b->layout || !(b->mode&256) || pos<0 || pos>=b->capacity ||
       b->shore.at.empty() || b->shore.at[pos]<0 || row!=b->base+pos) return 0;
    return mill::visit(*b,b->base[pos],pos,true);
}
#endif
BOOK_API int __cdecl mb_one(mill::Book* b,int pos) noexcept {
    if(!b || b!=mill::operating || pos<0 || pos>=b->capacity) return 0;
    return mill::visit(*b,b->base[pos],pos,false);
}
#if defined(CSL_BOOK_FIXTURE)
BOOK_API int __cdecl mb_fixture(mill::Book* b,int pos) noexcept {
    if(!b || b!=mill::operating || pos<0 || pos>=b->capacity) return 0;
    return mb_cursor(b->layout,b->base+pos,pos);
}
#endif
#undef BOOK_API
