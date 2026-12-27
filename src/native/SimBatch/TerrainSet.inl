// Ordered insertion into a preallocated b640 Set<Tile> with its default
// comparer. Buckets contain slot+1. A resize or nonempty free list is the
// boundary where the owner resumes the normal managed implementation.
namespace land {
using namespace slope;
struct Slot { i32 hash,next; Tile tile; };
static_assert(sizeof(Slot)==16 && offsetof(Slot,tile)==8 && offsetof(Slot,next)==4);
}
extern "C" __declspec(dllexport) int __cdecl wave_land_insert(
    const slope::Tile* input,int n,land::Slot* slots,int used,int* buckets,int capacity,
    slope::u64 multiplier,int* inserted) noexcept {
    using namespace slope;
    if(!input)return n==sizeof(Tile) && used==sizeof(land::Slot)?0x6411:0;
    if(n<0 || n>1048576 || !slots || used<0 || used>capacity || !buckets ||
       capacity<=0 || capacity>16777216 || !inserted)return 0;
    int last=used;
    for(int i=0;i<n;i++){
        const Tile t=input[i];
        int hash=t.index&INT32_MAX;
        // Unsigned FastMod, not a signed hash or an arbitrary modulus.
        int k=int(((((multiplier*u32(hash))>>32)+1)*u32(capacity))>>32);
        if(u32(k)>=u32(capacity) || buckets[k]<0){ *inserted=last-used;return i; }
        int p=buckets[k]-1;
        int probes=0;
        while(p>=0) {
            if(p>=last || ++probes>last) { *inserted=last-used;return i; }
            const auto& cur=slots[p];
            if(cur.hash==hash && cur.tile.x==t.x && cur.tile.y==t.y && cur.tile.index==t.index)break;
            p=cur.next;
        }
        if(p>=0)continue;
        if(last>=capacity){ *inserted=last-used;return i; }
        slots[last]={hash,buckets[k]-1,t};
        buckets[k]=++last;
    }
    *inserted=last-used;
    return n;
}
