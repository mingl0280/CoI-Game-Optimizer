// Part of ShiftMotor.cpp only. Offsets are projected from a live pinned
// truck using ldflda. Never dereference a managed reference here. Managed
// queue ownership, current path, road, surface and fuel checks precede this
// invocation. Ground disruption and all observers run on the owner afterwards.
namespace {
enum TrOffset {
    tr_base, tr_on, tr_workers, tr_ticks, tr_streak, tr_stuck, tr_ship, tr_success,
    tr_fuel_warning, tr_path_warning, tr_same, tr_hash, tr_idle, tr_jam, tr_pf,
    tr_previous, tr_first, tr_tile, tr_driving, tr_state, tr_prior, tr_reverse,
    tr_approach, tr_skip, tr_raw, tr_tolerance, tr_sideways, tr_exit, tr_ignore,
    tr_angle, tr_born, tr_destroyed, tr_size
};
}
FM fm_transit_check(int elements,int trialSize,int packetSize,int intSize,int boolSize,int durationSize,int nullableSize) {
    return elements==tr_size&&trialSize==sizeof(Trial)&&packetSize==sizeof(Packet)&&
           intSize==4&&boolSize==1&&durationSize==4&&nullableSize==8?64020:0;
}
FM fm_transit_step(const Board *board,Trial *query,const int *d,int hash,const Packet *next,int pop) {
    ptr v=query->car.truck;
    query->need=-1;
    if(d[tr_base]||!load<u8>(v,d[tr_on])||!load<u8>(v,d[tr_workers])||
       !load<u8>(v,d[tr_born])||load<u8>(v,d[tr_destroyed])||
       load<int>(v,d[tr_ticks])||load<int>(v,d[tr_streak])||load<u8>(v,d[tr_stuck])||
       load<up>(v,d[tr_ship])||load<u8>(v,d[tr_success])||
       load<u32>(v,d[tr_fuel_warning])||load<u32>(v,d[tr_path_warning])||
       load<int>(v,d[tr_hash])==hash||load<int>(v,d[tr_pf])!=2||!load<u8>(v,d[tr_driving])||
       load<int>(v,d[tr_state])!=3||load<u8>(v,d[tr_reverse])||
       load<u8>(v,d[tr_approach])||load<u8>(v,d[tr_skip]))return 0;
    const int pick=fm_step(board,query);
    if(!pick||!query->apply)return pick;
    // No rejecting branch past the fm_step position write.
    put(v,d[tr_same],0);
    put(v,d[tr_hash],hash);
    put(v,d[tr_idle],0);
    put(v,d[tr_jam],0);
    put(v,d[tr_previous],2);
    put(v,d[tr_first],0);
    put(v,d[tr_tile],query->before);
    put(v,d[tr_prior],3);
    if(pop){
        put(v,d[tr_raw],query->packet->next);
        put(v,board->delta[17],next->goal);
        put(v,board->delta[20],next->terminal);
        put(v,board->delta[19],next->limit);
        put(v,d[tr_tolerance],query->tolerance);
        put(v,d[tr_sideways],u8(0));
        put(v,d[tr_exit],u8(0));
        put(v,d[tr_ignore],u8(0));
        put(v,d[tr_angle],u64(0));
    }
    return pick;
}
