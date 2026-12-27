// Compiled once at the end of WaveNative/rock.cpp. The regular FIFO and the
// live uphill Set are different work lists. Read in Set order, never charge
// a pop against the FIFO and never borrow a slot from a forthcoming Set row.
extern "C" __declspec(dllexport) int __cdecl wave_rock_uphill(
    slope::Batch *batch, slope::Pool *pool, const slope::Tile *input, int batchSize, int poolSize) noexcept {
    using namespace slope;
    if (batchSize!=sizeof(Batch) || poolSize!=sizeof(Pool)) return 0;
    constexpr int api=0x640b;
    if (!batch) return api;
    Batch &s=*batch;
    s.done=s.pushed=s.notices=s.moved=s.skips=s.reason=s.tests=0;
    if (!pool || !input || !pool->uphill || !s.flags || !s.heights || !s.cells || !s.queue ||
        !s.changed || !s.suppressed || !s.deferred || !s.types || !s.equal || !s.send || !s.messages ||
        s.queued==0 || s.queued>65535 || (s.queued&s.ignore) || s.width<3 || s.width>=s.size/2 ||
        s.length<1 || s.length>8000 || s.nTypes<=0 || s.nTypes>256 || s.capacity<1 ||
        pool->count<0 || pool->count>pool->capacity || pool->length<0 || pool->length>pool->space ||
        (!pool->links && pool->space) || (!pool->stack && pool->capacity) || pool->tail<0 ||
        pool->tail>=s.capacity || pool->slots<0 || pool->slots>s.capacity || pool->queued || pool->raised)
        return 0;
    const int w=s.width;
    for (int d:pool->offsets)
        if (d!=-1 && d!=1 && d!=w && d!=-w && d!=w-1 && d!=w+1 && d!=1-w && d!=-w-1)
            return 0;
    int j=0;
    for (;j<s.length;++j) {
        if (j+6<s.length) {
            const u32 ahead=static_cast<u32>(input[j+6].index);
            if (ahead<u32(s.size)) {
                _mm_prefetch(reinterpret_cast<const char*>(s.heights+ahead),_MM_HINT_T0);
                _mm_prefetch(reinterpret_cast<const char*>(s.cells+ahead),_MM_HINT_T0);
                _mm_prefetch(reinterpret_cast<const char*>(s.flags+ahead),_MM_HINT_T0);
            }
        }
        const auto t=input[j];
        const int i=t.index;
        if (static_cast<u32>(i)>=static_cast<u32>(s.size) || t.x>=w || t.x+i64(w)*t.y!=i) { s.reason=1; break; }
        const u16 before=s.flags[i];
        if (before&s.ignore) { s.reason=1; break; }
        // Stock clears the queue bit and processes every Set item even when
        // the regular FIFO consumed its bit earlier this step. Force only
        // the current item. Its neighbors must retain their actual flags.
        s.flags[i]=u16(before|s.queued);
        if (const int reason=cell(s,t,pool)) {
            s.flags[i]=before;
            s.reason=reason;
            break;
        }
        if (!(before&s.queued)) ++s.skips;
    }
    s.done=j;
    return api;
}
