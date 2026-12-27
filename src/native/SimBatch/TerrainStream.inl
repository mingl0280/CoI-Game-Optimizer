// Included after WaveNative/rock.cpp. No persistent pointers into Mono.
// Walk the FIFO and the propagation Set with the same event commit logic.
// No cell may observe a later cell's height, flags, layer links or RNG.
#include <intrin.h>

namespace gradient {
using namespace slope;
struct Limits {
    int offset[8];
    explicit Limits(int w): offset{-1,1,-w,w,-w-1,w-1,1-w,w+1} {}
};
struct Extremes {
    int minimum,maximum,down,up;
    explicit Extremes(int h):minimum(h),maximum(h),down(0),up(0) {}
    inline void include(int h,int d) noexcept {
        const bool a=h<minimum,b=h>maximum;
        down=a?d:down; minimum=a?h:minimum;
        up=b?d:up; maximum=b?h:maximum;
    }
    static inline int first(__m128i a,__m128i b,__m128i height) noexcept {
        unsigned long index=0;
        unsigned mask=unsigned(_mm_movemask_ps(_mm_castsi128_ps(_mm_cmpeq_epi32(a,height)))) |
           (unsigned(_mm_movemask_ps(_mm_castsi128_ps(_mm_cmpeq_epi32(b,height))))<<4);
        _BitScanForward(&index,mask);
        return int(index);
    }
    // Compare within four bins first. Recover the first equal lane from
    // the original eight values. Central ties never move the extremum.
    inline void vectorize(const int *p,const Limits& axes,bool diagonal) noexcept {
        const auto& d=axes.offset;
        const __m128i a=_mm_setr_epi32(p[d[0]],p[d[1]],p[d[2]],p[d[3]]);
        const __m128i b=diagonal?_mm_setr_epi32(p[d[4]],p[d[5]],p[d[6]],p[d[7]]):a;
        auto lo=_mm_min_epi32(a,b),hi=_mm_max_epi32(a,b);
        lo=_mm_min_epi32(lo,_mm_shuffle_epi32(lo,0x4e));
        hi=_mm_max_epi32(hi,_mm_shuffle_epi32(hi,0x4e));
        lo=_mm_min_epi32(lo,_mm_shuffle_epi32(lo,0xb1));
        hi=_mm_max_epi32(hi,_mm_shuffle_epi32(hi,0xb1));
        if(_mm_cvtsi128_si32(lo)<minimum) { minimum=_mm_cvtsi128_si32(lo);down=d[first(a,b,lo)]; }
        if(_mm_cvtsi128_si32(hi)>maximum) { maximum=_mm_cvtsi128_si32(hi);up=d[first(a,b,hi)]; }
    }
};
inline bool fast(const Batch& s,const Layer& from,const Layer& to,int distance,Random& rng,Slide& slide) noexcept {
    if(from.count<1 || !valid(s,id(from.raw[0]))) return false;
    const auto top=from.raw[0];
    const int m=id(top);
    const auto& kind=s.types[m];
    if(distance<=kind.min) return true;
    int depth=top>>8,diff=distance;
    if(depth<2048) {
        const int under=id(from.raw[1]);
        if(under>=s.nTypes) return false;
        if(!s.equal[m*s.nTypes+under]) diff-=(2048-depth)>>1;
        if(diff<=kind.min) return true;
    }
    if(kind.min<0 || kind.max<kind.min) return false;
    if(diff<kind.max && !rng.percent(diff-kind.min,kind.max-kind.min)) return true;
    const int amount=distance>>1;
    if(amount<=0 || amount>=depth || !intact(s,m) || to.count<1 ||
       id(to.raw[0])!=kind.disrupted || !intact(s,kind.disrupted) ||
       (to.raw[0]>>8)+amount>0xffffff) return false;
    slide.source=m;slide.depth=amount;
    return true;
}

template<int mode>
inline int entry(Batch& s,Tile c,Pool& pool,const Limits& axes) noexcept {
    const int i=c.index,w=s.width;
    if(u32(i)>=u32(s.size))return 1;
    const u32 f=s.flags[i];
    if(!(f&s.queued) || (f&s.ignore)){
        s.flags[i]=u16(f&~s.queued);++s.skips;return 0;
    }
    if(i<=w || i>=s.size-w-1 || c.x==0 || c.x>=w-1)return 1;
    Random rng=s.rng;
    const int y=s.heights[i];
    const bool diagonal=rng.test(.3f);
    const u16* b=s.flags+i;
    const u32 blocked=b[-1]|b[1]|b[-w]|b[w]|
        (diagonal?b[-w-1]|b[w-1]|b[1-w]|b[w+1]:0);
    if(blocked&s.ignore)return slope::cell(s,c,&pool);
    Extremes v(y);
    if constexpr(mode&2) v.vectorize(s.heights+i,axes,diagonal);
    else {
        v.include(s.heights[i-1],-1);v.include(s.heights[i+1],1);
        v.include(s.heights[i-w],-w);v.include(s.heights[i+w],w);
        if(diagonal) {
            v.include(s.heights[i-w-1],-w-1);v.include(s.heights[i+w-1],w-1);
            v.include(s.heights[i+1-w],1-w);v.include(s.heights[i+w+1],w+1);
        }
    }
    if(i64(v.maximum)-v.minimum>INT32_MAX)return 2;
    int l=v.down,h=v.up;
    if(l || h) {
        Slide d,u;
        auto& center=s.cells[i];
        auto& lower=s.cells[i+l];
        auto& upper=s.cells[i+h];
        bool quick=false;
        if constexpr(mode&1) {
            const Random prior=rng;
            if((!l || fast(s,center,lower,y-v.minimum,rng,d)) &&
               (!h || fast(s,upper,center,v.maximum-y,rng,u)))quick=true;
            else { rng=prior;d={};u={}; }
        }
        const auto propagation=[&]() {
            return rng.test(.05f);
        };
        bool carry=false;
        if(quick) {
            if(d.depth || u.depth) {
                carry=propagation();
                if(carry && pool.slots+s.done-pool.queued<8)return 8;
                center.raw[0]+=u32(u.depth-d.depth)<<8;
                if(d.depth)lower.raw[0]+=u32(d.depth)<<8;
                if(u.depth)upper.raw[0]-=u32(u.depth)<<8;
            }
        } else {
            // Preserve the original overflow allocator and whole-cell
            // rollback for layer turnover, conversions and compression.
            Layer mid=center,low{},high{};
            Plan edit(&pool);
            if(l){
                low=lower;
                if(int reason=d.plan(s,mid,low,y-v.minimum,rng,edit))return reason;
            }
            if(h){
                high=upper;
                if(int reason=u.plan(s,high,mid,v.maximum-y,rng,edit))return reason;
            }
            if(d.depth || u.depth) {
                carry=propagation();
                if(carry && pool.slots+s.done-pool.queued<8)return 8;
                edit.commit();
                center=mid;
                if(d.depth)lower=low;
                if(u.depth)upper=high;
            }
        }
        if(d.depth)d.commit(s,c,at(c,l,w));
        if(u.depth)u.commit(s,at(c,h,w),c);
        if(carry) {
            for(const int offset:pool.offsets) {
                const int j=i+offset;
                const u32 mask=s.flags[j];
                if(mask&s.ignore)continue;
                if(s.heights[j]>s.heights[i])pool.uphill[pool.raised++]=at(c,offset,w);
                else {
                    if(mask&s.queued)continue;
                    s.queue[pool.tail]=at(c,offset,w);
                    if(++pool.tail==s.capacity)pool.tail=0;
                    ++pool.queued;
                }
                s.flags[j]=u16(mask|s.queued);
            }
        }
        s.tests+=int(l!=0)+int(h!=0);
    }
    s.rng=rng;s.flags[i]=u16(f&~s.queued);
    return 0;
}

template<int mode,bool uphill>
static void walk(Batch& s,Pool& p,const Tile* in) noexcept {
    const int w=s.width;
    const Limits axes(w);
    int head=s.head;
    constexpr int depth=(mode&4)?14:6;
    int k=0;
    for(;k<s.length;k++) {
        if(k+depth<s.length) {
            int ahead=uphill?k+depth:head+depth;
            if(!uphill && ahead>=s.capacity)ahead-=s.capacity;
            u32 index=u32(in[ahead].index);
            if(index<u32(s.size)){
                _mm_prefetch(reinterpret_cast<const char*>(s.heights+index),_MM_HINT_T0);
                _mm_prefetch(reinterpret_cast<const char*>(s.cells+index),_MM_HINT_T0);
                _mm_prefetch(reinterpret_cast<const char*>(s.flags+index),_MM_HINT_T0);
                if constexpr(mode&4){
                    if(index>=u32(w) && index<u32(s.size-w)) {
                        _mm_prefetch(reinterpret_cast<const char*>(s.heights+index-w),_MM_HINT_T0);
                        _mm_prefetch(reinterpret_cast<const char*>(s.heights+index+w),_MM_HINT_T0);
                        _mm_prefetch(reinterpret_cast<const char*>(s.flags+index-w),_MM_HINT_T0);
                        _mm_prefetch(reinterpret_cast<const char*>(s.flags+index+w),_MM_HINT_T0);
                    }
                    _mm_prefetch(reinterpret_cast<const char*>(s.deferred+(index>>6)),_MM_HINT_T0);
                    _mm_prefetch(reinterpret_cast<const char*>(s.changed+(index>>6)),_MM_HINT_T0);
                }
            }
        }
        Tile tile=in[uphill?k:head];
        u16 prior=0;
        if constexpr(uphill) {
            int index=tile.index;
            if(u32(index)>=u32(s.size) || tile.x>=w || tile.x+i64(w)*tile.y!=index ||
                (s.flags[index]&s.ignore)){s.reason=1;break;}
            prior=s.flags[index];s.flags[index]=u16(prior|s.queued);
        }
        if(int reason=entry<mode>(s,tile,p,axes)){
            if constexpr(uphill)s.flags[tile.index]=prior;
            s.reason=reason;
            break;
        }
        if constexpr(uphill) {
            if(!(prior&s.queued))++s.skips;
        } else {
            s.queue[head]={};
            if(++head==s.capacity)head=0;
            s.head=head;
            ++s.done;
        }
    }
    // Set rows never credit space back to the FIFO.
    if constexpr(uphill)s.done=k;
}
}
#include "TerrainSet.inl"

extern "C" __declspec(dllexport) int __cdecl wave_land_stream(
    slope::Batch* batch,slope::Pool* pool,const slope::Tile* uphill,int size,int extra) noexcept {
    using namespace slope;
    if(size!=sizeof(Batch) || extra!=sizeof(Pool))return 0;
    constexpr int api=0x6410;
    if(!batch) {
        int cpu[4];__cpuid(cpu,1);
        return (cpu[2]&(1<<19))?api:0;
    }
    Batch& s=*batch;
    if(!pool || !pool->uphill || !s.queue || !s.flags || !s.heights || !s.cells ||
       !s.changed || !s.suppressed || !s.deferred || !s.types || !s.equal || !s.send || !s.messages ||
       !s.queued || s.queued>65535 || (s.queued&s.ignore) || s.width<3 || s.width>=s.size/2 ||
       s.length<1 || s.length>8000 || s.nTypes<=0 || s.nTypes>256 || s.capacity<1 ||
       (!uphill && (s.head<0 || s.head>=s.capacity || s.length>s.capacity)) ||
       pool->count<0 || pool->count>pool->capacity || pool->length<0 || pool->length>pool->space ||
       (!pool->links && pool->space) || (!pool->stack && pool->capacity) ||
       pool->tail<0 || pool->tail>=s.capacity || pool->slots<0 || pool->slots>s.capacity ||
       pool->queued || pool->raised)return 0;
    const int w=s.width;
    for(int d:pool->offsets)
        if(d!=1 && d!=-1 && d!=w && d!=-w && d!=w+1 && d!=1-w && d!=w-1 && d!=-w-1)return 0;
    s.done=s.pushed=s.notices=s.moved=s.skips=s.reason=s.tests=0;
    if(uphill)gradient::walk<6,true>(s,*pool,uphill);
    else gradient::walk<6,false>(s,*pool,s.queue);
    return api;
}
