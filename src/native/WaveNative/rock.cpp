#include <algorithm>
#include <cstdint>
#include <limits>
#include <immintrin.h>

// Ordered terrain physics for b640. An entry contains at most two transfers,
// first centre -> low and then high -> centre. All reads and random draws are
// speculative until BOTH transfers are representable. On overflow, a material
// conversion or an uphill wave the game resumes at the untouched entry.
namespace slope {
using u16=std::uint16_t;
using u32=std::uint32_t;
using u64=std::uint64_t;
using i32=std::int32_t;
using i64=std::int64_t;
struct Tile { u16 x,y; i32 index; };
struct Layer { i32 count; u32 raw[4]; i32 overflow; };
struct Material { i32 min,max,disrupted,after; };
struct Notice { Tile tile; i32 material,pad; };
struct Random {
    u64 a,b;
    inline u64 next() noexcept {
        const u64 t=a+b, x=a^b;
        a=((a<<55)|(a>>9))^x^(x<<14);
        b=(x<<36)|(x>>28);
        return t;
    }
    // The two game overloads consume different halves of the word.
    inline bool test(float p) noexcept {
        return static_cast<float>(static_cast<u32>(next())>>8)*(1.f/16777216.f)<p;
    }
    inline bool percent(i32 n,i32 den) noexcept {
        auto target=(i64(n)*100000+den/2)/den;
        double sample=static_cast<double>(next()>>11)*(1./9007199254740992.);
        return static_cast<i64>(sample*100000.)<target;
    }
};
struct Batch {
    Tile *queue;
    u16 *flags;
    i32 *heights;
    Layer *cells;
    u64 *changed,*suppressed,*deferred;
    const Material *types;
    const unsigned char *equal;
    Tile *send;
    Notice *messages;
    Random rng;
    i32 width,size,capacity,head,length,nTypes;
    u32 queued,ignore;
    i32 pushed,notices,emit,done,tests,moved,skips,reason;
};
static_assert(sizeof(Layer)==24 && sizeof(Tile)==8 && sizeof(Notice)==16);
static_assert(sizeof(Batch)==168);

inline bool change(Batch& s,Tile p,i32 delta) noexcept {
    const int i=p.index;
    const int w=i>>6;
    const u64 bit=u64(1)<<(i&63);
    s.heights[i]=static_cast<i32>(static_cast<u32>(s.heights[i])+delta);
    s.changed[w]|=bit;
    s.suppressed[w]&=~bit;
    if(!(s.deferred[w]&bit)) {
        s.deferred[w]|=bit;
        s.send[s.pushed++]=p;
    }
    return true;
}
inline Tile at(Tile c,int pos,int w) noexcept {
    int dy=pos>1 ? 1 : pos< -1 ? -1 : 0;
    return {u16(c.x+pos-w*dy),u16(c.y+dy),c.index+pos};
}
inline int id(u32 stack) noexcept { return stack&255; }
inline bool valid(const Batch& s,int k) noexcept { return k>0 && k<s.nTypes; }
inline bool intact(const Batch& s,int k) noexcept {
    return valid(s,k) && (!s.types[k].after || s.types[k].disrupted==k);
}

// A dual transfer can release and acquire two overflow links each. Keep
// the free-list edits private until both plans and the RNG check succeed.
struct Link { u32 layer; i32 next; };
struct Pool {
    Link* links;
    i32 *stack;
    int length,space,count,capacity;
    int pops,pushes;
    Tile *uphill;
    int raised,slots,tail,queued;
    int offsets[8];
};
static_assert(sizeof(Pool)==96 && sizeof(Link)==8);
struct Edit {
    int index,value;
};
struct Plan {
    Pool* pool;
    int free,length,top,used;
    Edit stack[4];
    int index[2];
    Link value[2];
    inline explicit Plan(Pool* p) noexcept:pool(p),free(p?p->count:0),length(p?p->length:0),top(0),used(0) {}
    inline bool drop(Layer& a) noexcept {
        if(!pool || free>=pool->capacity || a.overflow<0 || a.overflow>=pool->length) return false;
        // Each removed link was at the head of a different source tile.
        const auto x=pool->links[a.overflow];
        stack[top++]={free++,a.overflow};
        a.raw[3]=x.layer;
        a.overflow=x.next;
        return true;
    }
    inline bool grow(Layer& b) noexcept {
        if(!pool || b.count==INT32_MAX) return false;
        int key;
        if(free) {
            --free;
            key=pool->stack[free];
            for(int j=top-1;j>=0;--j) if(stack[j].index==free) { key=stack[j].value; break; }
            if(key<0 || key>=length) return false;
            stack[top++]={free,0};
        } else {
            if(length>=pool->space) return false;
            key=length++;
        }
        index[used]=key;
        value[used++]={b.raw[3],b.overflow};
        b.overflow=key;
        return true;
    }
    inline void commit() const noexcept {
        if(!top && !used) return;
        for(int j=0;j<top;++j) pool->stack[stack[j].index]=stack[j].value;
        for(int j=0;j<used;++j) pool->links[index[j]]=value[j];
        pool->pops+=free-pool->count+used-(length-pool->length);
        pool->pushes+=used;
        pool->length=length;
        pool->count=free;
    }
};
struct Slide {
    i32 depth=0,source=0;
    inline int plan(const Batch& s,Layer& a,Layer& b,i32 dy,Random& rng,Plan& edit) noexcept {
        if(a.count<1 || dy<=0 || !valid(s,id(a.raw[0]))) return 3;
        source=id(a.raw[0]);
        const auto t=s.types[source];
        if(dy<=t.min) return 0;
        const int slab=a.raw[0]>>8;
        int diff=dy;
        if(slab<2048) {
            int next=id(a.raw[1]);
            if(next>=s.nTypes) return 3;
            if(!s.equal[source*s.nTypes+next]) diff-=(2048-slab)>>1;
            if(diff<=t.min) return 0;
        }
        if(t.min<0 || t.max<t.min) return 3;
        if(diff<t.max && !rng.percent(diff-t.min,t.max-t.min)) return 0;
        const int amount=std::min(slab,dy>>1);
        if(!amount || !valid(s,t.disrupted)) return 3;
        if(amount==slab) {
            if(a.count<2) return 4;
            a.raw[0]=a.raw[1]; a.raw[1]=a.raw[2]; a.raw[2]=a.raw[3];
            if(a.count<=4) a.raw[3]=0;
            else if(!edit.drop(a)) return 4;
            --a.count;
        } else a.raw[0]-=u32(amount)<<8;
        if(!intact(s,id(a.raw[0])) || b.count<1 || !intact(s,id(b.raw[0]))) return 5;
        if(id(b.raw[0])==t.disrupted) {
            if((b.raw[0]>>8)+amount>0xffffff) return 6;
            b.raw[0]+=u32(amount)<<8;
        } else {
            // DumpMaterial calls compressLayers on EVERY 16th layer. It
            // can recover several materials, splice overflow nodes and
            // return them to the free list in a non-local order. Resume
            // before either transfer or random draw becomes observable.
            if((b.count&15)==15 || (b.count>=4 && !edit.grow(b))) return 7;
            b.raw[3]=b.raw[2]; b.raw[2]=b.raw[1]; b.raw[1]=b.raw[0];
            b.raw[0]=(u32(amount)<<8)|t.disrupted;
            ++b.count;
        }
        depth=amount;
        return 0;
    }
    inline void commit(Batch& s,Tile a,Tile b) const noexcept {
        change(s,a,-depth);
        change(s,b,depth);
        if(s.emit) s.messages[s.notices++]={b,source,0};
        ++s.moved;
    }
};

static int cell(Batch& s,Tile c,Pool* pool) noexcept {
    int i=c.index,w=s.width;
    if(static_cast<u32>(i)>=static_cast<u32>(s.size)) return 1;
    u32 f=s.flags[i];
    if(!(f&s.queued) || (f&s.ignore)) {
        s.flags[i]=u16(f&~s.queued);
        ++s.skips;
        return 0;
    }
    if(i<=w || i>=s.size-w-1 || c.x==0 || c.x>=w-1) return 1;
    Random rng=s.rng;
    int y=s.heights[i],lo=y,hi=y,l=0,h=0;
    bool boundary=false;
    auto sample=[&](int delta) {
        const int k=i+delta;
        const u32 flags=s.flags[k];
        if(flags&s.ignore) { if(flags&1) boundary=true; return; }
        int v=s.heights[k];
        if(v<lo) { lo=v; l=delta; }
        else if(v>hi) { hi=v; h=delta; }
    };
    sample(-1); sample(1); sample(-w); sample(w);
    if(rng.test(.3f)) {
        sample(-w-1); sample(w-1); sample(1-w); sample(w+1);
    }
    if(boundary || i64(hi)-lo>INT32_MAX) return 2;
    if(h || l) {
        auto center=s.cells[i];
        Layer lower{},upper{};
        Slide d,u;
        Plan edit(pool);
        if(l) {
            lower=s.cells[i+l];
            if(int reason=d.plan(s,center,lower,y-lo,rng,edit)) return reason;
        }
        if(h) {
            upper=s.cells[i+h];
            if(int reason=u.plan(s,upper,center,hi-y,rng,edit)) return reason;
        }
        if(d.depth || u.depth) {
            const bool propagation=rng.test(.05f);
            // Reserve before any write. Do not use this iteration's freed
            // slot since the outer loop clears it after the commit.
            if(propagation && (!pool || !pool->uphill ||
               pool->slots+s.done-pool->queued<8)) return 8;
            edit.commit();
            s.cells[i]=center;
            if(d.depth) { s.cells[i+l]=lower; d.commit(s,c,at(c,l,w)); }
            if(u.depth) { s.cells[i+h]=upper; u.commit(s,at(c,h,w),c); }
            if(propagation) {
                for(int offset:pool->offsets) {
                    const int j=i+offset;
                    const u32 mask=s.flags[j];
                    if(mask&s.ignore) continue;
                    if(s.heights[j]>s.heights[i]) {
                        // The set's Add order and duplicate handling remain
                        // managed. Its queued bits are visible immediately.
                        pool->uphill[pool->raised++]=at(c,offset,w);
                    } else {
                        if(mask&s.queued) continue;
                        s.queue[pool->tail]=at(c,offset,w);
                        if(++pool->tail==s.capacity) pool->tail=0;
                        ++pool->queued;
                    }
                    s.flags[j]=u16(mask|s.queued);
                }
            }
        }
        s.tests+=int(l!=0)+int(h!=0);
    }
    s.rng=rng;
    s.flags[i]=u16(f&~s.queued);
    return 0;
}
}
extern "C" __declspec(dllexport) int __cdecl wave_rock_abi(int size,int eventSize,int materialSize) noexcept {
    return size==sizeof(slope::Batch) && eventSize==sizeof(slope::Notice) && materialSize==sizeof(slope::Material) ? 0x6409 : 0;
}
static void sweep(slope::Batch* input,slope::Pool* pool) noexcept {
    using namespace slope;
    if(!input) return;
    auto& s=*input;
    s.done=s.pushed=s.notices=s.moved=s.skips=s.reason=s.tests=0;
    if(s.length<1 || s.length>8000 || s.length>s.capacity || s.head<0 || s.head>=s.capacity ||
       s.width<3 || s.width>=s.size/2 || s.nTypes<=0 || s.nTypes>256) return;
    int p=s.head;
    while(s.done<s.length) {
        if(s.done+6<s.length) {
            int j=p+6;
            if(j>=s.capacity) j-=s.capacity;
            const u32 look=static_cast<u32>(s.queue[j].index);
            if(look<u32(s.size)) {
                _mm_prefetch(reinterpret_cast<const char*>(s.heights+look),_MM_HINT_T0);
                _mm_prefetch(reinterpret_cast<const char*>(s.cells+look),_MM_HINT_T0);
                _mm_prefetch(reinterpret_cast<const char*>(s.flags+look),_MM_HINT_T0);
            }
        }
        if(int reason=cell(s,s.queue[p],pool)) { s.reason=reason; break; }
        s.queue[p]={};
        if(++p==s.capacity) p=0;
        ++s.done;
    }
    s.head=p;
}
extern "C" __declspec(dllexport) void __cdecl wave_rock_run(slope::Batch* input) noexcept {
    sweep(input,nullptr);
}
extern "C" __declspec(dllexport) int __cdecl wave_rock_deep(slope::Batch* input,slope::Pool* pool,int size) noexcept {
    if(size!=sizeof(slope::Pool)) return 0;
    if(!input) return 0x640a;
    if(pool && (pool->count<0 || pool->count>pool->capacity || pool->length<0 ||
       pool->length>pool->space || (!pool->links && pool->space) || (!pool->stack && pool->capacity) ||
       pool->slots<0 || pool->slots>input->capacity || pool->tail<0 || pool->tail>=input->capacity)) pool=nullptr;
    if(pool && pool->uphill) {
        const int w=input->width;
        for(int d:pool->offsets) if(d!=-1 && d!=1 && d!=w && d!=-w &&
            d!=w-1 && d!=w+1 && d!=1-w && d!=-w-1) { pool=nullptr; break; }
    }
    sweep(input,pool);
    return 0x640a;
}
#if defined(CSL_UPHILL)
#include "../SimBatch/Uphill.inl"
#endif
#if defined(CSL_TILE_ATLAS)
#include "../SimBatch/TileAtlas.inl"
#endif
#if defined(CSL_AREA_FOLD)
#include "../SimBatch/AreaFold.inl"
#endif
#if defined(CSL_TERRAIN_STREAM)
#include "../SimBatch/TerrainStream.inl"
#endif
#if defined(CSL_PATH_KERNEL)
#include "../SimBatch/PathKernel.inl"
#endif
