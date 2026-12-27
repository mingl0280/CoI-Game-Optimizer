#ifndef CSL_RANGE
#error Enable CSL_RANGE to build the range solver.
#endif
#ifdef CSL_STORAGE_PLAN
#include "../FluxStorage/StorageLive.cpp"
#else
#include "../FluxDevices/DeviceLive.cpp"
#endif
#include <cstddef>

static_assert(sizeof(live::Ticket)==12 && offsetof(live::Ticket,mode)==4);
static_assert(sizeof(int)==4 && sizeof(void*)==8);

// Read-only scalar views, valid only while this context is retained. Ticket
// allocation ends in Engine's constructor. Invalidation changes only fields.
API const live::Ticket* fr_range_view(Context* ctx,int n,const volatile int** refusals,int* stride) noexcept {
    if(!ctx || !refusals || !stride || n<=0 || int(ctx->tickets.size())!=n) return nullptr;
    *refusals=ctx->refused;
    *stride=ctx->stride;
    return ctx->tickets.data();
}

// The only numerical field exposed for writes is a belt's origin. A
// negative mode is a revocable countdown proved below. There are no
// managed references in either array, and neither can be reallocated.
API int* fr_origin_view(Context* ctx,int n,int* stride) noexcept {
    if(!ctx || !stride || n<=0 || int(ctx->data.state.size())!=n || ctx->tick>=0) return nullptr;
    static_assert(sizeof(State)%sizeof(int)==0);
    *stride=sizeof(State)/sizeof(int);
    return &ctx->data.state[0].origin;
}

namespace flux_ranges {
constexpr int span=0x40000000, length=1023;
// If a packet is still short of its exit, motion cannot depend on any
// other entity. Stop the proof *before* normalization, end contact or
// opening a closed tail. Receipt, append and merge all call wake(i).
static int glide(Context& e,int i) {
    const auto& r=e.rows[i];
    if(r.hub || !r.on) return 0;
    const auto f=e.flags[i];
    if((f&(live::Clearing|live::TooLong)) || ((f&live::Power) && !(f&live::AlwaysRuns))) return 0;
    auto& s=e.data.state[i];
    if(!s.size || s.origin>=32766) return 0;
    const auto& head=e.belt(r,s,0);
    int room=r.end-(head.pos+s.origin);
    if(room<=0) return 0;
    int kind=(f&live::Power)?6:5;
    ++s.origin;
    ++e.operations.moved;
    e.wake(i);
    int next=min(room-1,32766-s.origin);
    if(next>0) {
        const auto& tail=e.belt(r,s,s.size-1);
        int gate=r.spacing-(tail.pos+s.origin);
        if(gate>0 && tail.amount>=r.limit) next=min(next,gate-1);
        if(next>0) e.tickets[i].mode=-((next<<3)|kind);
    }
    return kind;
}
static int step(Context& e,int from,int end,int until,unsigned char* labels,int flags) {
    if(e.failed || e.advancing || until<e.position || e.cursor>from || from>end || end>int(e.rows.size()) ||
       !labels || int(e.tickets.size())!=int(e.rows.size()) ||
       (end>0 && e.tickets[end-1].order>=until) || (end<int(e.rows.size()) && e.tickets[end].order<until))
        throw runtime_error("Inconsistent range");
    // Earlier sleeping intervals have already committed to the game; do
    // not replay them if a later receiver has since opened their outputs.
    e.cursor=from;
    e.advancing=true;
    const bool compress=flags&1,motion=flags&2;
    int first=-1;
    auto emit=[&](int past) {
        if(first>=0) {
            e.word(-(span|((past-first)<<20)|first));
            first=-1;
        }
    };
    for(;e.cursor<end;++e.cursor) {
        int i=e.cursor;
        if(first>=0 && i-first>=length) emit(i);
        auto& m=e.tickets[i].mode;
        if(m<0) {
            if(!motion) throw runtime_error("Unexpected glide");
            if(first<0) first=i;
            labels[i]=static_cast<unsigned char>((-m)&7);
            m=m>-16?0:m+8;
            ++e.data.state[i].origin;
            ++e.operations.moved;
            continue;
        }
        if(m>=8 && e.refused[i*e.stride]!=(m>>3)) m=live::Active;
        if(m==live::Active) m=e.classify(i);
        if(m==live::IdleHub) continue;
        if(m!=live::Active) {
            int action=m&7;
            if(compress && (action==live::Rest || action==live::Tolerant)) {
                if(first<0) first=i;
                // A later row can wake this one before the journal reaches
                // the host. Retain its mode at the original cursor.
                labels[i]=static_cast<unsigned char>((labels[i]&16)|action);
                continue;
            }
            emit(i);
            labels[i]=0;
            e.word(-((i<<3)|action));
            continue;
        }
        if(motion) {
            int action=glide(e,i);
            if(action) {
                if(first<0) first=i;
                labels[i]=static_cast<unsigned char>(action);
                continue;
            }
        }
        emit(i);
        labels[i]=0;
        if(e.rows[i].hub) e.runHub(i);
        else e.runBelt(i);
    }
    emit(end);
    e.advancing=false;
    e.position=until;
    int count=e.used;
    e.used=0;
    return count;
}
}
API int fr_range_advance(Context* ctx,int from,int end,int until,unsigned char* tags,int compress) noexcept {
    if(!ctx || ctx->failed || ctx->advancing) return -1;
    try {
        if(ctx->inbox) ctx->sync();
        if(ctx->inbox) ctx->inbox[1]=1;
        int result=flux_ranges::step(*ctx,from,end,until,tags,compress);
        if(ctx->inbox) ctx->inbox[1]=0;
        return result;
    }
    catch(const std::exception& ex) { detail=ex.what(); }
    catch(...) { detail="Range failure"; }
    if(ctx->inbox) ctx->inbox[1]=0;
    ctx->failed=true;
    return -1;
}
