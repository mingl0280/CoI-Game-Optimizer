// b640. Plan corner visits in their exact replay order. Only a consecutive
// prefix of no-op tiles can be elided. A changing tile that has no opaque
// predicate is replayed via Claims.Apply. All state mutations remain there.
#include <cstdint>
namespace fold {
using u16=std::uint16_t;
using u32=std::uint32_t;
using u64=std::uint64_t;
struct Tile { u16 x,y; int index; };
struct Row {
    int key,x,y,rule,a,b,c,d;
    u32 mine,dump,done,ocean;
};
struct Visit { int lane,slot; };
struct Yield { int count,slots,skip,apply,stop; };
static_assert(sizeof(Row)==48 && sizeof(Visit)==8 && sizeof(Yield)==20);
inline bool full(u32 mask) noexcept {return mask==0x01ffffffu;}
}
extern "C" __declspec(dllexport) int __cdecl wave_area_fold(
    int op, const fold::Tile *source,int n,const fold::u64 *bits,int limit,int width,int* cache,
    fold::Row *rows,fold::Visit *order,const int *heights,const fold::u16 *flags,int size,fold::Yield *output) noexcept {
    using namespace fold;
    if (!op) return !source && n==sizeof(Row) && limit==sizeof(Visit) && width==sizeof(Yield) && size==sizeof(Tile)?0x640d:0;
    if (!source || n<1 || n>(op==3?16384:512) || !bits || limit<1 || width<1 || width>16384 ||
        (!cache && op!=3) || !rows || !order || !heights || !flags || size<1 || !output)return 0;
    Yield &r=*output;
    if(op==1) {
        r={0,0,0,0,0};
        const auto add=[&](int lane,int x,int y) {
            const int key=x/4+(y/4)*width;
            if(key<0 || key>=limit || !(bits[key>>6]&(u64{1}<<(key&63))))return;
            // Negative X can alias the preceding row's rightmost key.
            // Such corners are opaque and stay in the stock replay.
            if(x<0 || y<0) {
                const int extra=r.slots++;
                Row &row=rows[extra];
                row.key=key;row.x=x;row.y=y;row.rule=0;
                order[r.count++]={lane,extra};
                return;
            }
            int &slot=cache[key];
            if(static_cast<unsigned>(slot)>=static_cast<unsigned>(r.slots) ||
               rows[slot].x!=x || rows[slot].y!=y) {
                slot=r.slots++;
                Row &row=rows[slot];
                row.key=key;row.x=x;row.y=y;row.rule=0;
            }
            order[r.count++]={lane,slot};
        };
        for(int i=0;i<n;++i) {
            const Tile t=source[i];
            if ((t.x>>2)>=width || t.index<0 || t.index>=size) return 0;
            int x=t.x&~3,y=t.y&~3;
            add(i*4,x,y);
            if(t.x==x) {
                add(i*4+1,x-4,y);
                if(t.y==y)add(i*4+2,x-4,y-4);
            }
            if(t.y==y)add(i*4+3,x,y-4);
        }
        return 1;
    }
    if((op!=2 && op!=3) || r.slots<0 || r.slots>n*4 || r.count<0 || r.count>n*4)return 0;
    r.stop=4*n;r.skip=r.apply=0;
    for(int i=0;i<r.count;++i) {
        Visit v=order[i];
        if(v.lane<0 || v.lane>=4*n || v.slot<0 || v.slot>=r.slots)return 0;
        Row &row=rows[v.slot];
        if(op==3 && row.rule==5)continue;
        const Tile t=source[v.lane>>2];
        if(t.index<0 || t.index>=size || row.rule<1 || row.rule>3) {r.stop=v.lane;break;}
        const int dx=t.x-row.x,dy=t.y-row.y;
        if(dx<0 || dy<0 || dx>4 || dy>4)return 0;
        const int left=4*row.a+(row.b-row.a)*dy,right=4*row.c+(row.d-row.c)*dy;
        const int h=heights[t.index],target=(4*left+(right-left)*dx)*64;
        if(((row.rule&1) && h<=target && dx!=4 && dy!=4) || ((row.rule&2) && h<target)) {
            r.stop=v.lane;
            break;
        }
        const bool complete=!(row.rule&1) || h<=target;
        const u32 bit=1u<<(dx+dy*5);
        const u32 first=complete?row.mine|bit:row.mine&~bit;
        const u32 last=complete?row.done|bit:row.done&~bit;
        const u32 sea=flags[t.index]&4?row.ocean|bit:row.ocean&~bit;
        if(first==row.mine && last==row.done && sea==row.ocean && (row.dump&bit)) {
            ++r.skip;continue;
        }
        if(full(first)!=full(row.mine) || full(last)!=full(row.done)) {
            r.stop=v.lane;
            break;
        }
        // A duplicate corner will see this exact intermediate state.
        row.mine=first;row.done=last;row.ocean=sea;row.dump|=bit;
        order[r.apply++]=v;
    }
    return 1;
}
