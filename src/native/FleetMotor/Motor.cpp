#include <cstdint>
#include <cstring>
#include <algorithm>
#include <limits>

// This library never walks a captured managed object reference. A binding
// contains the projected address of the first field of a pinned object.
// Reference words in the map are used exclusively as equality keys.
namespace {
using u8=std::uint8_t;
using u32=std::uint32_t;
using u64=std::uint64_t;
using up=std::uintptr_t;
using ptr=u8*;
struct Tile { int x,y; bool operator==(Tile o) const {return x==o.x&&y==o.y;} };
struct Mask { u64 hi,lo; };
struct Packet { Tile at,goal,next; int remaining,angle,speed,wheel,limit; u8 terminal; };
struct Tune { int axles,rear,half,max,accel,brake,safety,steer,step,turn,top,cap,angle,frac,clear; };
struct Finish { Tile at,before; int angle,speed,wheel,gap; u8 valid,crossed; u8 tail[6]; };
struct Binding { up id; ptr fields; };
struct Card { ptr truck,motor,steering,model; };
struct Board {
    const up *data;
    const Mask *words;
    const Binding *pins;
    const std::int8_t *lines;
    up grid;
    int size,cols;
    Tile min,max;
    int delta[48];
};
struct Trial {
    Card car;
    const Tune *tune;
    const Packet *packet;
    const Finish *rows;
    Tile start,a,b,c,before,probe;
    Mask mask;
    u64 single;
    int targets,check,tolerance,apply,need;
};
struct Layer { int count; u32 raw; int tail[4]; };
template<class T> T load(ptr base,int delta) {
    T x;
    std::memcpy(&x,base+delta,sizeof(x));
    return x;
}
template<class T> void put(ptr base,int delta,T x) {
    std::memcpy(base+delta,&x,sizeof(T));
}
struct Checks {
    const Board &g;
    Trial &q;
    int last=-1,checked=0;
    bool bounded(Tile p) const {
        return p.x>=g.min.x&&p.y>=g.min.y&&p.x<g.max.x&&p.y<g.max.y;
    }
    int at(Tile p) const {return (p.y>>3)*g.cols+(p.x>>3);}
    ptr get(int id) {
        if(static_cast<unsigned>(id)>=static_cast<unsigned>(g.size))return nullptr;
        const up actual=g.data[id];
        const Binding &pin=g.pins[id];
        if(actual!=0&&pin.id!=actual){q.need=id;return nullptr;}
        return actual?pin.fields:nullptr;
    }
    bool clean(ptr p) const {
        const auto d=g.delta;
        return !(load<u64>(p,d[0])|load<u64>(p,d[1])|load<u64>(p,d[2])) && !load<u8>(p,d[3]);
    }
    bool neighbor(ptr p,int id,int n) {
        ptr node=get(id);
        return node&&load<up>(p,g.delta[n])==g.pins[id].id&&clean(node);
    }
    bool enter(int id,int need) {
        const auto d=g.delta;
        ptr p=get(id);
        if(!p)return false;
        if(last!=id){
            if(!load<u8>(p,d[4])||!load<u8>(p,d[5])||!load<u8>(p,d[6])||
                !clean(p)||load<int>(p,d[7])!=id)return false;
            last=id;checked=0;
        }
        if((need&1)&&!neighbor(p,id+1,8))return false;
        if((need&2)&&!neighbor(p,id+g.cols,9))return false;
        if(need==3&&!neighbor(p,id+g.cols+1,10))return false;
        checked|=1<<need;
        return true;
    }
    bool visit(Tile p,int width) {
        const int x=p.x&7,y=p.y&7,id=at(p);
        const int need=(x+width>8?1:0)|(y+width>8?2:0);
        if((id!=last||(need&&!(checked&(1<<need))))&&!enter(id,need))return false;
        auto rows=g.words+12*id+y;
        u64 lo=rows->lo,hi=rows->hi;
        for(int i=1;i<width;++i){lo|=rows[i].lo;hi|=rows[i].hi;}
        const int shift=x*10;
        u64 l=q.mask.lo,h=q.mask.hi&0x00ffffffffffffffULL;
        if(shift>=64){h=l<<(shift-64);l=0;}
        else if(shift){h=(h<<shift)|(l>>(64-shift));l<<=shift;}
        return ((lo&l)|(hi&h))==0;
    }
    bool path(int width) {
        if(!bounded(q.start)||!bounded(q.a))return false;
        int x=q.a.x-q.start.x,y=q.a.y-q.start.y;
        if(x<-32||x>32||y<-32||y>32)return false;
        int n=std::max(std::abs(x),std::abs(y))+1;
        auto offsets=g.lines+66*((y+32)*65+(x+32));
        for(int i=0;i<n;++i)
            if(!visit({q.start.x+offsets[i*2],q.start.y+offsets[i*2+1]},width))return false;
        return (q.targets<2||(bounded(q.b)&&visit(q.b,width))) &&
               (q.targets<3||(bounded(q.c)&&visit(q.c,width)));
    }
    bool obstacle(int &pick) {
        if(!bounded(q.probe))return false;
        int id=at(q.probe);
        ptr p=get(id);
        auto d=g.delta;
        if(!p||!clean(p)||!load<u8>(p,d[4])||load<int>(p,d[7])!=id||load<up>(p,d[11])!=g.grid)return false;
        int x=int((u32(q.probe.x)-load<std::uint16_t>(p,d[12]))&7);
        int y=int((u32(q.probe.y)-load<std::uint16_t>(p,d[13]))&7);
        const Mask bits=g.words[id*12+y];
        u64 raw=x<6?bits.lo>>(x*10):x==6?(bits.lo>>60)|(bits.hi<<4):bits.hi>>6;
        pick=(raw&q.single&1023U)!=0;
        return true;
    }
    bool matches() const {
        ptr v=q.car.truck,a=q.car.motor,b=q.car.steering,m=q.car.model;
        const int* d=g.delta;
        const auto &p=*q.packet;
        const auto &t=*q.tune;
        return load<Tile>(v,d[16])==p.at&&load<Tile>(v,d[17])==p.goal&&load<int>(v,d[18])==p.angle&&
            load<int>(v,d[19])==p.limit&&load<u8>(v,d[20])==p.terminal&&
            load<int>(a,d[24])==p.speed&&load<int>(b,d[24])==p.wheel&&
            load<int>(a,d[25])==t.max&&load<int>(a,d[26])>=0&&load<int>(a,d[27])==t.brake&&
            load<int>(a,d[28])==t.accel&&load<int>(a,d[29])==t.safety&&
            load<int>(b,d[25])==t.steer&&load<int>(b,d[26])==t.steer&&
            load<int>(b,d[27])==t.step&&load<int>(b,d[28])==t.step&&
            !load<u8>(m,d[32])&&load<int>(m,d[33])==t.angle&&load<int>(m,d[34])==t.step&&
            load<int>(m,d[35])==t.top&&load<int>(m,d[36])==t.brake&&load<int>(m,d[37])==t.safety&&
            load<int>(m,d[38])==t.rear&&u32(load<int>(m,d[39]))+u32(t.rear)==u32(t.axles)&&
            load<int>(m,d[40])==t.frac;
    }
    void commit(const Finish &r) const {
        ptr v=q.car.truck,a=q.car.motor,b=q.car.steering;
        const auto d=g.delta;
        put(a,d[30],q.packet->speed);put(b,d[30],q.packet->wheel);
        put(a,d[24],r.speed);put(b,d[24],r.wheel);
        put(v,d[21],load<u64>(v,d[21])+(u64(r.speed)<<10));
        put(v,d[18],r.angle);put(v,d[16],r.at);put(v,d[22],u8(0));
        if(r.crossed){
            put(v,d[42],load<Tile>(v,d[41]));
            put(v,d[41],r.before);
        }
    }
};
}
#define FM extern "C" __declspec(dllexport) int __cdecl
FM fm_check(int map,int car,int control,int trial,int tune,int packet,int row,int tile) {
    return sizeof(void*)==8&&map==sizeof(Board)&&car==sizeof(Card)&&control==sizeof(Binding)&&trial==sizeof(Trial)&&
        tune==sizeof(Tune)&&packet==sizeof(Packet)&&row==sizeof(Finish)&&tile==sizeof(Layer)?64011:0;
}
FM fm_step(const Board *map,Trial *trial) {
    auto &q=*trial;
    Checks c{*map,q};
    q.need=-1;
    int width=int(q.mask.hi>>56),pick=0;
    if(width<1||width>5||!c.matches())return 0;
    if(q.targets&& !c.path(width))return 0;
    if(q.check&&!c.obstacle(pick))return 0;
    const auto &r=q.rows[pick];
    if(!r.valid||r.gap<=q.tolerance||!(r.before==q.before))return 0;
    if(r.crossed){
        Tile p{q.before.x-width/2,q.before.y-width/2};
        if(!c.bounded(p)||!c.visit(p,width))return 0;
    }
    if(q.apply)c.commit(r);
    return 1+pick;
}
FM fm_stamp(const Layer* origin,int width,int radius,const u8* product,const int* factors,int size,int depth) {
    if((radius!=1&&radius!=2)||size<=0||depth<1)return 0;
    for(int j=-radius;j<=radius;++j){
        auto row=origin+j*width;
        for(int i=-radius;i<=radius;++i){
            u32 raw=row[i].raw;
            int id=int(raw&255);
            if(id>=size)return 0;
            if(product[id]==id&&int(raw>>8)>=depth&&row[i].count>0)continue;
            if(factors[id]!=0)return 0;
        }
    }
    return 1;
}
