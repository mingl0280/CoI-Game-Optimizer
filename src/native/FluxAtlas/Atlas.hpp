// No managed reference writes in native code. Slots contain a per-invocation
// overlay; CLR-side materialization immediately follows the native prefix.
// All foreign identities are values only. Raw data comes from ldflda on pins.
namespace flux_atlas {
#if defined(CSL_VAULT_NATIVE)
struct Walk;
int machine_in(const Walk&,int,int,int,bool=false) noexcept;
#if defined(CSL_VAULT_NETWORK)
bool connect_network(Walk&,flux_pass::Window&) noexcept;
bool retry_network(Walk&,int,int) noexcept;
bool deliver_queue(Walk&,int) noexcept;
bool deliver_dock(Walk&,int) noexcept;
#if defined(CSL_MILL_BOOK)
static thread_local Walk* shipping=nullptr;
struct ShipScope {
    Walk* prior;
    explicit ShipScope(Walk& a):prior(shipping) { shipping=&a; }
    ~ShipScope() { shipping=prior; }
};
#endif
#endif
#endif
using namespace flux_pinned;
using flux_pass::Window;
using i16=std::int16_t;
struct Packet {
    i16 rel;
    u16 ui,product;
    u8 bits,seq;
    u32 members;
};
static_assert(sizeof(Packet)==12);
struct Line {
    i32 *tail,*gap;
    u32 *version;
    u16* latest;
    u8 *packed,*recent;
    Packet* previous;
    i32* arrival;
    const u8 *enabled,*gone,*connected;
    const int* state;
    const word *clearing,*manager;
    word expected;
    u32* sequence;
    const u8 *color,*mix;
    const word* queue;
    word queueId;
    const word* power;
    const u8* tolerance;
    int delay;
};
struct Slot {
    const word* product;
    const u32* bits;
    i32* time;
    int row,port,key,count;
};
struct Junction {
    int *lastIn,*lastOut,*reserve;
    const word *slots,*times;
    word expected,ticks;
    const u8 *enabled,*gone;
    int base,capacity,first,count;
};
struct Node {
    Line* line;
    Junction* hub;
    int start,end;
};
struct Edge {
    const u8* allows;
    int to,port;
};
struct Proto {
    word expected;
    const i32 *maximum,*radiation;
    const u16* slim;
    int ok;
};
struct Counters {
    std::int64_t steps,active,belts,hubs,held,advance,patches,repair,release,receive,edits,merged;
    std::int64_t breaks[16],tails[16];
};
struct Board {
    Node* nodes;
    Edge* exits;
    const int *order,*up,*from,*prior;
    Slot* slots;
    int* changed;
    const Proto* proto;
    const word* products;
    const int* ids;
    Counters* tally;
    int used,mask,size,types;
    int stamp,transfer,flags;
};
struct Cargo { int key,amount; };
enum { Travel=1,ToHub=2,ToLine=4,External=8,Repack=16,Directed=32,HubLoop=64 };
struct Walk {
    Board& b;
    Image& g;
    Counters& c;
    int step,cap,flags;
#if defined(CSL_VAULT_NATIVE)
    void* vault=nullptr;
#if defined(CSL_VAULT_PLANES)
    const word* const* receivers=nullptr;
#endif
#if defined(CSL_VAULT_NETWORK)
    bool cache=false;
    std::int64_t* single=nullptr;
    std::int64_t* full=nullptr;
#if defined(CSL_SLEEP)
    std::int64_t* stops=nullptr;
#endif
#endif
#endif

    FP_INLINE static Packet read(const Flow& f,int k) noexcept {
        return load<Packet>(f.points,k*12);
    }
    FP_INLINE static void set(const Flow& f,int k,Packet v) noexcept {
        store<Packet>(const_cast<u8*>(f.points),k*12,v);
    }
    FP_INLINE static int next(const Flow& f,int k) noexcept { return k+1==f.capacity?0:k+1; }
    FP_INLINE static int at(const Flow& f,int k) noexcept {
        k+=*f.head;
        return k>=f.capacity?k-f.capacity:k;
    }
    FP_INLINE bool plain(int key) const noexcept {
        if((u32)key>=(u32)b.types) return false;
        auto& p=b.proto[key];
        return p.ok && b.products[key]==p.expected && *p.slim==key && *p.radiation<=0;
    }
    FP_INLINE int identify(word ref) const noexcept {
        if(!ref) return -1;
        int pos=(int)(((ref>>3)^(ref>>13))&(word)b.mask);
        for(;;pos=(pos+1)&b.mask) {
            int key=b.ids[pos];
            if(key<0 || b.proto[key].expected==ref) return key;
        }
    }
    FP_INLINE Cargo pile(const Slot& slot) const noexcept {
        if(slot.key!=-1) return {slot.key,slot.count};
        u32 value=*slot.bits;
        if(!value) return {-2,0};
        if(value>0xffffffu) return {-1,-1};
        return {identify(*slot.product),(int)value};
    }
    FP_INLINE void replace(int pos,Cargo value) noexcept {
        auto& s=b.slots[pos];
        if(s.key==-1) b.changed[b.used++]=pos;
        s.key=value.amount?value.key:-2;
        s.count=value.amount;
    }
    FP_INLINE void awaken(int i,bool incoming=false) noexcept {
        g.modes[i]=0;
        if(g.latched) g.latched[i]=0;
        if(incoming && (flags&Directed)) return;
        for(int k=b.up[i];k;k=b.prior[k-1]) {
            int j=b.from[k-1];
            g.modes[j]=0;
            if(g.latched) g.latched[j]=0;
        }
    }
    FP_INLINE static bool intact(const Junction& z) noexcept {
        return *z.slots==z.expected && *z.times==z.ticks && *z.enabled && !*z.gone;
    }
    FP_INLINE static bool valid(const Flow& f) noexcept {
        int n=*f.count;
        if(!f.capacity || n<0 || n>f.capacity || f.stride!=12 || *f.array!=f.expected) return false;
        return (u32)*f.head<(u32)f.capacity;
    }
    FP_INLINE bool accepts(int target) const noexcept {
        const auto l=b.nodes[target].line;
        const auto f=g.cells[target].flow;
        if(!l || !f || *l->queue!=l->queueId || !valid(*f) || !*l->enabled || *l->gone || !*l->connected ||
           (*l->state!=3 && *l->state!=4) || *l->clearing || !l->sequence ||
           *l->manager!=l->expected || *l->color || f->limit<1 || f->limit>3) return false;
        int pos=load<int>(g.cells[target].left,g.delta[Origin]);
        if(pos< -32767 || pos>32767 || *l->tail!=at(*f,*f->count)) return false;
        if(*f->count<f->capacity) return true;
        return read(*f,at(*f,*f->count-1)).rel+pos<f->spacing;
    }
    FP_INLINE int putLine(int t,int key,int amount,bool& stable) noexcept {
        auto& l=*b.nodes[t].line;
        auto& f=*g.cells[t].flow;
        int pos=load<int>(g.cells[t].left,g.delta[Origin]);
        int maxQty=(std::min)(f.limit,*b.proto[key].maximum);
        int space=1;
        bool had=*f.count!=0;
        if(had) {
            int index=at(f,*f.count-1);
            auto last=read(f,index);
            space=last.rel+pos-f.spacing;
            int existing=last.bits&3;
            if(space<0 && existing>=f.limit) return 0;
            stable=false;
            if(!*l.mix && read(f,*f.head).product!=key) return 0;
            if(space<0) {
                if(last.product!=key || existing>=maxQty || (last.bits&64)) return 0;
                amount=(std::min)(amount,maxQty-existing);
                last.bits=(u8)(last.bits+amount);
                set(f,index,last);
                awaken(t,true);
                ++c.merged;
                return amount;
            }
        }
        stable=false;
        amount=(std::min)(amount,maxQty);
        Packet added{(i16)-pos,0,(u16)key,(u8)amount,(u8)++*l.sequence,0};
        if(!space) added.bits|=128;
        else {
            if(*l.packed) *l.gap=*f.count;
            *l.packed=0;
        }
        int k=*l.tail;
        set(f,k,added);
        *l.tail=next(f,k);
        ++*f.count;
        ++*l.version;
        *l.latest=(u16)key;
        awaken(t,true);
        ++c.receive;
        return amount;
    }
    FP_INLINE bool canSend(const Edge& edge,int key) const noexcept {
        return edge.allows && edge.allows[key] && *b.proto[key].maximum>0;
    }
    FP_INLINE int putHub(const Edge& e,int key,int amount,bool& stable) noexcept {
        auto& h=*b.nodes[e.to].hub;
        int port=e.port;
        auto& primary=b.slots[h.base+port];
        auto& reserve=b.slots[h.base+h.capacity];
        auto first=pile(primary);
        auto second=pile(reserve);
        // Do not infer CanStackMore or any mixed-member routing.
        if(first.amount<0 || second.amount<0 || *g.cells[e.to].flow->count<0 ||
           *g.cells[e.to].flow->count>INT32_MAX-amount) return -1;
        if(first.amount && (*primary.time==step || second.amount)) {
            stable=second.amount!=0;
            return 0;
        }
        stable=false;
        if(*h.reserve==port && *reserve.time==step) return 0;
        if(first.amount) {
            replace(h.base+h.capacity,{key,amount});
            *reserve.time=step;
            *h.reserve=port;
        } else {
            replace(h.base+port,{key,amount});
            *primary.time=step;
        }
        *g.cells[e.to].flow->count+=amount;
        awaken(e.to,true);
        ++c.edits;
        return amount;
    }
    // Check every outgoing peer before a junction mutates its first slot.
    // A transport can append at most one new packet: the new tail starts
    // at zero and spacing is positive. No later turn here can resize it.
    FP_INLINE bool prepare(const Node& n,const Cell& row,int key) const noexcept {
        if(!plain(key)) return false;
        auto proof=row.gate;
        for(int k=n.start;k<n.end;++k) {
            auto& e=b.exits[k];
            if(e.to>=0) {
                if(!canSend(e,key)) return false;
                if(!accepts(e.to)) return false;
            } else {
#if defined(CSL_VAULT_NATIVE)
                // Dry-check all external outputs for every possible product
                // before crediting a single receiver. A store can only reduce
                // free capacity. These rows cannot change receiver identity.
                if(vault && (flags&External) && machine_in(*this,k,key,1,true)>=0) {
                    if(proof) proof=(proof->reserved&256)?proof+1:nullptr;
                    continue;
                }
#endif
                if(!(flags&External) || !proof) return false;
                if((proof->reserved&255)?!device(*proof):!closed(g,*proof,key+1)) return false;
                proof=(proof->reserved&256)?proof+1:nullptr;
            }
        }
        return true;
    }
    FP_INLINE bool drain(int i,const Node& n,Junction& h,int pos,Cargo value) noexcept {
        int count=n.end-n.start;
        int original=value.amount;
        bool stable=(g.rest&2)!=0 && *h.lastOut>=0;
        int nextOut=*h.lastOut;
        bool gate=false;
        int key=0;
        for(int k=0;k<count && value.amount;k++) {
            if(++nextOut>=count) nextOut=0;
            auto& e=b.exits[n.start+nextOut];
            if(e.to>=0) {
                int given=putLine(e.to,value.key,(std::min)(value.amount,cap),stable);
                value.amount-=given;
            } else {
#if defined(CSL_VAULT_NATIVE)
                if(vault) {
                    int given=machine_in(*this,n.start+nextOut,value.key,(std::min)(value.amount,cap));
                    if(given>=0) {
                        stable=false;
                        value.amount-=given;
                        continue;
                    }
                }
#endif
                auto proof=g.cells[i].gate;
                for(int j=n.start;j<n.start+nextOut;++j) if(b.exits[j].to<0) ++proof;
                if(proof->reserved&255) gate=true;
                else key=value.key+1;
            }
        }
        *h.lastOut=nextOut;
        int delta=original-value.amount;
        if(!delta) {
            if(stable) g.modes[i]=(key<<3)|(gate?7:4);
            ++c.held;
            return false;
        }
        awaken(i);
        *g.cells[i].flow->count-=delta;
        replace(pos,value);
        ++c.release;
        return !value.amount;
    }
#if defined(CSL_VAULT_NETWORK)
    // A single plain lot that fits the very next outlet cannot visit a
    // later one. In particular, a later foreign port is not a reason to
    // fall back to the host. Prove complete acceptance before touching
    // either cursor. The general path still handles split shipments.
    bool firstOutlet(int i,const Node& n,Junction& h,int slot,Cargo value) noexcept {
        int last=*h.lastIn;
        bool connected=false;
        for(int k=0;k<h.count;++k) {
            if(++last>=h.count) last=0;
            if(h.base+b.order[h.first+last]==slot) { connected=true; break; }
        }
        if(!connected) return false;
        int nextOut=*h.lastOut+1;
        if(nextOut>=n.end-n.start) nextOut=0;
        int j=n.start+nextOut;
        auto& e=b.exits[j];
        int amount=value.amount,key=value.key;
        if(e.to>=0) {
            if(!canSend(e,key) || !accepts(e.to)) return false;
            auto& flow=*g.cells[e.to].flow;
            int maximum=(std::min)(flow.limit,*b.proto[key].maximum);
            if(amount>maximum) return false;
            if(*flow.count) {
                auto tail=read(flow,at(flow,*flow.count-1));
                int pos=load<int>(g.cells[e.to].left,g.delta[Origin]);
                if(tail.rel+pos<flow.spacing &&
                   (tail.product!=key || (tail.bits&64) || (tail.bits&3)+amount>maximum))
                    return false;
            }
            bool stable=false;
            if(!putLine(e.to,key,amount,stable)) return false;
        } else {
            if(!vault || !(flags&External) || machine_in(*this,j,key,amount,true)!=amount) return false;
            // No callback or peer mutation can separate the preflight
            // from this commit. Store reset and source accounting run once.
            if(machine_in(*this,j,key,amount)<=0) return false;
        }
        *h.lastIn=last;
        *h.lastOut=nextOut;
        *g.cells[i].flow->count=0;
        awaken(i);
        replace(slot,{-2,0});
        ++c.release;
        ++*full;
        return true;
    }
#endif
    bool junction(int i,const Node& n,const Cell& cell) noexcept {
        if(!(flags&ToLine) || !cell.flow || !n.hub || !intact(*n.hub) || n.end==n.start) return false;
        auto& h=*n.hub;
        if(*h.lastIn< -1 || *h.lastIn>=h.count || *h.lastOut< -1 || *h.lastOut>=n.end-n.start ||
           *h.reserve< -1 || *h.reserve>=h.capacity || *cell.flow->count<=0) return false;
        const int spare=h.base+h.capacity;
#if defined(CSL_VAULT_NETWORK)
        int only=-1;
        Cargo candidate{};
#endif
        int seen=-1;
        std::int64_t sum=0;
        for(int k=h.base;k<=spare;++k) {
            Cargo value=pile(b.slots[k]);
            if(k==spare && (value.amount!=0)!=(*h.reserve>=0)) return false;
            if(value.amount<0 || (value.amount && !plain(value.key))) return false;
            sum+=value.amount;
            if(value.amount && seen!=value.key) {
#if defined(CSL_VAULT_NETWORK)
                if(single && value.amount==*cell.flow->count && value.amount<=cap && *h.reserve<0) {
                    candidate=value;
                    only=k;
                    continue;
                }
#endif
                if(!prepare(n,cell,value.key)) return false;
                seen=value.key;
            }
        }
        if(sum!=*cell.flow->count) return false;
#if defined(CSL_VAULT_NETWORK)
        if(only>=0) {
            ++*single;
            if(firstOutlet(i,n,h,only,candidate)) return true;
            if(!prepare(n,cell,candidate.key)) return false;
        }
#endif
        int last=*h.lastIn,retry=-1;
        for(int k=0;k<h.count;++k) {
            if(++last>=h.count) last=0;
            int port=b.order[h.first+last],pos=h.base+port;
            auto current=pile(b.slots[pos]);
            if(!current.amount) continue;
            if(!drain(i,n,h,pos,current)) return true;
            if(*h.reserve==port) {
                replace(pos,pile(b.slots[spare]));
                *b.slots[pos].time=*b.slots[spare].time;
                replace(spare,{-2,0});
                *h.reserve=-1;
                retry=pos;
            }
            *h.lastIn=last;
        }
        if(retry>=0) drain(i,n,h,retry,pile(b.slots[retry]));
        return true;
    }

    FP_INLINE void advance(int i,Cell& row,Flow& f,bool glide) noexcept {
        auto d=g.delta;
        if(g.latched) g.latched[i]=0;
        int pos=load<int>(row.left,d[Origin])+1;
        store<int>(row.left,d[Origin],pos);
        ++c.advance;
        if(!glide) return;
        int room=32766-pos;
        if(b.up[i]) {
            auto last=read(f,at(f,*f.count-1));
            int entry=f.spacing-pos-last.rel;
            if(entry>=0 && (last.bits&3)>=f.limit) {
                if(!entry) awaken(i);
                else room=(std::min)(room,entry-1);
            }
        }
        if(!(g.rest&4) || *f.recent) return;
        room=(std::min)(room,f.stop-pos-read(f,*f.head).rel);
        if(room>0) g.modes[i]=-((room<<3)|f.kind);
    }
    bool close(int i,Cell& row,Flow& f,Line& l) noexcept {
        int n=*f.count;
        int k=(*l.gap>=1 && *l.gap<n)?*l.gap:1;
        bool tight=true;
        for(;k<n;++k) {
            int off=at(f,k);
            auto slot=read(f,off);
            if(slot.bits&128) continue;
            int distance=read(f,at(f,k-1)).rel-slot.rel-f.spacing;
            if(distance<=0) {
                if(!distance) {
                    slot.bits|=128;
                    set(f,off,slot);
                }
                tight=false;
                continue;
            }
            if(distance==1) {
                slot.rel=(i16)(slot.rel+1);
                slot.bits|=128;
                set(f,off,slot);
                ++k;
            }
            *l.gap=k;
            awaken(i);
            bool shift=k<n/2;
            for(int j=shift?k-1:k;shift?j>=0:j<n;j+=shift?-1:1) {
                int idx=at(f,j);
                auto packet=read(f,idx);
                packet.rel=(i16)(packet.rel+(shift?-1:1));
                set(f,idx,packet);
            }
            if(shift) advance(i,row,f,false);
            ++c.repair;
            return true;
        }
        *l.packed=(u8)tight;
        return false;
    }
    bool belt(int i,const Node& n,Cell& row) noexcept {
        if(!(flags&Travel) || !row.left || !row.flow || !n.line) return false;
        auto& l=*n.line;
        auto& f=*row.flow;
        if(!f.kind || *l.queue!=l.queueId || !valid(f) || !f.recent || *l.gone || !*l.enabled ||
           *l.state!=3 || (f.kind==1?*l.power!=0:!*l.tolerance)) return false;
        auto d=g.delta;
        int pos=load<int>(row.left,d[Origin]);
        if(pos>=32766 || pos< -65536) return false;
        auto ticks=load<u32>(row.left,0);
        if(ticks==1) return false;
        int count=*f.count;
        bool low=false;
        int balance=0,need=0;
        if(count && f.kind==2) {
            if(!row.stored || *row.meter!=row.expectedMeter) return false;
            balance=load<int>(row.stored,0);
            need=load<int>(row.stored,d[Required]);
            low=balance<need;
            if(!low && (load<i32>(row.stored,d[Unpaid]) || load<u32>(row.stored,d[Notification]))) return false;
        }
        bool pop=false,fly=false,stable=true;
        int sent=0,proof=0,blocked=0;
        if(count) {
            auto head=read(f,*f.head);
            if(head.rel+pos<f.stop) fly=true;
            else {
                if(!(flags&Repack) && !*l.packed) return false;
                if(n.start!=n.end) {
                    int key=head.product;
                    int qty=head.bits&3;
                    if((head.bits&64) || !qty || !plain(key)) return false;
                    auto& e=b.exits[n.start];
                    if(e.to>=0) {
                        if(!canSend(e,key)) return false;
                        auto& target=b.nodes[e.to];
                        if(target.hub) {
                            if(!(flags&ToHub) || !intact(*target.hub) || !g.cells[e.to].flow) return false;
                            sent=putHub(e,key,(std::min)(qty,cap),stable);
                            if(sent<0) return false;
                        } else {
                            if(!(flags&ToLine) || !accepts(e.to)) return false;
                            sent=putLine(e.to,key,(std::min)(qty,cap),stable);
                        }
                    } else {
                        if(!(flags&External)) return false;
#if defined(CSL_VAULT_NATIVE)
                        if(vault &&
#if defined(CSL_VAULT_DOCKS)
                           !(row.gate && (row.gate->reserved&255) && device(*row.gate)) &&
#endif
                           (sent=machine_in(*this,n.start,key,(std::min)(qty,cap)))>=0) {
#if defined(CSL_VAULT_NETWORK)
                            if(cache && !sent && !row.gate) proof=key+1;
                            else
#endif
                            stable=false;
                        } else
#endif
                        {
                        if(!row.gate) return false;
                        sent=0;
                        if(row.gate->reserved&255) {
                            if(!device(*row.gate)) return false;
                            blocked=4;
                        } else {
                            proof=key+1;
                            if(!closed(g,*row.gate,proof)) return false;
                        }
                        }
                    }
                    if(sent) {
                        awaken(i);
                        if(sent==qty) pop=true;
                        else {
                            head.bits=(u8)(head.bits-sent);
                            set(f,*f.head,head);
                        }
                    }
                }
            }
        }

        // From this point every guard has succeeded. Never expose a partial
        // store or account the sending row twice by falling back mid-action.
        if(*l.recent && step>=(int)((u32)*l.arrival+(u32)l.delay)) {
            *l.recent=0;
            *l.arrival=0;
            *l.previous={};
        }
        bool moving=false;
        if(!count) {
            if((g.rest&1) && !*l.recent) g.modes[i]=1;
        } else if(fly) {
            advance(i,row,f,true);
            moving=true;
        } else if(pop) {
            int index=*f.head;
            if(l.delay>0 && (b.exits[n.start].to<0 || b.nodes[b.exits[n.start].to].hub)) {
                *l.previous=read(f,index);
                *l.arrival=step;
                *l.recent=1;
            }
            set(f,index,Packet{});
            *const_cast<int*>(f.head)=next(f,index);
            --*f.count;
            ++*l.version;
            *l.gap=(int)((u32)*l.gap-1u);
            ++c.patches;
            if(*f.count && pos+read(f,*f.head).rel<f.stop) advance(i,row,f,true);
            moving=true;
        } else if(!*l.packed && close(i,row,f,l)) moving=true;
        else {
            ++c.held;
            if((g.rest&1) && stable && *l.packed && !*l.recent)
                g.modes[i]=(proof<<3)|blocked|f.kind;
        }
        if(count && f.kind==2) {
            store<u8>(row.left,d[Low],(u8)low);
            if(moving && !low) {
                store<u32>(row.stored,0,(u32)balance-(u32)need);
                store<u8>(row.stored,d[Paid],1);
                store<u32>(row.stored,d[Ledger],load<u32>(row.stored,d[Ledger])+(u32)need);
                ++g.stats.spent;
            }
            ++g.stats.power;
        }
        if(moving) store<u32>(row.left,d[Moved],load<u32>(row.left,d[Moved])+1u);
        store<u8>(row.left,d[Moving],(u8)moving);
        const int category=d[moving?MonthA:MonthB];
        store<u16>(row.left,category,(u16)(load<u16>(row.left,category)+1));
        store<u32>(row.left,0,ticks-1u);
        return true;
    }
    void halt(int index,int tail) noexcept {
        auto& r=g.cells[index];
        auto& n=b.nodes[index];
        int slot=0;
        if(g.modes[index]==0) {
            bool external=false;
            for(int k=n.start;k<n.end;++k) if(b.exits[k].to<0) external=true;
            slot=external?(r.gate?((r.gate->reserved&255)?3:2):1):0;
        } else {
            slot=g.modes[index]<=4?4:(r.gate?((r.gate->reserved&255)?7:6):5);
        }
        if(!r.left) slot+=8;
        ++c.breaks[slot]; c.tails[slot]+=tail;
    }
    FP_INLINE bool service(int index) noexcept {
        if(g.modes[index]!=0) return false;
        auto& node=b.nodes[index];
        auto& row=g.cells[index];
        if(!row.gate
#if defined(CSL_VAULT_NETWORK)
           && !single
#endif
#if defined(CSL_VAULT_NATIVE) && !defined(CSL_VAULT_PLANES)
           && !vault
#endif
        ) {
            // Unknown outbound peers must run their real callbacks. Avoid
            // probing every underlying packet before falling back to them.
            for(int k=node.start;k<node.end;++k) if(b.exits[k].to<0) {
#if defined(CSL_VAULT_PLANES)
                if(receivers && receivers[k]) continue;
#endif
                return false;
            }
        }
        if(node.line) {
            if(!belt(index,node,row)) return false;
            ++c.belts;
        } else {
            if(!junction(index,node,row)) return false;
            ++c.hubs;
        }
        ++c.active;
        return true;
    }
};
}
TP_EXPORT int at_abi(int node,int line,int junction,int slot,int proto,int edge,int board,int count) noexcept {
    using namespace flux_atlas;
    return node==sizeof(Node) && line==sizeof(Line) && junction==sizeof(Junction) && slot==sizeof(Slot)
        && proto==sizeof(Proto) && edge==sizeof(Edge) && board==sizeof(Board) && count==sizeof(Counters)?0x4892:0;
}
TP_EXPORT int at_run(flux_pass::Window* w,int position,int sent) noexcept {
    using namespace flux_atlas;
#if defined(CSL_VAULT_NETWORK)
    std::unique_lock<std::mutex> lock(ticker.mutex,std::defer_lock);
    if(w && (w->flags&Ticker::Enabled)) lock.lock();
#endif
    if(!w || !w->graph || !(w->flags&32)) return tp_pump(w,position,sent);
    Board* board=nullptr;
    std::memcpy(&board,reinterpret_cast<const u8*>(w)+sizeof(Window),sizeof(board));
    if(!board || board->size!=w->graph->size || board->used || board->transfer<=0 || !(board->flags&Travel))
        return tp_pump(w,position,sent);
    const int flags=board->flags,step=board->stamp,cap=board->transfer;
    Walk walk{*board,*w->graph,*board->tally,step,cap,flags};
#if defined(CSL_VAULT_NETWORK)
    if((w->flags&131072) && !connect_network(walk,*w)) { ++w->mismatch; return position; }
#if defined(CSL_MILL_BOOK)
    ShipScope offers(walk);
#endif
#endif
    ++walk.c.steps;
    int i=position;
    for(;;) {
        const int before=w->lanes;
        i=tp_pump(w,i,sent);
        sent+=w->lanes-before;
        if(i>=w->size || w->mismatch) return i;
#if defined(CSL_VAULT_NETWORK)
        const int stopped=w->rows[i].type;
        if(walk.vault && ((!stopped && w->actual[i]==w->owners[i] && deliver_queue(walk,i)) ||
           ((stopped==11 || stopped==12) && deliver_dock(walk,i)))) {
            if(++i>=w->size) return i;
            continue;
        }
#endif
        if((w->rows[i].type&7)!=1) return i;
        // tp_pump checked every owner in this range up to its exclusive
        // end. There is no callback between that check and these stores.
        const int end=w->rows[i].end;
        if(i>=end || end>w->size || sent<0 || sent>board->size-(end-i)) return i;
        do {
#if defined(CSL_VAULT_NETWORK)
            const auto prior=w->graph->modes[sent];
            const bool resume=prior>4 && walk.vault;
            const bool cached=resume && walk.cache && retry_network(walk,sent,prior);
            if(resume && !cached) w->graph->modes[sent]=0;
            if(!cached)
#endif
            if(!walk.service(sent)) {
#if defined(CSL_VAULT_NETWORK)
                if(prior>4 && walk.vault) w->graph->modes[sent]=prior;
#endif
                if(flags&128) walk.halt(sent,end-i);
                return i;
            }
            ++sent; ++i; ++w->lanes;
            if(i<end) {
                int next=fp_pump(w->graph,sent,sent+(end-i),w->flags);
                w->lanes+=next-sent;
                i+=next-sent;
                sent=next;
            }
        } while(i<end);
        ++w->runs;
        if(i>=w->size) return i;
    }
}
