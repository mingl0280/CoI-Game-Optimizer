// Only plain products and b640 regular Zipper/Sorter endpoints.
// Reference publication is ordered by physical source cursor. The host
// drains this list before the next managed row, including either device's
// own SimUpdate. A full ordinary slot cannot stack another plain product.
namespace flux_vault {
struct Network {
    // Column 7 is the existing dispatch tag. Each entry is allocated
    // once per edge in the pinned host table. Slots 14,15 and 17 form
    // the pending write journal. Entries never outlive their lease.
    static int receive(const Walk& a,Header& h,const word* p,int tag,int key,int offer,bool probe) noexcept {
        if(!p[6] || !reinterpret_cast<const u8*>(p[6])[key] || read<u8>(p[1])) return -1;
        if(tag==-5 || tag==-6) {
            if(!read<u8>(p[0])) return -1;
            if(tag==-6) {
                if(read<i32>(p[2])<read<i32>(p[3])) return -1;
            } else {
                if(read<word>(p[8])!=p[9] || read<word>(p[12])!=a.b.proto[key].expected ||
                   read<u8>(p[13]) || read<i32>(p[11])<0 || read<i32>(p[10])<read<i32>(p[11])) return -1;
            }
            if(!probe) ++h.tally.netClosed;
            return 0;
        }
        if(!read<u8>(p[0]) || (read<u8>(p[2]) && !read<u8>(p[3]))) {
            if(!probe) ++h.tally.netClosed;
            return 0;
        }
        if(read<i32>(p[4])!=a.step || read<word>(p[8])!=p[9]) return -1;
        const i32 count=read<i32>(p[5]);
        if(count<0 || offer<=0 || offer>0xffffff || count>INT32_MAX-offer) return -1;
        if(tag==-3) {
            if(read<word>(p[10])!=p[11]) return -1;
            if(p[14] || read<u32>(p[12])) {
                if(!probe) ++h.tally.netClosed;
                return 0;
            }
            // A hub may ask in advance for several distinct offers. The
            // maximum number of simultaneous inlet slots bounds the sum.
            if((probe && count>INT32_MAX-0xffffff*16) || a.cap>0xffffff) return -1;
        } else {
            if(read<i32>(p[10])<=count) {
                if(!probe) ++h.tally.netClosed;
                return 0;
            }
            // An open sorter accepts here only from a physical belt,
            // never during speculative junction preflight. Multiple
            // nonempty input edges retain physical append order.
            if(probe || p[14] || !p[13]) return -1;
        }
        if(probe) return offer;
        auto command=const_cast<word*>(p);
        command[14]=key+1;
        command[15]=offer;
        command[17]=0;
        if(h.netTail) const_cast<word*>(h.inlets[h.netTail-1])[17]=p[16];
        else h.netHead=static_cast<int>(p[16]);
        h.netTail=static_cast<int>(p[16]);
        put(p[5],count+offer);
        if(tag==-3) {
            put(p[13],a.step);
            h.tally.netZipped+=offer;
        } else {
            put(p[11],static_cast<i32>(p[12]));
            h.tally.netSorted+=offer;
        }
        ++h.tally.netCommands;
        return offer;
    }
};
}
