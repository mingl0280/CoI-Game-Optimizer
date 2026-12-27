// One entry per machine, indexed by the dense ID, not roster position.
// The solver has no access to the host in this pass. Its result describes
// a *conditional* transition. A failed condition always restarts the
// ordinary path before writing an animation, debit, port or counter.
struct Bill {
    u32 required{},balance{},bucket{};
    void predict() noexcept {
        // Grid normally restores exactly the requested amount. Bucket
        // resets and partial charges are reconciled independently at use.
        balance=0;
        bucket+=required;
    }
    bool settle(u32 supply,u32 cost,u32 total) noexcept {
        if(cost==required && supply==cost && bucket==total+cost) return false;
        required=cost; balance=supply-cost; bucket=total+cost;
        return true;
    }
};
struct Transition {
    Bill electricity,compute;
    u32 month{};
    i32 state{};
    u16 tally{};
    bool ready{},powered{},processor{},deferred{};
    void predict() noexcept {
        ready=month>1;
        if(!ready) return;
        --month;
        ++tally;
        if(state==10) {
            if(powered) electricity.predict();
            if(processor) compute.predict();
        }
    }
};
static_assert(sizeof(Transition)<=48);
struct StationStats {
    std::int64_t issued{},checked{},working{},waiting{},declined{},power{},powerFix{},cpu{},cpuFix{},
        deferred{},touches{},ship[5]{};
};
static_assert(sizeof(StationStats)==128);
