// The table owns only pinned scalar locations. Keep all data-dependent
// address selection on the host thread and ahead of the current actor.
// Unlike Orbit this targets the CPU that will actually need write access.
void Book::touch(int id) const noexcept {
    if(id<0 || size_t(id)>=order.size()) return;
    const auto& r=base[order[id]];
    auto look=[](const void* p) {
        if(p) _mm_prefetch(static_cast<const char*>(p),_MM_HINT_T0);
    };
    auto p=r.base;
    const auto d=layout->d;
    look(&r); look(&store.plan[id]); look(&store.entries[id]);
    look(p); look(p+d[Enabled]); look(p+d[Recipe]); look(p+d[UntilMonth]);
    look(p+d[Assigned]); look(p+d[Haul]); look(p+d[Power]);
    look(r.broken); look(r.charge);
    if(auto cpu=store.entries[id].processor) look(cpu->port.charged);
    if(auto a=r.run; a && store.entries[id].ready) {
        look(a); look(a->paused); look(a->statesRef); look(a->elements);
        for(int j=0;j<a->count && j<8;++j) look(a->items[j].destination);
    }
    if(r.ports && r.length>0) { look(r.ports); look(r.ports[0].base); }
    ++meter->touches;
}

void Book::remember(const Row& r,int id,Transition& c,int value) noexcept {
    // This is after all private work, before any managed output. A send
    // can call back into the machine and change any of the predictions.
    // Never use a mismatch as permission to skip the original work.
    const auto d=layout->d;
    const bool work=(value&3)==3;
    auto& e=store.entries[id];
    auto p=r.base;
    c.state=get<i32>(p,d[State]);
    c.month=get<u32>(p,d[UntilMonth]);
    auto category=work?r.run->category:p+d[c.state==6?B:c.state==8?C:D];
    c.tally=get<u16>(category,0);
    c.deferred=(value&2048)!=0;
    if(c.deferred) { --c.month; ++c.tally; }
    c.powered=r.meter!=0;
    c.processor=get<word>(p,d[Computing])!=0;
    if(work && c.powered)
        c.electricity={get<u32>(r.charge,d[Cost]),e.charged,e.bucket};
    if(work && c.processor) {
        auto& cpu=*e.processor;
        c.compute={get<u32>(cpu.port.required,0),cpu.available,cpu.usage};
    }
}

int Book::commit(const Row& r,int id,Transition& c) noexcept {
    auto p=r.base;
    auto& e=store.entries[id];
    const auto d=layout->d;
    bool work=c.state==10;
    // Keep the fast loop free of chained callouts, including for empty
    // waiters. The next state is never applied when an identity changed.
    auto proc=get<word>(p,d[Computing]);
    if(get<i32>(p,d[State])!=c.state || get<u32>(p,d[UntilMonth])!=c.month+1 ||
       bool(get<word>(p,d[Recipe]))!=work || bool(proc)!=c.processor ||
       get<u8>(p,d[Destroyed]) || !get<u8>(p,d[Enabled]) ||
       !get<u8>(p,d[Workers]) || get<u8>(p,d[Requested]) || get<u8>(p,d[Boosted]) ||
       !get<i32>(p,d[Assigned]) || get<word>(p,d[Haul]) || get<u32>(p,d[Need]) ||
       get<u32>(p,d[Missing]) || get<i32>(p,d[Speed])!=layout->hundred ||
       !r.broken || get<word>(p,d[Maintenance])!=r.maintenance || *r.broken ||
       get<word>(p,d[Power])!=r.meter) return 0;
    auto cpu=c.processor?e.processor:nullptr;
    if(proc && (!cpu || proc!=cpu->port.token || !cpu->canTake())) return 0;
    u32 cost=0,charge=0;
    if(c.powered) {
        auto q=r.charge;
        cost=get<u32>(q,d[Cost]); charge=get<u32>(q,d[Charged]);
        if(i32(charge)<i32(cost) || get<u8>(q,d[Surplus]) ||
           get<u32>(q,d[NoPower]) || get<i32>(q,d[Ticks])) return 0;
    }
    auto a=r.run;
    auto& k=e.state;
    u8* category;
    i32 low=0,reserve=0;
    if(!work) {
        if(get<i32>(p,d[Waiting])!=c.state || !get<u8>(p,d[Cached]) || get<i32>(p,d[Recipes])<=0) return 0;
        category=p+d[c.state==6?B:c.state==8?C:D];
    } else {
        if(!a || !e.ready || r.reserved || store.active.size()>=store.entries.size() ||
           get<i32>(p,d[Done])!=k.done-1 || get<i32>(p,d[Duration])!=k.duration ||
           get<i32>(a->speed,0)!=k.speed || get<i32>(a->utilization,0)!=k.utilization ||
           get<word>(a->animRef,0)!=a->animator || get<word>(a->statesRef,0)!=a->states ||
           a->count!=k.count || i32(cost)<0) return 0;
        for(int j=0;j<k.count;++j) {
            const auto& f=a->items[j];
            const auto& ch=k.channel[j];
            if(a->elements[j]!=f.identity || f.kind!=ch.kind ||
               (f.kind!=1 && get<i32>(f.arg,0)!=ch.arg) ||
               (f.kind==2 && get<i32>(f.mult,0)!=ch.direction)) return 0;
        }
        low=get<i32>(a->lowPower,0); reserve=get<i32>(a->lowCompute,0);
        if(u32(low)>INT32_MAX-2u || u32(reserve)>INT32_MAX-2u) return 0;
        category=a->category;
    }
    if(u16(get<u16>(category,0)+1)!=c.tally) return 0;

    // At this point the transition owns the row. The only permissible
    // continuation is a send at the same roster position, after payment.
    count(Checks);
    if(cpu) count(CpuReady);
    int hits=get<u8>(p,d[Empty])?0:flush(*layout,r);
    if(work) {
        ++meter->working;
        count(Work); count(Running); count(Reused);
        e.ready=false;
        set(p,d[Done],k.done);
        for(int j=0;j<k.count;++j) set(a->items[j].destination,0,k.values[j]);
        set(a->paused,0,u8(0)); set(a->util,0,k.velocity); set(a->hasUtil,0,u8(1));
        set(a->progress,0,k.progress); set(a->hasProgress,0,u8(1));
        if(c.powered) {
            auto& b=c.electricity;
            auto before=get<u32>(a->bucket,0);
            if(charge!=e.charged || before!=e.bucket) count(Forced);
            if(b.settle(charge,cost,before)) ++meter->powerFix;
            ++meter->power;
            set(r.charge,d[Charged],e.charged=b.balance);
            set(a->bucket,0,e.bucket=b.bucket);
            set(a->consumed,0,u8(1));
            count(ChargedRows);
        }
        if(get<i32>(a->refillPower,0)>0 && low<a->maxPower) set(a->lowPower,0,i32(low+2));
        if(cpu) {
            auto& b=c.compute;
            auto& port=cpu->port;
            u32 supply=get<u32>(port.charged,0),total=get<u32>(port.bucket,0);
            if(supply!=cpu->available || total!=cpu->usage) count(CpuReset);
            if(b.settle(supply,get<u32>(port.required,0),total)) ++meter->cpuFix;
            ++meter->cpu;
            count(CpuActive); count(CpuWork);
            set(port.charged,0,cpu->available=b.balance);
            set(port.bucket,0,cpu->usage=b.bucket);
            set(port.consumed,0,u8(1));
        }
        if(get<i32>(a->refillCompute,0)>0 && reserve<a->maxCompute) set(a->lowCompute,0,i32(reserve+2));
        store.active.push_back(id);
    } else {
        ++meter->waiting; count(Idle);
    }
    hits=output(r,hits,work);
    c.deferred=hits<0;
    if(c.deferred) {
        ++meter->deferred;
        count(Deferred);
        return 2048|(work?3:1);
    }
    e.stateCode=c.state;
    set(category,0,e.tally=c.tally);
    set(p,d[UntilMonth],e.month=c.month);
    return (work?3:1)|(hits<<2)|((c.powered && work)?1024:0);
}

int Book::dispatch(const Row& r,int id) noexcept {
    if(mode&64) touch(id+12);
    if(!(mode&32)) return execute(r,id);
    auto& c=store.plan[id];
    int value=0;
    if(c.ready) {
        ++meter->checked;
        c.ready=false;
        value=commit(r,id,c);
        if(!value) ++meter->declined;
    }
    if(!value) {
        value=execute(r,id);
        if(!value) return 0;
        remember(r,id,c,value);
    }
    if(store.issue.size()<store.entries.size()) store.issue.push_back(id);
    return value;
}
