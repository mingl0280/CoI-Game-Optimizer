// This is a continuation of tp_pump at a physical cursor, never a second
// sweep. It can see deliveries from earlier actors in this same Walk. The
// existing Atlas fence publishes object references before any observer.
namespace flux_atlas {
bool deliver_dock(Walk& a,int index) noexcept {
    using namespace flux_vault;
    auto& h=*static_cast<Header*>(a.vault);
    if((h.flags&(65536|Fused|Outputs))!=(65536|Fused|Outputs) ||
       !(a.flags&ToLine) || !h.outlets || index<0 || index>=h.size) return false;
    auto& w=*h.lease;
    auto& slot=w.rows[index];
    auto p=slot.data;
    auto out=h.outlets[index];
    if(!p || !out || slot.end!=valve::Marker || w.actual[index]!=w.owners[index] ||
       !p[flux_pass::Slots] ||
       !reinterpret_cast<const valve::Meter*>(p[flux_pass::Slots])->enabled) return false;
    // A physical input may already have queued a pending product on this
    // elevator. Elevator::run merges it with the real queue, or declines
    // without touching either one. ApplyLifts handles both cases exactly once.
    const int type=slot.type&7;
    if(type==3) {
        if(!Elevator{a,h,index,p,out}.run()) { ++h.tally.denied; return false; }
        ++w.lifts; ++h.tally.lifts;
    } else if(type==4) {
        if(!Offer{a,h}.storage(p,out)) { ++h.tally.denied; return false; }
        ++w.stores; ++h.tally.stores;
    } else return false;
    // The managed output path normally seeds a closed-port latch for
    // downstream equipment sharing this exact inlet. Verify the resulting
    // queue after delivery and keep only positive-mode, stable latches.
    // A sender that already woke the receiver must not reseal it.
    if(a.g.latched) {
        Proof gate;
        gate.prove(a,type,p,slot.end,h.tally);
        gate.undo();
    }
    // Suppression is a hint for starting short bursts. Clear it only
    // after a successful commit in this span.
    slot.type=type;
    return true;
}
}
