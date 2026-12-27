// A physical elevator's queue stores CLR references. Read all scalar
// members from pinned fields, then describe pops, replacement and the
// single pending append in one command. The host publishes those commands
// before leaving the native span. A later transport may query the pending
// quantity in the same span, so clear those bits at the simulated cursor.
namespace flux_vault {
struct Elevator {
    Walk& a;
    Header& h;
    int row;
    const word* p;
    const word* info;
    static constexpr int Width=3;

    FP_INLINE int channel(const word* entry) const noexcept {
        auto key=a.identify(read<word>(entry[0]));
        return a.plain(key) && reinterpret_cast<const u8*>(info[13])[key]?key:-1;
    }
    FP_INLINE bool due(const word* entry) const noexcept {
        return static_cast<i32>(static_cast<u32>(a.step)-read<u32>(entry[2]))>=read<i32>(info[0]);
    }
    void schedule(int pops,int key,int amount,int stamp,int admitted,int quantity) noexcept {
        auto command=const_cast<word*>(info);
#if defined(CSL_VAULT_DOCKS)
        linkLift(h,command,row);
#else
        command[18]=0;
#endif
        command[19]=pops; command[20]=key; command[21]=amount;
        command[22]=static_cast<u32>(stamp);
        command[23]=admitted; command[24]=quantity;
#if !defined(CSL_VAULT_DOCKS)
        if(h.last) const_cast<word*>(h.outlets[h.last-1])[18]=row+1;
        else h.first=row+1;
        h.last=row+1;
        ++h.tally.dirty;
#endif
    }
    bool run() noexcept {
        auto q=p+flux_pass::Slots;
        auto& v=*reinterpret_cast<valve::Meter*>(q[0]);
        if(!v.enabled || !p[15] || !p[20] || read<u8>(p[0]) || !read<u8>(p[1]) ||
           read<int>(p[2])!=3 || read<word>(p[7])!=p[8] || read<word>(p[10])!=p[11] ||
           (p[12] && read<word>(p[12])!=p[13]) || read<word>(p[15])!=p[16] ||
           read<word>(p[18])!=p[19] || !read<u8>(p[20]) ||
           read<word>(p[21])!=p[22] || read<u8>(p[23])!=p[24] ||
           read<u16>(info[3])!=info[4] || read<word>(info[5])!=info[6] ||
           read<word>(info[7])!=info[8] || read<i32>(info[14])!=a.step) return false;
        const int head=read<int>(info[9]),tail=read<int>(info[10]),length=static_cast<int>(info[12]);
        int n=read<int>(p[17]);
        const int initial=read<i32>(p[3]),held=read<i32>(p[4]),pending=read<i32>(p[5]);
        if(length<1 || n<0 || n>length || head<0 || head>=length || tail<0 || tail>=length ||
           (head+n)%length!=tail || pending<0 || pending>0xffffff || initial<0 ||
           initial>INT32_MAX-pending || (pending && n==length)) return false;
        int pendingId=pending?a.identify(read<word>(info[1])):-1;
#if defined(CSL_VAULT_DOCKS)
        if(info[25]) pendingId=static_cast<int>(info[25])-1;
#endif
        if(pending && !a.plain(pendingId)) return false;
        auto at=[&](int k) noexcept {
            int j=head+k;
            return reinterpret_cast<const word*>(info[11])+Width*(j>=length?j-length:j);
        };
        i64 counted=0;
        int ready=0;
        for(int j=0;j<n;++j) {
            auto entry=at(j);
            int qty=read<i32>(entry[1]);
            if(qty<1 || qty>0xffffff) return false;
            counted+=qty;
            if(ready==j && due(entry)) {
                if(channel(entry)<0) return false;
                ++ready;
            }
        }
        if(counted!=initial || counted>0xffffff) return false;
#if defined(CSL_VAULT_PLANES)
        int target=ready?receiver(a,h,p[25],static_cast<int>(p[24])):-1;
#else
        int target=ready?link(a,p[25]):-1;
#endif
        if((ready && target<0) || ((held>0 || ready) && !valve::canPay(q))) return false;
        i32 rate=read<i32>(q[11]); u32 velocity=0;
        const bool play=initial>0 && held>0;
        if(play && p[12]) {
            if(!q[16] || !p[14]) return false;
            const auto base=std::int64_t(read<i32>(q[16]))*rate/100000;
            if(base>INT32_MAX || base<INT32_MIN) return false;
            velocity=static_cast<u32>(base)*read<u32>(q[17]);
        }
        // Every guard above is checked before *any* write, including
        // animation state and the first receiver's queue.
        if(play) {
            if(p[14]) { put(p[14],velocity); ++v.loop; }
            put(p[9],u8(0)); put(q[12],rate); put(q[13],u8(1));
            put(q[14],i32(0)); put(q[15],u8(1));
        } else {
            if(p[14]) put(p[14],i32(0));
            put(p[9],u8(1));
        }
        int remaining=initial,pops=0,remainder=0,product=0,stamp=0,ticks=held;
        while(pops<ready) {
            auto entry=at(pops);
            auto key=channel(entry);
            int qty=read<i32>(entry[1]);
            bool pair=pops+1<ready && channel(at(pops+1))==key;
            if(pair) { qty+=read<i32>(at(pops+1)[1]); ++h.tally.pairs; }
            bool stable=true;
            ++h.tally.offered;
#if defined(CSL_VAULT_PLANES)
            int sent=deliver(a,h,target,static_cast<int>(p[24]),key,(std::min)(qty,a.cap),stable);
#else
            int sent=a.putLine(target,key,(std::min)(qty,a.cap),stable);
#endif
            remaining-=sent;
            h.tally.elevated+=sent;
            if(sent!=qty) {
                if(pair) ++pops;
                if(pair || sent) {
                    product=key; remainder=qty-sent; stamp=read<i32>(entry[2]);
                }
                break;
            }
            pops+=pair?2:1;
            ticks=static_cast<int>(info[2]);
        }
        bool enqueue=pending && remaining<read<i32>(p[6]);
        if(enqueue) {
            put(p[5],u32(0));
#if defined(CSL_VAULT_DOCKS)
            auto record=const_cast<word*>(info);
            record[25]=record[26]=0;
#endif
            remaining+=pending;
            h.tally.admitted+=pending;
        }
        if(pops || remainder || enqueue)
            schedule(pops,product,remainder,stamp,enqueue?pendingId:0,enqueue?pending:0);
        put(p[3],remaining);
        if(ticks>0) {
            valve::pay(q,v);
            put(p[4],ticks-1);
        }
        ++v.lifts; ++h.tally.hoists;
        return true;
    }
};
}
