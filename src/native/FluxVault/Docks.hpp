// Plain-product receiving on a live storage or lift. A negative result
// returns control without writes. Dry validation is used by fan-out hubs.
namespace flux_vault {
FP_INLINE void linkLift(Header& h,word* cmd,int row) noexcept {
    if(cmd[27]) return;
    cmd[18]=0;
    if(h.last) const_cast<word*>(h.outlets[h.last-1])[18]=row+1;
    else h.first=row+1;
    h.last=row+1;
    cmd[27]=1;
    ++h.tally.dirty;
}
inline int intoLift(const Walk& a,Header& h,const word* p,int key,int amount,bool dry) noexcept {
    const auto dock=reinterpret_cast<const word*>(p[0]);
    const auto q=dock+flux_pass::Slots;
    auto info=reinterpret_cast<word*>(p[1]);
    if(!reinterpret_cast<const u8*>(p[3])[key] || amount>0xffffff || read<u8>(dock[0]) ||
       !read<u8>(dock[1]) || read<i32>(dock[2])!=3 || read<word>(dock[18])!=dock[19] ||
       read<i32>(info[14])!=a.step) return -1;
    auto pending=read<u32>(dock[5]);
    if(pending>0xffffff) return -1;
    if(pending || (read<u8>(q[10]) && !read<u8>(p[5]))) return 0;
    if(!dry) {
        info[25]=key+1;
        info[26]=amount;
        put(dock[5],amount);
        put(p[4],a.step);
        put(dock[4],static_cast<int>(info[2]));
        linkLift(h,info,static_cast<int>(p[2]));
        h.tally.taken+=amount;
    }
    return amount;
}
inline int intoStorage(const Walk& a,Header& h,const word* p,int key,int amount,bool dry) noexcept {
    const auto dock=reinterpret_cast<const word*>(p[0]);
    const auto stock=p+16;
    if(static_cast<int>(stock[17])!=key || !liveStock(a,stock,key) ||
       read<word>(dock[9])!=dock[25] || read<word>(p[6])!=p[8] ||
       read<word>(p[11])!=p[12] || read<i32>(p[13])!=a.step || read<u8>(dock[0]) ||
       !read<u8>(dock[1]) || read<i32>(dock[2])!=3 || read<u8>(p[15])) return -1;
    const int qty=read<int>(stock[0]),capacity=read<int>(p[14]);
    if(qty<0 || capacity<0) return -1;
    if(qty>=capacity || (read<u8>(dock[6]) && !read<u8>(dock[7]))) return 0;
    const int maximum=read<int>(p[9]),duration=read<int>(p[10]),limit=read<int>(p[5]);
    int used=read<int>(p[1]);
    if(maximum<0 || duration<0 || used<0 || limit<0 || limit>100000) return -1;
    const bool reset=read<int>(p[2])<=a.step && used>0;
    if(reset) used=0;
    const int high=limit>=99900?capacity:static_cast<int>((i64(capacity)*limit+50000)/100000);
    const int moved=(std::max)(0,(std::min)(amount,(std::min)(high-qty,maximum-used)));
    if(dry) return moved;
    if(reset) {
        put(p[1],0); put(p[2],static_cast<u32>(a.step)+static_cast<u32>(duration));
    }
    if(moved) {
        put(p[1],used+moved);
        put(p[3],a.step);
        put(p[4],static_cast<u16>(key));
        put(stock[0],qty+moved);
        const auto reported=read<std::uint64_t>(stock[5])+moved;
        if(reported<=INT64_MAX) put(stock[5],reported);
        put(dock[3],read<u32>(dock[3])+static_cast<u32>(moved));
        h.tally.received+=moved;
    }
    return moved;
}
}
