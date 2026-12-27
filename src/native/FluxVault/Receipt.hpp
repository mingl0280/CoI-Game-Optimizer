// A monthly report is two additions and a countdown. Until the first
// possible rollover they commute, even if the host reports some rows
// itself. We own only the additions from completed physical visits.
// Reports are visible synchronously on each getter, serializer or lease
// exit. The observation lock is taken once per prefix, never per row.
struct Receipt {
    Header* host=nullptr;
    u8** addresses=nullptr;
    u32* pending=nullptr;
    // b640 staggers monthly rollovers by entity. A common deadline
    // would stop the entire fleet on almost every frame. Each belt has
    // one intrusive entry at its earliest possible rollover instead.
    static constexpr int Slots=512;
    int total=0,epoch=0;
    u32* next=nullptr;
    // One append-only lane for managed continuations. A producer publishes
    // the count after the row, so even a getter on another thread may fold
    // a prefix without touching the producer's live cursor. Only one
    // simulation thread can append, only a locked observer can consume.
    u32* tail=nullptr;
    u32 seen=0;
    static constexpr u32 Direct=0x80000000u;
    void collect() noexcept {
        if(!tail) return;
        const auto limit=std::atomic_ref<u32>(tail[0]).load(std::memory_order_acquire);
        if(limit>=u32(total) || limit<seen) { ++faults; return; }
        while(seen<limit) {
            auto v=tail[++seen];
            auto i=(v&Direct)?~v:v;
            if(i>=u32(total) || !addresses[i] || pending[i]==flux_pinned::Ticker::Due) {
                ++faults;
                continue;
            }
            pending[i]+=(v&Direct)?1u:65536u;
            ++host->tally.remote;
            ++carried;
        }
    }
    u32 due[Slots]{};
    i32 first=0,second=0;
    i64 carried=0,published=0,barriers=0,faults=0;
    bool frame=false;

    void emit(int i) noexcept {
        auto value=pending[i];
        if(!value || value==flux_pinned::Ticker::Due) return;
        auto p=addresses[i];
        if(!p) { ++faults; return; }
        const u32 a=value&65535,b=value>>16;
        const u32 left=load<u32>(p,0);
        if(left<=a+b) ++faults;
        store<u16>(p,first,u16(load<u16>(p,first)+a));
        store<u16>(p,second,u16(load<u16>(p,second)+b));
        store<u32>(p,0,left-a-b);
        pending[i]=0;
        carried-=a+b;
        ++published;
    }
    bool publish() noexcept {
#if defined(CSL_SLEEP)
        if(flux_pinned::ticker.sleep.bound() && !flux_pinned::ticker.sleep.observe()) ++faults;
#endif
        if(!pending || !carried) return !faults;
        ++barriers;
        for(int i=0;i<total;i++) {
            if(i+14<total && pending[i+14] && addresses[i+14])
                _mm_prefetch(reinterpret_cast<const char*>(addresses[i+14]),_MM_HINT_T0);
            emit(i);
        }
        if(carried) ++faults;
        return faults==0;
    }
    void schedule(int i,int now) noexcept {
        auto left=load<u32>(addresses[i],0);
        u32 steps=left>1?(std::min)(left-1,u32(Slots-1)):1;
        pending[i]=left>1?0:flux_pinned::Ticker::Due;
        auto& bucket=due[(u32(now)+steps)&(Slots-1)];
        next[i]=bucket|(left>1?0:Direct);
        bucket=u32(i+1);
    }
    bool release() noexcept {
        std::lock_guard<std::mutex> lock(flux_pinned::ticker.mutex);
        if(frame) return false;
        bool ok=publish();
#if defined(CSL_SLEEP)
        if(flux_pinned::ticker.sleep.bound() && !flux_pinned::ticker.sleep.release()) ok=false;
#endif
        *this={};
        return ok;
    }
    bool observe() noexcept {
        std::lock_guard<std::mutex> lock(flux_pinned::ticker.mutex);
        if(frame) collect();
        if(frame) host->tally.cached+=flux_pinned::ticker.posts;
        carried+=flux_pinned::ticker.posts;
        flux_pinned::ticker.posts=0;
        return publish();
    }
    int start(Header& h,int now) noexcept {
        std::lock_guard<std::mutex> lock(flux_pinned::ticker.mutex);
        if(frame || (host && host!=&h) || !h.lease || !h.lease->graph ||
           !h.count || (h.flags&Columns)) return 0;
#if defined(CSL_SLEEP)
        auto& sleep=flux_pinned::ticker.sleep;
        const bool requested=(h.flags&1048576)!=0;
        const bool changed=requested!=sleep.bound();
#else
        constexpr bool changed=false;
#endif
        if(!host || changed || u32(now)!=u32(epoch)+1u) {
            if(host && !publish()) return 0;
#if defined(CSL_SLEEP)
            if(sleep.bound() && !sleep.release()) return 0;
#endif
            host=&h;
            total=h.count;
            addresses=Plane::addresses(h);
            // Reuse one unused column, disjoint from the legacy plane
            // worker. Reset the whole plane metadata on transitions.
            pending=reinterpret_cast<u32*>(addresses+h.count);
            std::fill_n(pending,3*h.count,u32(0));
            next=pending+h.count;
            std::fill_n(due,Slots,u32(0));
            auto d=h.lease->graph->delta;
            first=d[MonthA]; second=d[MonthB];
            // Unique addresses were verified at bind. Each physical
            // belt advances at most once per world step. Even fully
            // managed reports cannot reach rollover before this bound.
            for(int i=0;i<total;i++) {
                if(!addresses[i]) continue;
                if(i+16<total && addresses[i+16])
                    _mm_prefetch(reinterpret_cast<const char*>(addresses[i+16]),_MM_HINT_T0);
                schedule(i,now);
            }
#if defined(CSL_SLEEP)
            if(requested && !sleep.bind(total,addresses,pending)) return 0;
#endif
        } else {
            auto& head=due[u32(now)&(Slots-1)];
            while(head) {
                int i=int(head)-1;
                head=next[i]&~Direct;
#if defined(CSL_SLEEP)
                if(requested && !sleep.settle(i)) return 0;
#endif
                emit(i);
                schedule(i,now);
#if defined(CSL_SLEEP)
                if(requested && !sleep.deadline(i,pending[i]==flux_pinned::Ticker::Due)) return 0;
#endif
            }
        }
#if defined(CSL_SLEEP)
        if(requested && !sleep.begin(u32(now))) return 0;
#endif
        epoch=now;
        frame=true;
        tail=(h.flags&262144)?next+total:nullptr;
        if(tail) { tail[0]=0; seen=0; }
        flux_pinned::ticker.ledger=pending;
        flux_pinned::ticker.graph=h.lease->graph;
        h.lease->flags|=flux_pinned::Ticker::Enabled;
        return 1;
    }
    int end(Header& h,bool cancelled) noexcept {
        std::lock_guard<std::mutex> lock(flux_pinned::ticker.mutex);
        if(!frame || host!=&h) return 0;
        collect();
        tail=nullptr;
        auto& state=flux_pinned::ticker;
#if defined(CSL_SLEEP)
        auto& sleep=state.sleep;
        if(sleep.active()) {
            if(!sleep.finish() || sleep.faults) ++faults;
            h.tally.passive=sleep.claimed;
            h.tally.folds=sleep.writes;
            h.tally.wakeups=sleep.departures;
            sleep.claimed=sleep.departures=sleep.writes=0;
        }
#endif
        h.tally.cached+=state.posts;
        carried+=state.posts;
        state.posts=0;
        state.ledger=nullptr; state.graph=nullptr;
        h.lease->flags&=~flux_pinned::Ticker::Enabled;
        frame=false;
        if(cancelled || h.lease->mismatch || faults) {
            publish();
        }
        h.tally.posted=published; h.tally.fenced=barriers; h.tally.faults=faults;
        published=barriers=0;
        return faults?0:1;
    }
};
static Receipt receipt;
