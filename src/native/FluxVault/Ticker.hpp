// Included from the single-TU Pinned pump. The active table is set on
// the sim thread and held only inside the observation lock. The ordinary
// pump, helper hints and legacy plane worker do not access it.
struct Ticker {
    static constexpr int Enabled=262144;
    static constexpr u32 Due=~u32(0);
    std::mutex mutex;
    const Image* graph=nullptr;
    u32* ledger=nullptr;
    std::int64_t posts=0;
#if defined(CSL_SLEEP)
    static constexpr int Ahead=524288;
    flux_sleep::Engine sleep;
    flux_sleep::Ahead hints;
    int dimension=0;
    u32 prior=0;
#endif
};
static Ticker ticker;
