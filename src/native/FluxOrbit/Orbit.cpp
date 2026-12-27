// Optional address-tape workers. Collect pinned addresses on the sim
// thread; helper threads only stream prefetch hints, never dereferencing
// game data or making an assumption about its current value.
#include <vector>
#include "../FluxCurrent/Current.cpp"

namespace flux_orbit {
using namespace flux_pinned;
using flux_pass::Window;
using flux_atlas::Board;
struct Actor { const void* values[8]; };
struct Hints {
    std::vector<const void*> data;
    std::vector<int> starts;
    void add(const void* p) {
        if(!p) return;
        size_t top=data.size();
        for(size_t k=0;k<12 && k<top;++k)
            if(((reinterpret_cast<word>(p)^reinterpret_cast<word>(data[top-k-1]))&~word(63))==0) return;
        data.push_back(p);
    }
    void delta(const u8* p,i32 offset) {
        if(p) add(reinterpret_cast<const void*>(reinterpret_cast<word>(p)+offset));
    }
    void close() { starts.push_back((int)data.size()); }
    void finish() { starts.back()=(int)data.size(); }
    void prepare() { data.clear(); starts.clear(); close(); }
    template<int hint> FP_INLINE void send(int first,int end) const noexcept {
        int limit=starts[end];
        auto p=data.data();
        for(int j=starts[first];j<limit;++j) _mm_prefetch(reinterpret_cast<const char*>(p[j]),hint);
    }
};
struct Tape {
    Hints base,shape,actors;
#if defined(CSL_VAULT_NETWORK)
    // Sim-thread snapshot. The helper never follows a live mode array.
    // A changed entry can cost a cache hint, never a simulation visit.
    std::vector<i32> previous;
#endif
#if defined(CSL_TAPE_TRIAL)
    // Compile the alternatives only in the isolated replay. The ordered
    // dispatch still owns all reads/writes, including all miss decisions.
    Hints fused,sparse;
    void compileHints() {
        fused.prepare(); sparse.prepare();
        for(int i=0;i<count;++i) {
            auto append=[i](Hints& dst,const Hints& src) {
                for(int j=src.starts[i];j<src.starts[i+1];++j) dst.add(src.data[j]);
            };
            append(fused,actors); append(fused,base); append(fused,shape);
            append(sparse,actors); append(sparse,base);
            fused.close(); sparse.close();
        }
    }
#endif
    std::int64_t revision{};
    int count{};
    bool compile(const Window& w,const Actor* roots,std::int64_t version) {
        revision=0;
        auto& g=*w.graph;
        count=g.size;
#if defined(CSL_VAULT_NETWORK)
        previous.resize(count);
#endif
        Board* board=nullptr;
        std::memcpy(&board,reinterpret_cast<const u8*>(&w)+sizeof(Window),sizeof(board));
        base.prepare(); shape.prepare(); actors.prepare();
        int t=0;
        for(int i=0;i<w.size;++i) {
            const auto& row=w.rows[i];
            int tag=row.type&7;
            if(tag!=1) {
                actors.add(w.rows+i);
                actors.add(w.actual+i);
                for(auto p:roots[i].values) actors.add(p);
                // Addresses in the fixed Turn.Ports binding, never
                // equality tokens, counts, indices, or port IDs. Mill
                // leases can be shorter lived, so avoid their pointers.
                auto dock=row.data;
                if(dock && (tag==3 || tag==4)) {
                    auto add=[&](int k) { actors.add(reinterpret_cast<const void*>(dock[k])); };
                    actors.add(dock);
                    add(0); add(2); add(3); add(4); add(9);
                    if(tag==3) {
                        add(5); add(14); add(17); add(20); add(25);
                    } else {
                        add(10); add(16); add(19); add(23); add(24); add(26); add(29); add(36);
                    }
                }
                continue;
            }
            if(t>=count) return false;
            auto& c=g.cells[t];
            base.add(g.cells+t);
            base.add(c.left);
            base.add(c.stored);
            base.delta(c.left,g.delta[Moving]);
            if(auto f=c.flow) {
                base.add(f->count);
                base.add(f->points);
                base.add(f->recent);
                shape.add(f);
            }
            if(auto gate=c.gate) {
                for(;;++gate) {
                    base.add(gate);
                    base.add(gate->count);
                    base.add(gate->input[0].qty);
                    base.add(gate->input[1].qty);
                    base.add(gate->input[2].qty);
                    base.add(gate->match);
                    base.add(gate->list);
                    shape.add(gate->proof);
                    if(!(gate->reserved&256)) break;
                }
            }
            shape.add(w.rows+i);
            shape.add(w.actual+i);
            shape.add(w.owners+i);
            shape.add(g.modes+t);
            if(g.latched) shape.add(g.latched+t);
            if(board) {
                auto& n=board->nodes[t];
                shape.add(&n);
                if(n.hub) {
                    shape.add(n.hub);
                    auto slot=board->slots+n.hub->base;
                    shape.add(slot);
                    shape.add(slot->bits);
                    shape.add(slot->time);
                    shape.add(n.hub->reserve);
                } else if(n.line) {
                    shape.add(n.line->tail);
                    shape.add(n.line->version);
                    shape.add(n.line);
                }
                if(n.end>n.start) shape.add(board->exits+n.start);
            }
            ++t;
            base.close(); shape.close(); actors.close();
        }
        if(t!=count) return false;
        actors.finish();
#if defined(CSL_TAPE_TRIAL)
        compileHints();
#endif
        revision=version;
        return true;
    }
};
enum {Shape=1,Actors=2,Outer=4,Far=8,Secondary=16,Separate=32,Near=64,NoInner=128,Park=256,Reduced=4096};
struct Crew {
    std::atomic<int> status{0},index{0};
    int flags{},seen{};
    const Tape* tape{};
    std::thread thread;
    Crew():thread([this] { work(); }){}
    ~Crew() {
        cancel();
        status.store(3,std::memory_order_release);
        status.notify_one();
        thread.join();
    }
    void start(const Tape& table,int mode) noexcept {
        tape=&table; flags=mode; seen=0;
        index.store(0,std::memory_order_relaxed);
        status.store(1,std::memory_order_release);
        status.notify_one();
    }
    void cancel() noexcept {
        int pending=1;
        if(!status.compare_exchange_strong(pending,0,std::memory_order_acq_rel) && pending==2) {
            index.store(-1,std::memory_order_release);
            if(flags&Park) index.notify_one();
            status.wait(2,std::memory_order_acquire);
        }
    }
    void advance(int n) noexcept {
        index.store(n,std::memory_order_release);
        if(flags&Park) index.notify_one();
    }
    template<int hint> FP_INLINE void touch(int first,int end) const noexcept {
#if defined(CSL_VAULT_NETWORK)
        if(flags&Reduced) {
            if(flags&Actors) tape->actors.send<hint>(first,end);
            auto quiet=[&](int i) { int m=tape->previous[i]; return m==1 || m==4; };
            for(int k=first;k<end;) {
                while(k<end && quiet(k)) ++k;
                int at=k;
                while(k<end && !quiet(k)) ++k;
                if(at<k) {
                    if(!(flags&Secondary)) tape->base.send<hint>(at,k);
                    if(flags&Shape) tape->shape.send<hint>(at,k);
                }
            }
            return;
        }
#endif
#if defined(CSL_TAPE_TRIAL)
        if(flags&512) {
            const auto& merge=(flags&1024)?tape->sparse:tape->fused;
            merge.send<hint>(first,end);
            return;
        }
        if(flags&1024) {
            tape->base.send<hint>(first,end);
            tape->actors.send<hint>(first,end);
            return;
        }
#endif
        if(!(flags&Secondary)) tape->base.send<hint>(first,end);
        if(flags&Shape) tape->shape.send<hint>(first,end);
        if(flags&Actors) tape->actors.send<hint>(first,end);
    }
    void work() noexcept {
        for(;;) {
            status.wait(0,std::memory_order_acquire);
            int observed=1;
            if(!status.compare_exchange_strong(observed,2,std::memory_order_acquire)) {
                if(observed==3) return;
                continue;
            }
            int current=0;
            int lead=(flags&Near)?((flags&Far)?384:192):((flags&Far)?1536:768);
            int n=tape->count;
            while(current<n) {
                int sent=index.load(std::memory_order_acquire);
                if(sent<0) break;
                if(current<sent) current=sent;
                if(current>=sent+lead) {
                    if(flags&Park) index.wait(sent,std::memory_order_acquire);
                    else for(int k=0;k<10;++k) _mm_pause();
                    continue;
                }
                int end=(std::min)(current+32,n);
                if(flags&Outer) touch<_MM_HINT_T1>(current,end);
                else touch<_MM_HINT_T0>(current,end);
                seen+=end-current;
                current=end;
            }
            status.store(0,std::memory_order_release);
            status.notify_one();
        }
    }
};
struct Engine {
    Tape table;
    Crew primary,extra;
    int mode{},sent{},live{};
} *engine;
}
TP_EXPORT int or_init(int actor,int slots) noexcept {
    using namespace flux_orbit;
    if(actor!=sizeof(Actor) || slots!=flux_pass::Slots || !flux_current::frame.helper) return 0;
    try { if(!engine) engine=new Engine; }
    catch(...) { return 0; }
    return 0x5921;
}
TP_EXPORT void or_close() noexcept {
    if(flux_orbit::engine && flux_orbit::engine->live && flux_orbit::engine->mode==1) cur_end();
    delete flux_orbit::engine;
    flux_orbit::engine=nullptr;
}
TP_EXPORT int or_begin(flux_pass::Window* w,flux_orbit::Actor* roots,std::int64_t revision,int mode) noexcept {
    using namespace flux_orbit;
    if(!engine || !w || !w->graph || w->size<1 || w->graph->size<1 ||
       !roots || !revision || mode<1 || engine->live || flux_current::frame.w) return 0;
    auto& e=*engine;
    if(e.table.revision!=revision) {
        try { if(!e.table.compile(*w,roots,revision)) return 0; }
        catch(...) { return 0; }
    }
    if(e.table.count!=w->graph->size) return 0;
    Board* board=nullptr;
    std::memcpy(&board,reinterpret_cast<const u8*>(w)+sizeof(Window),sizeof(board));
    e.live=board?2:1;
    e.mode=mode; e.sent=0;
    if(mode==1) {
        if(cur_begin(w,78|(board?128:0))) return 1;
        e.live=0; return 0;
    }
    if(mode>=2) {
        int flags=mode-2;
#if defined(CSL_VAULT_NETWORK)
        if(flags&Reduced) std::memcpy(e.table.previous.data(),w->graph->modes,sizeof(i32)*e.table.count);
#endif
        if(flags&NoInner) w->flags&=127;
        if(flags&Separate) {
            e.primary.start(e.table,flags&~(Shape|Actors));
            e.extra.start(e.table,flags|Secondary);
        } else e.primary.start(e.table,flags);
    }
    return 1;
}
TP_EXPORT int or_run(flux_pass::Window* w,int i,int sent) noexcept {
    using namespace flux_orbit;
    auto& e=*engine;
    if(e.mode==1) return cur_run(w,i,sent);
    if(sent>=e.sent+32) {
        e.sent=sent;
        e.primary.advance(sent);
        if((e.mode-2)&Separate) e.extra.advance(sent);
    }
    return e.live==2?at_run(w,i,sent):tp_pump(w,i,sent);
}
TP_EXPORT int or_end() noexcept {
    using namespace flux_orbit;
    auto& e=*engine;
    e.live=0;
    if(e.mode==1) return cur_end();
    if(e.mode<2) return 0;
    e.primary.cancel();
    if((e.mode-2)&Separate) {
        e.extra.cancel();
        return e.primary.seen+e.extra.seen;
    }
    return e.primary.seen;
}
