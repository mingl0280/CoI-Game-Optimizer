// Compiled once at the end of WaveNative/rock.cpp.
// The first encounter determines the chunk's position in the game's Set.
// The cache keys consist of exact coordinates, not hash signatures.
#include <cstring>
namespace atlas {
using namespace slope;
struct Block { i32 key; u32 xy; u64 slopes,clearance,cells; };
struct Surface { u32 value,decal; };
static_assert(sizeof(Block)==32 && sizeof(Surface)==8);
static inline bool clear(const Surface &cell) noexcept {
    return !(cell.value&255) || (cell.value&1024);
}
}
extern "C" __declspec(dllexport) int __cdecl wave_tile_atlas(
    const slope::Tile *src, int n, slope::Tile *snap, atlas::Block *list, int cap,
    int *slots, int length, int columns, int minX, int minY, int maxX, int maxY) noexcept {
    using namespace atlas;
    if(!src) return n==sizeof(Tile) && cap==sizeof(Block) && length==sizeof(Surface) ? 0x640c : 0;
    if(n<1 || n>1048576 || !snap) return 0;
    if(!list) return std::memcmp(src,snap,sizeof(Tile)*n)==0;
    if(!slots || columns<1 || columns>8192 || length<1 || length>2000000 || cap<1 ||
       maxX>8*columns || maxY>65536 || minX<0 || minY<0 || minX>=maxX || minY>=maxY)
        return 0;
    int used=0;
    const auto collect=[&](int key,u32 xy,u64 slope,u64 clearMask,u64 center) noexcept {
        if(static_cast<unsigned>(key)>=static_cast<unsigned>(length)) return false;
        int slot=slots[key];
        if(static_cast<unsigned>(slot)>=static_cast<unsigned>(used) || list[slot].key!=key) {
            if(used>=cap) return false;
            slots[key]=used;
            list[used++]={key,xy,slope,clearMask,center};
        } else {
            Block &b=list[slot];
            if(xy!=b.xy) return false;
            b.slopes|=slope;
            b.clearance|=clearMask;
            b.cells|=center;
        }
        return true;
    };
    for(int j=0;j<n;++j) {
        const Tile t=src[j];
        snap[j]=t;
        int x=t.x,y=t.y;
        if(x<minX || y<minY || x>=maxX || y>=maxY) return 0;
        const int p=(x>>3)+(y>>3)*columns;
        const u32 xy=((u32(y)&~7u)<<16)|(u32(x)&~7u);
        const int lx=x&7,ly=y&7;
        const u64 bit=u64{1}<<(lx+8*ly);
        if(lx && ly) {
            if(!collect(p,xy,bit|(bit>>1)|(bit>>8),bit|(bit>>9),bit))return 0;
        } else {
            if(!collect(p,xy,bit|(lx?bit>>1:0)|(ly?bit>>8:0),bit,bit)) return 0;
            if(!lx && x && !collect(p-1,xy-8,bit<<7,ly?bit>>1:0,0)) return 0;
            if(!ly && y && !collect(p-columns,xy-0x80000u,bit<<56,lx?bit<<55:0,0)) return 0;
            if(!lx && !ly && x && y && !collect(p-columns-1,xy-0x80008u,0,u64{1}<<63,0))return 0;
        }
    }
    return used;
}
extern "C" __declspec(dllexport) int __cdecl wave_atlas_surface(
    const slope::Tile *src,int n,const atlas::Surface *data,int length,int width) noexcept {
    using namespace atlas;
    if(!src || !data || n<1 || n>1048576 || length<1 || width<1 || width>=length) return 0;
    for(int j=0;j<n;++j) {
        const Tile t=src[j];
        const int id=t.index;
        if(id<0 || id>=length || (t.x && !id) || (t.y && id<width+int(t.x!=0))) return 0;
        if(!clear(data[id]) || (t.x && !clear(data[id-1])) ||
           (t.y && (!clear(data[id-width]) || (t.x && !clear(data[id-width-1]))))) return 0;
    }
    return 1;
}
#if defined(CSL_TERRAIN_PACKET)
#include "TerrainPacket.inl"
#endif
