// Build all geometry before touching any game data. The only live writes
// are the same idempotent ClearBitsAround operations on the deferred list.
namespace packet {
using namespace slope;
struct Owner { int key,x,y; };
struct Visit { int lane,slot; };
struct Stats { int words,blocks,owners,visits; };
static_assert(sizeof(Owner)==12 && sizeof(Visit)==8 && sizeof(Stats)==16);

inline bool bounds(const Tile* source,int n,const u64* clear,int count) noexcept {
    if(!source || !clear || n<1 || n>1048576 || count<1)return false;
    for(int i=0;i<n;i++)if(u32(source[i].index)>>6>=u32(count))return false;
    return true;
}
inline void sweep(const Tile *source,int n,u64 *clear,Stats &s) noexcept {
    int prev=-1;
    for(int i=0;i<n;i++) {
        int word=source[i].index>>6;
        if(prev!=word){prev=word;clear[word]=0;++s.words;}
    }
}
}
extern "C" __declspec(dllexport) int __cdecl wave_packet_height(
    const slope::Tile *src,int n,slope::u64 *clear,int words,slope::Tile *snap,
    atlas::Block *list,int cap,int *slots,int size,int stride,int x,int y,int u,int v,
    packet::Stats *stats,packet::Owner *rows,packet::Visit *order,int *cache,int keys,int columns) noexcept {
    using namespace packet;
    if(!src)return n==sizeof(Stats) && words==sizeof(Owner) && cap==sizeof(Visit)?0x640e:0;
    if(!stats || !list || !bounds(src,n,clear,words))return 0;
    Stats s{};
    s.blocks=wave_tile_atlas(src,n,snap,list,cap,slots,size,stride,x,y,u,v);
    if(s.blocks<=0)return 0;
    if(rows && order && cache && keys>0 && columns>0 && columns<=16384) {
        const auto emit=[&](int lane,int a,int b) noexcept {
            if(a<0 || b<0 || a/4>=columns)return false;
            const int key=a/4+(b/4)*columns;
            if(key<0 || key>=keys)return false;
            int &slot=cache[key];
            if(u32(slot)>=u32(s.owners) || rows[slot].key!=key) {
                slot=s.owners++;
                rows[slot]={key,a,b};
            }
            order[s.visits++]={lane,slot};
            return true;
        };
        for(int i=0;i<n;i++) {
            const int tx=src[i].x,ty=src[i].y,ox=tx&~3,oy=ty&~3;
            if(!emit(i*4,ox,oy) ||
               (tx==ox && !emit(i*4+1,ox-4,oy)) ||
               (tx==ox && ty==oy && !emit(i*4+2,ox-4,oy-4)) ||
               (ty==oy && !emit(i*4+3,ox,oy-4))) {
                s.owners=s.visits=0;
                break;
            }
        }
    }
    sweep(src,n,clear,s);
    *stats=s;
    return 1;
}
extern "C" __declspec(dllexport) int __cdecl wave_packet_material(
    const slope::Tile *src,int n,slope::u64 *clear,int words,const slope::u64 *bits,int size,
    int width,int *positions,int cap,packet::Stats *stats) noexcept {
    using namespace packet;
    if(!src)return n==sizeof(Stats)?0x640e:0;
    if(!stats || !positions || cap<n || !bits || clear==bits || width<=0 || width>16384 ||
       size<=0 || !bounds(src,n,clear,words))return 0;
    const auto set=[&](int key) noexcept {
        return u32(key)<u32(size) && (bits[key>>6]&(u64{1}<<(key&63)))!=0;
    };
    Stats s{};
    int prev=-1;
    for(int j=0;j<n;j++) {
        const Tile t=src[j];
        const int word=t.index>>6;
        if(word!=prev){prev=word;clear[word]=0;++s.words;}
        const int key=(t.x>>2)+(t.y>>2)*width;
        if(set(key) || (!(t.x&3) && (set(key-1) || (!(t.y&3) && set(key-width-1)))) ||
           (!(t.y&3) && set(key-width)))positions[s.visits++]=j;
    }
    *stats=s;
    return 1;
}
