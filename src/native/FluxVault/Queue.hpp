// Zipper and Sorter are independent observer barriers in the original
// dispatcher. Retire an observer only at its physical cursor. Outstanding
// quantity writes are already visible. A pending reference or ambiguous
// FIFO pair forces a handover before any cursor or power update.
namespace flux_vault {
struct QueueStep {
    static constexpr int portWidth=14;
    static bool intact(const word* r) noexcept {
        if((r[13] && !read<u8>(r[13])) ||
           (r[11] && read<i32>(r[11])!=int(r[12])) || !read<u8>(r[5]) || read<u8>(r[6]) ||
           read<word>(r[0])!=r[1] || read<u8>(r[2])!=r[3] || read<u16>(r[7])!=r[8] ||
           read<word>(r[9])!=r[10]) return false;
        return true;
    }
    static bool held(Walk& a,const word* r,int key) noexcept {
        if(!r[0]) return r[13] && !read<u8>(r[13]);
        if(!intact(r)) return false;
        if(flux_pass::gate(r)) return true;
        auto base=reinterpret_cast<word>(a.g.latched);
        if(!base || r[4]<base || (r[4]-base)%sizeof(u16)) return false;
        auto index=(r[4]-base)/sizeof(u16);
        return index<word(a.g.size) && key>=0 && Proof::shut(a,int(index),int(r[3]));
    }
    // Exactly one due item with no pending input. Check both priority bands
    // before the first mutation. A full release restarts the power timer.
    static bool ship(Walk& a,Header& h,int index,const word* p,int primary,int regular,
                     int key,int amount,int& ticks) noexcept {
        if(read<i32>(p[21]) || !p[43] || !valve::canPay(p+44) ||
           a.cap<=0 || a.cap>0xffffff || *a.b.proto[key].maximum<=0) return false;
        auto ports=reinterpret_cast<const word*>(p[32]);
        int targets[8];
        for(int j=0;j<primary+regular;++j) {
            auto r=ports+j*portWidth;
            if(!r[0] || !intact(r)) return false;
            targets[j]=receiver(a,h,r[4],int(r[3]));
            if(targets[j]<0) return false;
            for(int k=0;k<j;++k) if(targets[k]==targets[j]) return false;
        }
        int left=amount;
        auto band=[&](int base,int count,word field) {
            int cursor=read<i32>(field);
            for(int j=0;j<count && left;++j) {
                if(++cursor==count) cursor=0;
                int slot=base+cursor;
                bool stable=false;
                left-=deliver(a,h,targets[slot],int(ports[slot*portWidth+3]),key,(std::min)(left,a.cap),stable);
            }
            put<i32>(field,cursor);
        };
        if(primary) band(0,primary,p[28]);
        if(regular && left && left>read<i32>(p[22])) band(primary,regular,p[29]);
        if(left!=amount) {
            put<i32>(p[5],left);
            if(!left) ticks=int(p[43]);
            auto cmd=const_cast<word*>(p);
            cmd[41]=left;
            cmd[42]=h.resume+1;
            h.resume=index;
            ++h.tally.queue;
            h.tally.changed+=amount-left;
        } else ++h.tally.sealed;
        return true;
    }
    static bool update(Walk& a,int index) noexcept {
        auto& h=*static_cast<Header*>(a.vault);
        if(!(h.flags&Prove) || !(h.flags&Outputs) || !h.outlets || !h.outlets[index]) return false;
        auto p=h.outlets[index];
        auto& t=h.tally;
        ++t.sweeps;
        if(read<u8>(p[1])) return false;
        if(!read<u8>(p[0])) { ++t.sleep; return true; }
        bool zipper=p[12]==1;
        int amount=read<i32>(p[5]),ticks=read<i32>(p[6]);
        auto power=p+44;
        if(amount<0 || (ticks>0 && !valve::canPay(power))) return false;
        if(zipper && read<i32>(p[21])>0 &&
           (amount<read<i32>(p[13]) || !valve::canPay(power))) return false;
        if(amount) {
            if(!p[20] || read<word>(p[8])!=p[9] || read<word>(p[10])!=p[11] ||
               read<i32>(p[4])!=a.step || read<word>(p[16])!=p[17]) return false;
            int n=read<i32>(p[14]),head=read<i32>(p[18]),capacity=int(p[19]);
            if(n<1 || n>capacity || head<0 || head>=capacity) return false;
            const auto cells=reinterpret_cast<const word*>(p[20]);
            auto item=cells+head*3;
            int delay=read<i32>(p[7]);
            if(delay<=0) return false;
            auto due=[&](const word* row) {
                return static_cast<i32>(u32(a.step)-read<u32>(row[2]))>=delay;
            };
            if(due(item)) {
                if(!p[37] || !read<u32>(item[1]) || read<u32>(item[1])>0xffffffu ||
                   (n>1 && due(cells+3*(head+1==capacity?0:head+1)))) return false;
                int key=a.identify(read<word>(item[0]));
                if(!a.plain(key) || !reinterpret_cast<const u8*>(p[37])[key]) return false;
                int primary=int(p[30]),regular=int(p[31]);
                if(zipper) {
                    if(read<word>(p[24])!=p[25] || read<word>(p[26])!=p[27] ||
                       read<word>(p[33])!=p[34] || read<i32>(p[35])!=int(p[36])) return false;
                    if(amount<=read<i32>(p[22])) regular=0;
                    if(regular && read<u8>(p[23])) return false;
                    if(primary && (read<i32>(p[28])< -1 || read<i32>(p[28])>=primary)) return false;
                    if(regular && (read<i32>(p[29])< -1 || read<i32>(p[29])>=regular)) return false;
                }
                auto port=reinterpret_cast<const word*>(p[32]);
                if(!zipper || n!=1 || read<i32>(item[1])!=amount ||
                   !ship(a,h,index,p,primary,regular,key,amount,ticks)) {
                    for(int j=0;j<primary+regular;++j,port+=portWidth)
                        if(!held(a,port,key)) return false;
                    // A failed round-robin visits every selected port. Dequeue
                    // followed by EnqueueFirst restores a one-item FIFO exactly.
                    if(zipper && primary && read<i32>(p[28])<0) put<i32>(p[28],primary-1);
                    if(zipper && regular && read<i32>(p[29])<0) put<i32>(p[29],regular-1);
                    ++t.sealed;
                }
            }
        }
        if(ticks>0) {
            valve::Meter meter{};
            valve::pay(power,meter);
            put<i32>(p[6],ticks-1);
            ++t.translated;
        }
        if(amount) ++t.stable;
        else ++t.sleep;
        return true;
    }
};
}
