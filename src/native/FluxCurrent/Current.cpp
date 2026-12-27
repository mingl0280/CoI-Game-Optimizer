// Experimental standalone n12 replay. Keep all original exports available.
#include <atomic>
#include <thread>
#include <new>
#include "../FluxAtlas/Bundle.cpp"

namespace flux_current {
using namespace flux_pinned;
using flux_pass::Window;
enum {Core=1, Along=2, Wide=4, Cover=8, Warm=16, NoInner=32, Stream=64, Static=128, Park=256};

// A scout receives immutable addresses from the current Turn lease. No
// managed value is loaded on the helper, no speculative result is reused.
// In particular it never reads modes, stamp, quantity, storage or power.
template<int hint>
FP_INLINE void touch(const void* location) noexcept {
    if(location) _mm_prefetch(reinterpret_cast<const char*>(location),hint);
}
template<int hint>
void ahead(const Image& g,int from,int to,int flags) noexcept {
    const auto d=g.delta;
    for(int i=from;i<to;++i) {
        const auto& entry=g.cells[i];
        if(entry.left) {
            touch<hint>(entry.left);
            if(flags&Wide) touch<hint>(reinterpret_cast<const u8*>(reinterpret_cast<word>(entry.left)+d[Moving]));
        }
        if(entry.stored) touch<hint>(entry.stored);
        if(auto gate=entry.gate) {
            touch<hint>(gate);
            touch<hint>(gate->count);
            touch<hint>(gate->input[0].qty);
            if(flags&Wide) {
                touch<hint>(gate->list);
                touch<hint>(gate->match);
                touch<hint>(gate->input[1].qty);
                touch<hint>(gate->input[2].qty);
            }
        }
        if(flags&Along) if(auto f=entry.flow) {
            touch<hint>(f->count);
            touch<hint>(f->points);
            touch<hint>(f->recent);
        }
    }
}
void fetch(const Image& g,int start,int end,int flags) noexcept {
    if(flags&Warm) ahead<_MM_HINT_T1>(g,start,end,flags);
    else ahead<_MM_HINT_T0>(g,start,end,flags);
}
struct Scout {
    std::atomic<int> command{0}; // idle, posted, claimed, closed
    std::atomic<int> progress{-1};
    const Image* graph{};
    int mask{},total{};
    std::thread worker;
    Scout():worker([this]{ loop(); }){}
    ~Scout() {
        end();
        command.store(3,std::memory_order_release);
        command.notify_one();
        worker.join();
    }
    void begin(const Image* g,int flags) noexcept {
        graph=g; mask=flags; total=0;
        progress.store(0,std::memory_order_relaxed);
        command.store(1,std::memory_order_release);
        command.notify_one();
    }
    void end() noexcept {
        int pending=1;
        if(!command.compare_exchange_strong(pending,0,std::memory_order_acq_rel) && pending==2) {
            progress.store(-1,std::memory_order_release);
            if(mask&Park) progress.notify_one();
            command.wait(2,std::memory_order_acquire);
        }
    }
    void loop() noexcept {
        for(;;) {
            command.wait(0,std::memory_order_acquire);
            int expected=1;
            if(!command.compare_exchange_strong(expected,2,std::memory_order_acquire)) {
                if(expected==3) return;
                continue;
            }
            auto& g=*graph;
            const int distance=(mask&Cover)?768:192;
            int at=0;
            while(at<g.size) {
                int position=progress.load(std::memory_order_acquire);
                if(position<0) break;
                if(position>at) at=position;
                const int limit=(std::min)(g.size,position+distance);
                if(at>=limit) {
                    if(mask&Park) progress.wait(position,std::memory_order_acquire);
                    else for(int k=0;k<12;++k) _mm_pause();
                    continue;
                }
                int next=(std::min)(at+48,limit);
                fetch(g,at,next,mask);
                total+=next-at;
                at=next;
            }
            command.store(0,std::memory_order_release);
            command.notify_one();
        }
    }
};
struct Frame {
    int mode{},threshold{},seen{},issued{},runs{};
    Window* w{};
    Scout* helper{};
    void prepare(Window* state,int flags) noexcept {
        w=state; mode=flags; runs=seen=issued=threshold=0;
        if(mode&NoInner) state->flags&=127;
        if(mode&Stream) helper->begin(state->graph,flags);
    }
    FP_INLINE void pulse(Window* state,int first) noexcept {
        if(state!=w) return;
        ++runs;
        auto& g=*state->graph;
        if((mode&Stream) && first>seen+32) {
            seen=first;
            helper->progress.store(first,std::memory_order_release);
            if(mode&Park) helper->progress.notify_one();
        }
        if((mode&Core) && first+12>=threshold) {
            int start=(std::max)(threshold,first);
            threshold=(std::min)(g.size,first+((mode&Cover)?64:24));
            if(start<threshold) {
                fetch(g,start,threshold,mode);
                issued+=threshold-start;
            }
        }
    }
} frame;
}
TP_EXPORT int cur_init() noexcept {
    using namespace flux_current;
    if(!frame.helper) {
        try { frame.helper=new Scout; }
        catch(...) { return 0; }
    }
    return 0x2032;
}
TP_EXPORT void cur_close() noexcept {
    using namespace flux_current;
    delete frame.helper; frame={};
}
TP_EXPORT int cur_begin(flux_pass::Window* w,int flags) noexcept {
    using namespace flux_current;
    if(!frame.helper || frame.w || !w || !w->graph) return 0;
    frame.prepare(w,flags);
    return 1;
}
TP_EXPORT int cur_run(flux_pass::Window* w,int position,int sent) noexcept {
    using namespace flux_current;
    frame.pulse(w,sent);
    if(frame.mode&Static) return at_run(w,position,sent);
    return tp_pump(w,position,sent);
}
TP_EXPORT int cur_end() noexcept {
    using namespace flux_current;
    int fetched=0;
    if(frame.mode&Stream) { frame.helper->end(); fetched=frame.helper->total; }
    frame.w=nullptr;
    return fetched;
}
