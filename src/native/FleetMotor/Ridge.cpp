#include <cstdint>
#include <limits>

// A footprint is a single read-only query. Commands are emitted in the
// exact order of the game's ring walk. No mapped address survives a call.
namespace {
using u8=std::uint8_t;
using i8=std::int8_t;
using u32=std::uint32_t;
struct Cell { int count; u32 top,below,third,fourth,spill; };
enum Action : u8 { Stock, Inert, GrowTop, GrowSecond, Insert, DryBelow };
struct Command {
    u32 top,below,after,afterBelow;
    int count,offset;
    Action action;
    u8 radius;
    i8 x,y;
};
struct Walker {
    const Cell* origin;
    const u8* map;
    const int* rate;
    const int* ring;
    int width,size,depth,all;
    Command* dst;
    int count=0;
    Action plan(const Cell& cell,Command& q,int radius)const {
        if(cell.count<=0)return Stock;
        auto a=cell.top,h=a>>8;
        int id=int(a&255);
        if(id>=size)return Stock;
        q.top=a;
        auto converted=map[id];
        if((converted==id&&h>=static_cast<unsigned>(depth))||rate[id]==0)return Inert;
        // Percent.Apply(Fix32) rounds halfway away from zero. Overflow
        // is diagnostic in Mafi. Hand it back without suppressing that.
        auto raw=static_cast<std::int64_t>(rate[id])*ring[radius];
        auto n=(raw+(raw>=0?50000:-50000))/100000;
        if(n<std::numeric_limits<int>::min()||n>std::numeric_limits<int>::max())return Stock;
        if(n<=0)return Inert;
        if(n>=0xffffff||!h)return Stock;
        u32 qty=static_cast<u32>(n),step=qty<<8;
        q.count=cell.count;q.below=cell.below;
        auto b=cell.below,second=b>>8;
        int under=int(b&255);
        if(converted!=id) {
            if(h<=qty||!converted)return Stock;
            if(under==converted&&h<=static_cast<unsigned>(depth)){
                if(cell.count<2||qty+second>0xffffff)return Stock;
                q.after=a-step;q.afterBelow=b+step;return GrowSecond;
            }
            if(cell.count>3)return Stock;
            q.after=step|converted;q.afterBelow=a-step;return Insert;
        }
        if(cell.count<2||under>=size)return Stock;
        auto next=map[under];
        if(next==under)return h+second>=static_cast<unsigned>(depth)?DryBelow:Stock;
        if(next==id&&second>qty&&h+qty<=0xffffff){
            q.after=a+step;q.afterBelow=b-step;return GrowTop;
        }
        return Stock;
    }
    void visit(int x,int y,int radius) {
        auto& q=dst[count];
        auto offset=x+y*width;
        auto code=plan(origin[offset],q,radius);
        if(!all&&(code==Inert||code==DryBelow))return;
        q.action=code;q.offset=offset;q.radius=static_cast<u8>(radius);
        q.x=static_cast<i8>(x);q.y=static_cast<i8>(y);++count;
    }
};
}

extern "C" __declspec(dllexport) int __cdecl fm_ridge_check(int cell,int command) {
    return cell==sizeof(Cell)&&command==sizeof(Command)?64003:0;
}
extern "C" __declspec(dllexport) int __cdecl fm_ridge(const Cell* origin,int width,int radius,
    const u8* map,const int* rate,int size,int depth,const int* ring,Command* dst,int all)
{
    if((radius!=1&&radius!=2)||size<1||depth<1||width<=2*radius||width>65535)return -1;
    Walker w{origin,map,rate,ring,width,size,depth,all,dst};
    w.visit(0,0,0);
    for(int k=1;k<=radius;++k)
        for(int i=-k;i<k;++i){
            w.visit(i,k,k);w.visit(k,-i,k);w.visit(-i,-k,k);w.visit(-k,i,k);
        }
    return w.count;
}
