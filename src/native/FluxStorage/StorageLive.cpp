#if !defined(CSL_STORAGE_PLAN)
#error "Build this extension with CSL_STORAGE_PLAN"
#endif
#include "../FluxDevices/DeviceLive.cpp"

// The extended array retains the existing lift slot indices. Each storage
// connection owns a different slot because its proof expires at the end of
// a single advancement, or on the first host call inside that advancement.
API int fr_storage(Context* ctx,int* table,int size,int begin,const int* edges,int n,live::Callback host) noexcept {
    if(!ctx || !table || !edges || !host || ctx->tick>=0 || begin<2 || begin>=size ||
       n<2 || n%2 || n/2!=size-begin) return 0;
    try {
        auto index=ctx->watch;
        if(index.empty()) index.resize(ctx->targets.size());
        for(int k=0;k<n;k+=2) {
            int row=edges[k],port=edges[k+1];
            if(row<0 || row>=int(ctx->rows.size())) return 0;
            auto& source=ctx->rows[row];
            if(port<0 || port>=source.nout) return 0;
            int target=source.out+port;
            if(ctx->targets[target].to>=0 || index[target]) return 0;
            index[target]=begin+k/2;
        }
        ctx->watch.swap(index);
        ctx->stops=table;
        ctx->action=host;
        return 1;
    } catch(...) { return 0; }
}
