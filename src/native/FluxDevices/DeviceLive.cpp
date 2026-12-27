// Extend the frozen T/Z library without altering its entry points.
// Device -> T/Z transfers happen on managed queues at their real cursor.
// Their numerical mirror drains the accepted-only journal before *any*
// subsequent T/Z work. Intermediate managed devices see the new queues.
#define fr_create fr_core_create
#define fr_free fr_core_free
#define fr_advance fr_core_advance
#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable:4324) // Engine deliberately aligns the shared counter block.
#endif
#include "../FluxResident/Live.cpp"
#ifdef _MSC_VER
#pragma warning(pop)
#endif
#undef fr_create
#undef fr_free
#undef fr_advance

namespace devices {
constexpr int header=8, fields=5;
struct Context final : Engine {
    using Engine::Engine;
    int* inbox=nullptr;
    int records=0;
    int* stops=nullptr;
    vector<int> watch;
    int reply(int from,Link dst,const Packet& p,int step) override {
        // A real mixed transfer checks the early gate exactly once.
        if(first && stops && dst.endpoint>=0) {
            int at=watch[dst.endpoint];
            if(at>0) {
                ++stops[0];
                if(rows[from].order<stops[at]) {
                    first=false;
                    ++stops[1];
                    return 0;
                }
            }
        }
        return Engine::reply(from,dst,p,step);
    }
    void sync() {
        if(!inbox || !inbox[0]) return;
        int count=inbox[0], units=0;
        if(count<0 || count>records || inbox[1] || used || advancing)
            throw runtime_error("Invalid device journal");
        auto* p=inbox+header;
        for(int j=0;j<count;++j,p+=fields) {
            int row=p[0],port=p[1],product=p[2],offered=p[3],expected=p[4];
            if(product<0 || product>=int(capacity.size()) || expected<=0 || expected>offered)
                throw runtime_error("Invalid device receipt");
            int category=placeholder[product];
            int stored=receive(row,port,product,offered,capacity[product],category,
                               category<0?0:capacity[category]);
            // The physical receiver ran once already. Its receipt must
            // match. Replaying its outgoing event would double-store it.
            if(stored!=expected || used!=8 || base[0]!=1)
                throw runtime_error("Device divergence row="+to_string(row)+" stored="+
                                    to_string(stored)+" expected="+to_string(expected));
            used=0;
            units+=stored;
        }
        inbox[0]=0;
        inbox[2]++;
        inbox[3]+=count;
        inbox[4]+=units;
        inbox[5]=max(inbox[5],count);
    }
};
}
using devices::Context;

API Context* fr_create(const int* data,int count,int* tape,int n,live::Callback cb) noexcept {
    if(!data || !tape || !cb || count<3 || n<1) return nullptr;
    try { live::Input input{data,count}; return new Context(input,tape,n,cb); }
    catch(const std::exception& ex) { detail=ex.what(); return nullptr; }
    catch(...) { return nullptr; }
}
API void fr_free(Context* ctx) noexcept { delete ctx; }
API int fr_devices(Context* ctx,int* inbox,int words) noexcept {
    if(!ctx || ctx->inbox || ctx->tick>=0 || !inbox || inbox[0] || inbox[1] ||
       words<devices::header+devices::fields) return 0;
    ctx->records=(words-devices::header)/devices::fields;
    ctx->inbox=inbox;
    return ctx->records;
}
API int fr_lifts(Context* ctx,int* stops,int n,const int* values,int words) noexcept {
    if(!ctx || !stops || !values || n<3 || words<3 || words%3 || ctx->stops || ctx->tick>=0) return 0;
    try {
        ctx->watch.assign(ctx->targets.size(),0);
        for(int k=0;k<words;k+=3) {
            int row=values[k],port=values[k+1],ticket=values[k+2];
            if(row<0 || row>=int(ctx->rows.size()) || ticket<2 || ticket>=n) return 0;
            const auto& source=ctx->rows[row];
            if(port<0 || port>=source.nout) return 0;
            int at=source.out+port;
            if(ctx->targets[at].to>=0 || ctx->watch[at]) return 0;
            ctx->watch[at]=ticket;
        }
        ctx->stops=stops;
        return 1;
    } catch(...) { return 0; }
}
API int fr_sync(Context* ctx) noexcept {
    if(!ctx || ctx->failed) return -1;
    try { ctx->sync(); return 1; }
    catch(const std::exception& ex) { detail=ex.what(); ctx->failed=true; return -1; }
    catch(...) { ctx->failed=true; return -1; }
}
API int fr_advance(Context* ctx,int until) noexcept {
    if(fr_sync(ctx)!=1) return -1;
    // Reentrant receivers called from genuine machine callbacks must
    // operate on the live numerical graph synchronously.
    if(ctx->inbox) ctx->inbox[1]=1;
    int rc=fr_core_advance(ctx,until);
    if(ctx->inbox) ctx->inbox[1]=0;
    return rc;
}
