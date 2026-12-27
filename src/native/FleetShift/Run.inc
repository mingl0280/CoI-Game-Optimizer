// Resident fleet handoff. Only the owner calls fm_run_step. The arrays
// were frozen by CurrentFleet's publication marker before admission. No
// pointer here is a managed object reference. The borrowed path is valid
// only for this call, even when the controller crosses a tile boundary.
namespace {
struct RunStream {
    const Tune* models;
    Packet* packets;
    const Finish* poses;
    const u8* actions;
    const int* delta;
    int count,stride,ready,terminal,pop,foot,single,goal,limit,probe;
};
struct RunStep {
    Card car;
    const Tile* path;
    int count,index,cargo,checkPath,tolerance,audit;
    int need,hash;
};
inline u32 run_mix(u32 x,u32 y){
    u32 z=(x*33u)^y;
    z=(z^(z>>16))*0x85ebca6bu;
    z=(z^(z>>13))*0xc2b2ae35u;
    return z^(z>>16);
}
}
FM fm_run_check(int stream,int step,int tile,int pose,int tune,int packet,int elements) {
    return stream==sizeof(RunStream)&&step==sizeof(RunStep)&&tile==sizeof(Tile)&&
        pose==sizeof(Finish)&&tune==sizeof(Tune)&&packet==sizeof(Packet)&&elements==tr_size?64026:0;
}
FM fm_run_step(const RunStream* const rows,const Board* map,RunStep* s){
    s->need=-1;
    const int id=s->index;
    if(static_cast<unsigned>(id)>=static_cast<unsigned>(rows->count)||s->count<0||(!s->path&&s->count))return 0;
    const u8* a=rows->actions+id*rows->stride;
    if(!a[rows->ready])return 0;
    const auto d=rows->delta;
    auto& p=rows->packets[id];
    const auto v=s->car.truck;
    Trial x{};
    x.car=s->car;x.packet=&p;x.tune=&rows->models[id];x.rows=&rows->poses[id*2];
    x.before={p.at.x>>10,p.at.y>>10};
    const int pop=a[rows->pop]!=0;
    const int left=s->count-pop;
    if(left<0||(pop&&(s->count!=p.remaining||!(s->path[left]==p.next))))return 0;
    if((!(load<Tile>(v,d[tr_tile])==x.before)) != (s->checkPath!=0))return 0;
    if(s->checkPath&&left){
        x.start=pop?p.next:load<Tile>(v,d[tr_raw]);
        x.targets=left;
        x.a=s->path[left-1];
        if(left>=2)x.b=s->path[left-2];
        if(left>=3)x.c=s->path[left-3];
    }
    x.mask=load<Mask>(v,rows->foot);x.single=load<Mask>(v,rows->single).lo;
    x.check=pop||!load<u8>(v,d[tr_ignore]);
    x.tolerance=pop?s->tolerance:load<int>(v,d[tr_tolerance]);
    std::memcpy(&x.probe,a+rows->probe,sizeof(Tile));
    x.apply=s->audit?0:1;
    // The steering solver already owns these outputs. No packet is
    // materialized for the unselected side of a collision decision.
    Packet next{};
    if(pop){
        std::memcpy(&next.goal,a+rows->goal,sizeof(Tile));
        std::memcpy(&next.limit,a+rows->limit,sizeof(int));
        next.terminal=a[rows->terminal];
    }
    const auto h=run_mix(run_mix((u32(p.at.x)*577u)^u32(p.at.y),p.angle),s->cargo);
    std::memcpy(&s->hash,&h,sizeof(h));
    int pick=fm_transit_step(map,&x,d,s->hash,&next,pop);
    s->need=x.need;
    if(!pick||!x.apply)return pick;
    const auto& chosen=x.rows[pick-1];
    p.at=chosen.at;p.speed=chosen.speed;p.wheel=chosen.wheel;p.angle=chosen.angle;
    p.remaining=left;
    if(left>0)p.next=s->path[left-1];
    if(pop){p.goal=next.goal;p.limit=next.limit;p.terminal=next.terminal;}
    return pick;
}
