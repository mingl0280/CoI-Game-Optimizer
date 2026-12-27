// Included in flux_vault after the lease header and the row image.
// Every address here is an independently pinned ldflda. Neither helper
// owns a CLR reference. A frame fence precedes any possible unpin.
struct Plane;
struct Reporter {
    std::atomic<int> status{0}; // 0 available, 1 published, 2 closing
    int first{},last{},faults{};
    std::thread thread;
    explicit Reporter(Plane& map);
    void join() noexcept {
        for(int k=0;k<64;k++) {
            if(status.load(std::memory_order_acquire)==0) return;
            _mm_pause();
        }
        status.wait(1,std::memory_order_acquire);
    }
    ~Reporter() {
        join();
        status.store(2,std::memory_order_release);
        status.notify_one();
        thread.join();
    }
    void give(int from,int to) noexcept {
        first=from; last=to;
        status.store(1,std::memory_order_release);
        status.notify_one();
    }
};
struct Plane {
    static constexpr size_t Width=sizeof(u8*)+3*sizeof(u32);
    // Physical transport order, excluding unrelated equipment. next[]
    // is authoritative only for consecutive visits in this exact lease.
    // next[i]==1 delegates the original end-of-month transition.
    Header* h{};
    u8** address{};
    u32 *stamp{},*next{},*work{};
    Reporter* helper{};
    int count{},submitted{},previous{},flags{},category[2]{};
    u32 epoch{};
    static u8** addresses(Header& header) noexcept {
        return reinterpret_cast<u8**>(image(&header)+header.size);
    }
    static bool bind(Header& header) noexcept {
        auto p=addresses(header);
        // The lease is allocated as a zeroed, pinned byte[]. Distinct
        // physical rows must not be aliases of the same private clock.
        int belts=0;
        for(int i=0;i<header.count;++i)
            if(header.cells[i].left) p[belts++]=header.cells[i].left;
        std::sort(p,p+belts,[](const u8* a,const u8* b) {
            return reinterpret_cast<word>(a)<reinterpret_cast<word>(b);
        });
        for(int i=1;i<belts;++i) if(p[i]==p[i-1]) return false;
        for(int i=0;i<header.count;++i) p[i]=header.cells[i].left;
        return true;
    }
    bool active() const noexcept { return h!=nullptr; }
    void release() noexcept { delete helper; helper=nullptr; }
    bool start(Header& header,u32 serial) noexcept {
        if(h || !(header.flags&Columns) || !header.lease || !header.lease->graph) return false;
        if((header.flags&Helper) && !helper) {
            try { helper=new Reporter(*this); }
            catch(...) { return false; }
        }
        h=&header;
        flags=h->flags;
        epoch=serial;
        address=addresses(header);
        stamp=reinterpret_cast<u32*>(address+h->count);
        next=stamp+h->count;
        work=next+h->count;
        count=submitted=0;
        previous=-1;
        auto delta=header.lease->graph->delta;
        category[0]=delta[MonthB]; category[1]=delta[MonthA];
        return true;
    }
    // Only private monthly fields may be written here. All gates, wakes,
    // energy, animation, origin and queue mutations stay at their cursor.
    int apply(int first,int last) const noexcept {
        int mismatch=0;
        for(int j=first;j<last;++j) {
            if(j+10<last)
                _mm_prefetch(reinterpret_cast<const char*>(address[work[j+10]>>1]),_MM_HINT_T0);
            const auto key=work[j];
            auto i=key>>1;
            auto p=address[i];
            auto field=category[key&1];
            u32 left=load<u32>(p,0)-1u;
            // Compare before overwriting, even on retained predictions.
            // A disagreement rejects the candidate for the full lease.
            if(left!=next[i]) ++mismatch;
            store<u16>(p,field,static_cast<u16>(load<u16>(p,field)+1u));
            store<u32>(p,0,left);
        }
        return mismatch;
    }
    void flush() noexcept {
        if(count>submitted) {
            h->tally.faults+=apply(submitted,count);
            submitted=count;
        }
        if((flags&Helper) && h->tally.remote) {
            if(helper->status.load(std::memory_order_acquire)!=0) {
                ++h->tally.fenced;
                helper->join();
            }
            h->tally.faults+=helper->faults;
            helper->faults=0;
        }
    }
    void stop() noexcept {
        flush();
        h->tally.posted=count;
        h->tally.invalid+=h->tally.faults;
        h=nullptr; address=nullptr; stamp=next=work=nullptr;
    }
    FP_INLINE u32 remainder(int i,const u8* p) noexcept {
        if(i<=previous || count>=h->count) {
            flush();
            ++h->tally.faults;
            h->flags&=~Columns;
            return load<u32>(p,0);
        }
        if((flags&Retain) && epoch && stamp[i]==epoch) {
            ++h->tally.cached;
            return next[i];
        }
        return load<u32>(p,0);
    }
    FP_INLINE void post(int i,bool moving,u32 tick) noexcept {
        if(!(h->flags&Columns)) {
            auto p=address[i];
            auto d=category[moving];
            store<u16>(p,d,static_cast<u16>(load<u16>(p,d)+1u));
            store<u32>(p,0,tick-1u);
            return;
        }
        previous=i;
        stamp[i]=epoch+1;
        next[i]=tick-1;
        work[count++]=static_cast<u32>((i<<1)|int(moving));
        // A short IPC wake per small transport run outweighs the useful
        // work. With getter fences in force, dispatch cache-sized writes
        // several hundred actors behind the live simulation cursor.
        if((flags&Helper) && count-submitted>=((flags&Journal)?512:96) &&
           helper->status.load(std::memory_order_acquire)==0) {
            h->tally.remote+=count-submitted;
            ++h->tally.sweeps;
            helper->give(submitted,count);
            submitted=count;
        }
    }
};
Reporter::Reporter(Plane& map):thread([this,&map] {
    for(;;) {
        status.wait(0,std::memory_order_acquire);
        if(status.load(std::memory_order_acquire)==2) return;
        faults+=map.apply(first,last);
        status.store(0,std::memory_order_release);
        status.notify_one();
    }
}) {}
static std::mutex visibility;
static Plane plane;
