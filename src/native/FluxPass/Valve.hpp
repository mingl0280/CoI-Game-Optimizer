#pragma once
// Additional dock cases stop before any callback or live positive transfer.
// The full gate sweep and power check precede all writes. A failed check
// resumes on this row with every field and accounting counter untouched.
namespace valve {
using namespace flux_pass;
constexpr int Marker=-0x6419, Extra=22, Stride=11;
struct Meter { int enabled,lifts,stores,power,loop,multi,ports,received; };
TP_INLINE bool canPay(const word* q) noexcept {
    return q[2] && read<word>(q[1])==q[2] &&
           read<i32>(q[3])>=read<i32>(q[4]) && read<i32>(q[4])>=0 &&
           !read<u8>(q[5]) && !read<u32>(q[6]) && !read<i32>(q[7]);
}
TP_INLINE void pay(const word* q,Meter& v) noexcept {
    const auto amount=read<u32>(q[4]);
    put(q[3],read<u32>(q[3])-amount);
    put(q[8],u8(1));
    put(q[9],read<u32>(q[9])+amount);
    put(q[10],u8(0));
    ++v.power;
}
inline bool liftExtended(const word* p,Meter& v) noexcept {
    const word* q=p+Slots;
    const int ticks=read<i32>(p[4]);
    if(ticks<=0 || read<u8>(p[0]) || !read<u8>(p[1]) || read<int>(p[2])!=3 ||
       read<word>(p[7])!=p[8] || read<word>(p[10])!=p[11] ||
       (p[12] && read<word>(p[12])!=p[13]) || !canPay(q)) return false;
    const int amount=read<i32>(p[3]);
    if(read<u32>(p[5]) && amount<read<i32>(p[6])) return false;
    if(amount>0) {
        if(!p[15] || !p[20] || read<word>(p[15])!=p[16] || read<i32>(p[17])!=1 ||
           read<word>(p[18])!=p[19] || !read<u8>(p[20]) || !gate(p+21)) return false;
        const auto rate=read<i32>(q[11]);
        if(p[12]) {
            if(!q[16] || !p[14]) return false;
            const auto mid=std::int64_t(read<i32>(q[16]))*rate/100000;
            if(mid>INT32_MAX || mid<INT32_MIN) return false;
            put(p[14],static_cast<u32>(mid)*read<u32>(q[17]));
            ++v.loop;
        }
        put(p[9],u8(0));
        put(q[12],rate); put(q[13],u8(1));
        put(q[14],i32(0)); put(q[15],u8(1));
    } else {
        if(p[14]) put(p[14],i32(0));
        put(p[9],u8(1));
    }
    pay(q,v); put(p[4],i32(ticks-1));
    ++v.lifts;
    return true;
}
inline bool storeExtended(const word* p,Meter& v) noexcept {
    const word* q=p+Slots;
    if(read<u8>(p[0]) || read<i32>(p[2])!=3 ||
       read<u8>(p[12]) || read<u8>(p[13]) || read<i32>(p[14]) ||
       read<u32>(p[15]) || read<u32>(p[16]) || read<u32>(p[17]) || read<u32>(p[18]) ||
       read<word>(p[19])!=p[21] || read<word>(p[20])!=p[22] ||
       read<i32>(p[23]) || read<i32>(p[24])) return false;
    const bool enabled=read<u8>(p[1])!=0;
    const auto incoming=read<i32>(p[3]);
    if(incoming<0) return false;
    const int ticks=incoming>0?int(q[11]):read<i32>(p[4]);
    const bool draw=enabled && ticks>0 && read<word>(p[5]);
    if(draw && !canPay(q)) return false;
    if(enabled) {
        if(read<word>(p[8])) return false;
        const word buffer=read<word>(p[9]);
        if(buffer && (!read<u8>(p[6]) || read<u8>(p[7]))) {
            if(buffer!=p[25] || !p[26] || read<i32>(p[39])>0 || read<word>(p[10])!=p[31]) return false;
            if(read<i32>(p[26])>0 && p[27]) {
                if(!q[12] || !q[13] || read<word>(p[29])!=q[13] || read<u8>(q[14])) return false;
                int cursor=read<i32>(p[11]),n=int(p[27]);
                if(cursor< -1 || cursor>=n || n<1 || n>8) return false;
                auto port=reinterpret_cast<const word*>(q[12]);
                for(int j=0;j<n;++j,port+=Stride) {
                    if(!gate(port) || !read<u8>(port[5]) || read<u8>(port[6]) ||
                       read<u16>(port[7])!=port[8] || read<word>(port[9])!=port[10]) return false;
                }
                // Every offer was rejected. The first sweep from -1 ends
                // on n-1. Every subsequent whole sweep ends where it began.
                put(p[11],cursor<0?n-1:cursor);
                put(p[28],read<u32>(p[28])+1u);
                if(n>1) ++v.multi;
                v.ports+=n;
            }
        }
    }
    if(incoming>0) { ++v.received; put(p[4],ticks); put(p[3],i32(0)); }
    if(draw) { pay(q,v); put(p[4],i32(ticks-1)); }
    ++v.stores;
    return true;
}
}
TP_EXPORT int tp_valve(int extra,int stride,int fields) noexcept {
    using namespace valve;
    return extra==Extra && stride==Stride && fields==sizeof(Meter)/sizeof(int)?Marker:0;
}
