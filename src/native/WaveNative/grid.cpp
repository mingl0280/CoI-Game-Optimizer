// Numeric consumer phase of ElectricityManager.updateStart, Mafi.Core b633.
// The host supplies private scratch, never game-owned objects. On a refusal
// the host discards ALL writes (including earlier grants) and runs stock.
#include <cstdint>
#include <limits>

#if defined(_WIN32)
#define EXPORT extern "C" __declspec(dllexport)
#else
#define EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace {
using i32 = std::int32_t;
using u32 = std::uint32_t;
struct Consumer { i32 token, required, charged, flags; };
struct Generator { i32 quantity, surplus; };
struct Stat { u32 consumed, demand, max; };
struct Ledger { i32 current, available; u32 consumed, demand, surplus; i32 ignore, changed, grants; };
enum Flag { Enabled=1, Extra=2, Notification=4, Clear=8 };
static_assert(sizeof(Stat)==12 && sizeof(Generator)==8 && sizeof(Consumer)==16 && sizeof(Ledger)==32);
}
EXPORT int wave_api() noexcept { return 101; }

// stats[] contains the initial per-prototype counters. u32 addition matches
// unchecked IL add, even if total electricity exceeds Int32.MaxValue.
EXPORT int wave_grid(const Consumer* src, int n, Generator* gen, int g, Stat* stats, int k,
                     Ledger* book, i32* dirty, int capacity) noexcept {
    if (!book || k<=0 || !stats || n<0 || g<0 || capacity<n ||
        (n && (!src || !dirty)) || (g && !gen) || book->current<0 || book->current>g)
        return -1;
    auto& b=*book;
    b.changed=b.grants=0;
    for(int i=0;i<n;++i) {
        const auto c=src[i];
        if((c.flags & ~15)!=0) return -1;
        if((c.flags & Enabled)!=0) {
            if(c.token<0 || c.required<0 || c.charged<0) return 0;
            auto& proto=stats[c.token<k?c.token:0];
            proto.max+=c.required;
            const i32 need=c.required-c.charged;
            if(need>0) {
                const bool extra=(c.flags & Extra)!=0;
                proto.demand+=need;
                (extra?b.surplus:b.demand)+=need;
                auto left=need;
                // The manager advances the saved cursor only on *observed*
                // empty generators. A buffer just drained is still current.
                for(int j=b.current;j<g && left>0;++j) {
                    auto& source=gen[j];
                    if(extra && !source.surplus) break;
                    if(source.quantity<=0) { ++b.current; continue; }
                    auto take=left<source.quantity?left:source.quantity;
                    source.quantity-=take;
                    left-=take;
                }
                if(left>0 && b.available>0) {
                    auto take=left<b.available?left:b.available;
                    b.available-=take;
                    left-=take;
                }
                // A shortage can invoke the simulation clock (grace) and
                // a recharged notification can call arbitrary listeners.
                if((left>0 && !b.ignore) || (c.flags & Notification)) return 0;
                proto.consumed+=need;
                b.consumed+=need;
                ++b.grants;
                dirty[b.changed++]=i;
                continue;
            }
        }
        if(c.flags & Clear) dirty[b.changed++]=~i;
    }
    return 1;
}
