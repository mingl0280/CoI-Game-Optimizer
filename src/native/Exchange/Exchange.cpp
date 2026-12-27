#include <cstdint>
#include <algorithm>
#include <limits>
#include <xmmintrin.h>

// Only unmanaged scalar records cross the ABI. They live in the owning
// network's arrays. Dirty IDs represent observations at the previous
// offer. A stale row is never permission to write to the live network.
// One batched call per world step, none per port, job or power request.
namespace {
struct Gate {
    int kind, space, count, maxStack, match, productMax, accept;
};
struct Power {
    int charge, cost, ready, left;
};
static_assert(sizeof(Gate)==28 && sizeof(Power)==16 && sizeof(int)==4);

int capacity(const Gate& r) noexcept {
    // -1 = the original early-out gate is closed. 0 = the gate
    // opens but this plain product does not fit. Negative -2 means
    // an unsupported row and must go through the original method.
    if(r.kind==2) {
        // A plain stack cannot merge. Same-step reserve takes priority
        // over an empty primary. No queue mutation until the live cursor.
        if((r.match&6) || !(r.match&9)) return 0;
        return r.maxStack>0?r.maxStack:-2;
    }
    if(r.kind!=1 || r.maxStack<=0 || r.count<0 || r.productMax<=0) return -2;
    if(r.space<0 && r.count>=r.maxStack) return -1;
    if(!(r.match&1)) return 0;
    int limit=std::min(r.maxStack,r.productMax);
    if(r.space>=0) return limit;
    if((r.match&2)==0 || r.count>=limit) return 0;
    return limit-r.count;
}
}
extern "C" __declspec(dllexport) int __cdecl exchange_version() noexcept {
    return 0x43364001;
}
// Cache hints only. An address is the address of a field in a pinned
// object. Do not derive pointers, dereference them, or retain the table.
extern "C" __declspec(dllexport) void __cdecl exchange_prefetch(
        const char *const *slots, int count) noexcept {
    for(int i=0;i<count;i++) _mm_prefetch(slots[i],_MM_HINT_T0);
}
extern "C" __declspec(dllexport) int __cdecl exchange_dispatch(
        Gate *g, int n, const int *ports, int m,
        Power *p, int k, const int *loads, int l) noexcept {
    if(n<0 || k<0 || m<0 || l<0 || m>n || l>k ||
       (m && (!g || !ports)) || (l && (!p || !loads))) return -1;
    for(int j=0;j<m;++j) {
        int i=ports[j];
        if(unsigned(i)>=unsigned(n)) return -2;
        auto& r=g[i];
        r.accept=capacity(r);
    }
    for(int j=0;j<l;++j) {
        int i=loads[j];
        if(unsigned(i)>=unsigned(k)) return -3;
        auto& a=p[i];
        a.ready=(a.charge>=a.cost && a.cost>=0);
        a.left=a.ready ? a.charge-a.cost : a.charge;
    }
    return 0;
}
