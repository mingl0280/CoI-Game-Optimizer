// Live single-owner path. The external sender and power callbacks execute
// only on the game thread. Internal transfers and queue mechanics stay in
// compact native state. Ordered receipts and source deltas repair the game
// objects before the next managed observer. No per-row interop calls.
#include <climits>
#define main flux_legacy_entry
#include "../CoreNative/main.cpp"
#undef main
namespace live {
using Callback=int(__cdecl*)(int,int,int,int,int,int);
struct Input {
    const int* data;
    int n;
    int read() { if(n--<=0) throw runtime_error("Truncated state"); return *data++; }
    int bound(int limit) { int v=read(); if(v<0 || v>limit) throw runtime_error("Bad field "+to_string(v)+" limit "+to_string(limit)+" remaining "+to_string(n)); return v; }
    Packet packet() {
        Packet p;
        p.product=read(); p.amount=read(); p.limit=read(); p.pos=read(); p.tight=read()!=0;
        for(auto& m:p.member) m=uint16_t(read());
        p.mixed=p.member[0]!=Packet::unknown;
        if(p.amount<0 || p.amount>0xffffff || (p.mixed&&!p.resolved())) throw runtime_error("Invalid packet");
        return p;
    }
};
struct Endpoint { int to,port,slot; };
enum Flags { Accept=1, Power=2, Clearing=4, TooLong=8, Stock=16, AlwaysRuns=32, Agenda=64 };
// A waiting transmitter wakes when *any* queue in its proof changes.
// Its power check and accounting never sleep. External machine promises
// have a separate invalidation path, reread at the precise source cursor.
enum Wait { Active=0, Rest=1, Tolerant=2, Strict=3, IdleHub=4 };
struct Ticket { int order, mode=Active, first=-1; };
struct Watch { int from,next; };
struct Engine : World, BoundaryFeed {
    vector<int> flags,placeholder,capacity;
    vector<Endpoint> targets;
    vector<Ticket> tickets;
    vector<Watch> watches;
    int* base;
    const volatile int* refused=nullptr;
    int stride=0;
    int maxWords,used=0,cursor=0,tick=-1,position=-1,transferLimit;
    bool first=true,failed=false,advancing=false;
    Callback action;
    Counters operations;
    Engine(Input& in,int* tape,int n,Callback cb):base(tape),maxWords(n),action(cb) {
        if(in.read()!=201) throw runtime_error("ABI");
        transferLimit=in.bound(0xffffff);
        if(!transferLimit) throw runtime_error("Invalid transfer limit");
        int products=in.bound(65536);
        for(int i=0;i<products;++i) { placeholder.push_back(in.read()); capacity.push_back(in.read()); }
        int count=in.bound(1000000);
        for(int i=0;i<count;++i) {
            Row r; State s;
            r.id=in.read(); r.order=in.read(); r.hub=in.read()!=0; r.on=in.read()!=0;
            flags.push_back(in.read());
            r.out=int(links.size()); r.nout=in.bound(256);
            for(int k=0;k<r.nout;++k) {
                int target=in.read(),port=in.bound(255);
                if(target>=count || target==i) throw runtime_error("Bad endpoint");
                links.push_back({-1,port,int(targets.size())});
                targets.push_back({target,port,k});
            }
            r.start=int(data.cells.size());
            if(r.hub) {
                r.in=int(inputs.size()); r.nin=in.bound(256);
                for(int k=0;k<r.nin;++k) inputs.push_back(in.bound(255));
                s.input=in.read(); s.output=in.read(); s.spare=in.read();
                s.reserve=in.packet(); s.stored=s.reserve.amount;
                r.capacity=in.bound(256);
                for(int k=0;k<r.capacity;++k) {
                    auto p=in.packet(); s.stored+=p.amount; data.cells.push_back(p);
                }
                for(int k=0;k<r.nin;++k)
                    if(inputs[r.in+k]>=r.capacity) throw runtime_error("Bad input");
                if(s.input< -1 || s.output< -1 || (s.reserve.amount && (s.spare<0 || s.spare>=r.capacity)))
                    throw runtime_error("Invalid rotation");
            } else {
                if(r.nout>1) throw runtime_error("Bad belt");
                r.spacing=in.bound(65536); r.end=in.read(); r.limit=in.bound(3);
                if(!r.spacing || r.end>65536 || !r.limit) throw runtime_error("Belt geometry");
                r.allow=in.read()!=0; s.next=in.read(); s.packed=in.read()!=0;
                s.origin=in.read(); s.size=in.bound(65536);
                for(int k=0;k<s.size;++k) data.cells.push_back(in.packet());
                r.capacity=max(s.size+4,max(0,r.end)/r.spacing+5);
                data.cells.resize(r.start+r.capacity);
            }
            rows.push_back(r);
            data.state.push_back(s);
        }
        for(auto e:targets) if(e.to>=0 && rows[e.to].hub && e.port>=rows[e.to].capacity)
            throw runtime_error("Bad destination");
        if(in.n!=0) throw runtime_error("Unused words");
        if(count && (flags[0]&Agenda)) {
            tickets.reserve(count);
            watches.reserve(targets.size());
            for(auto& row:rows) tickets.push_back({row.order});
            for(int i=0;i<count;++i) {
                auto& row=rows[i];
                for(int j=0;j<row.nout;++j) {
                    int to=targets[row.out+j].to;
                    if(to<0) continue;
                    auto& root=tickets[to].first;
                    watches.push_back({i,root});
                    root=int(watches.size())-1;
                }
            }
        }
        feed=this;
    }
    void word(int v) {
        if(used>=maxWords) throw runtime_error("Full tape");
        base[used++]=v;
    }
    void pile(const Packet& p) {
        word(p.amount); word(p.product);
        for(auto member:p.member) word(member==Packet::unknown?-1:member);
    }
    int invoke(int from,int port,int product,int q,int gate) {
        int count=used;
        used=0;
        int result=action(count,from,port,product,q,gate);
        if(result<0) throw runtime_error("Managed callback failed");
        return result;
    }
    bool gate(int i,int port) {
        if(i<0 || i>=int(rows.size())) throw runtime_error("Unowned row");
        auto& r=rows[i]; auto& s=data.state[i];
        if(!r.hub) {
            if(!s.size) return true;
            auto& last=belt(r,s,s.size-1);
            return last.pos+s.origin>=r.spacing || last.amount<r.limit;
        }
        if(port<0 || port>=r.capacity) throw runtime_error("Bad port");
        auto& slot=at(r,port);
        if(!slot.amount) return true;
        if(slot.pos==tick) return slot.mixed && slot.amount<min(3,slot.limit);
        return !s.reserve.amount || (s.spare==port && s.reserve.pos==tick && s.reserve.mixed &&
                                      s.reserve.amount<min(3,s.reserve.limit));
    }
    void wake(int i) {
        if(tickets.empty()) return;
        auto& item=tickets[i];
        item.mode=Active;
        for(int k=item.first;k>=0;k=watches[k].next) tickets[watches[k].from].mode=Active;
    }
    bool sealed(Endpoint e) {
        // A same-step zipper slot can be closed today yet use the empty
        // reserve next step. Never cache that transient rejection.
        return e.to>=0 && (!rows[e.to].hub || data.state[e.to].reserve.amount>0) && !gate(e.to,e.port);
    }
    int classify(int i) {
        auto& row=rows[i];
        auto& s=data.state[i];
        if(!row.on) return Active;
        if(row.hub) {
            if(!s.stored || !row.nout) return IdleHub;
            // An unsuccessful complete rotation is a no-op only after
            // the stock cursor has left its initial sentinel.
            if(s.output<0 || s.output>=row.nout) return Active;
            for(int j=0;j<row.nout;++j)
                if(!sealed(targets[row.out+j])) return Active;
            return IdleHub;
        }
        if(!s.size) return Rest;
        if(!s.packed) return Active;
        const auto& head=belt(row,s,0);
        if(s.origin+head.pos<row.end) return Active;
        int mode=Rest;
        if(flags[i]&Power) {
            if(!(flags[i]&Stock)) return Active;
            mode=(flags[i]&AlwaysRuns)?Tolerant:Strict;
        }
        if(!row.nout) return mode;
        auto end=targets[row.out];
        if(end.to>=0) return sealed(end)?mode:Active;
        // A strict CanConsume(false) can emit a notification. Require the
        // normal callback before querying an external proof in that case.
        if(!refused || mode==Strict || head.mixed || head.product<0 || head.product>=65536) return Active;
        int key=head.product+1;
        return refused[i*stride]==key?(key<<3)|mode:Active;
    }
    bool resting(int i) {
        auto& mode=tickets[i].mode;
        if(mode>=8 && refused[i*stride]!=(mode>>3)) mode=Active;
        if(mode==Active) mode=classify(i);
        if(mode==Active) return false;
        if(mode!=IdleHub) word(-((i<<3)|(mode&7)));
        return true;
    }
    int receive(int i,int port,int product,int quantity,int limit,int category,int categoryLimit,
                int source=-1,int slot=-1) {
        if(i<0 || i>=int(rows.size()) || product<0 || product>=int(capacity.size()))
            throw runtime_error("Invalid input");
        if(!(flags[i]&Accept) || quantity<=0) return 0;
        int offered=quantity;
        if(source>=0) quantity=min(quantity,transferLimit);
        auto& r=rows[i];
        if(r.hub && (port<0 || port>=r.capacity)) throw runtime_error("Invalid port");
        Packet p{product,0,quantity,limit,false,false};
        if(category>=0) {
            p.product=category; p.limit=categoryLimit; p.mixed=true;
            p.amount=min(3,quantity);
            fill_n(p.member,p.amount,uint16_t(product));
        }
        int saved=r.nout;
        if(!r.hub && !saved) r.nout=1; // explicit CanReceiveProducts is authoritative
        int accepted=World::offer(-1,{i,port},p,tick,operations);
        r.nout=saved;
        if(accepted) {
            wake(i);
            // Apply exactly once via the original receiver. Its sequence,
            // colour, actual pile members and reservation timers are retained.
            word(1); word(i); word(port); word(product); word(offered); word(accepted); word(source); word(slot);
        }
        return accepted;
    }
    int reply(int from,Link dst,const Packet& p,int) override {
        auto end=targets[dst.endpoint];
        bool checkGate=first;
        first=false;
        if(end.to<0) {
            // A proof is valid only for this source port, product and
            // immediate cursor. Host callbacks can invalidate it mid-step.
            if(refused && refused[from*stride+end.slot]==p.product+1) return 0;
            return invoke(from,end.slot,p.product,p.amount,checkGate?1:0);
        }
        if(checkGate && !gate(end.to,end.port)) return 0;
        if(p.product<0 || p.product>=int(capacity.size())) throw runtime_error("Unknown product");
        int id=placeholder[p.product];
        return receive(end.to,end.port,p.product,p.amount,capacity[p.product],id,id<0?0:capacity[id],from,end.slot);
    }
    void runBelt(int i) {
        auto& r=rows[i]; auto& s=data.state[i];
        if(!r.on) { word(2); word(i); return; }
        // Prepare first: on power or a machine callback the observer must
        // already see the expired exit animation and cleared movement flag.
        word(3); word(i);
        bool allowed=s.size>0 && !(flags[i]&Clearing);
        if(allowed && (flags[i]&Power)) {
            if(flags[i]&AlwaysRuns) {
                // Low power cannot stop this belt. The actual decision is
                // made in order on the managed side before applying movement.
                word(11); word(i);
            } else {
                if((flags[i]&Stock) && s.packed && s.origin+belt(r,s,0).pos>=r.end) {
                    // Closed internal gate + no gap leaves no motion or
                    // external call, regardless of the power decision.
                    const auto out=r.nout?targets[r.out]:Endpoint{-1,0,0};
                    if(!r.nout || (out.to>=0 && !gate(out.to,out.port))) {
                        word(12); word(i); return;
                    }
                }
                if(!invoke(i,-1,0,0,0)) { word(4); word(i); return; }
            }
        }
        if(!allowed || (flags[i]&TooLong)) { word(5); word(i); return; }
        auto previous=operations.moved;
        int head=s.head,origin=s.origin,quantity=belt(r,s,0).amount;
        bool contact=s.origin+belt(r,s,0).pos>=r.end;
        bool packed=s.packed;
        first=true;
        World::line(i,tick,operations);
        bool popped=head!=s.head;
        bool moved=operations.moved!=previous;
        bool detail=contact && !popped && (!packed || quantity!=belt(r,s,0).amount);
        if(moved || detail || popped) wake(i);
        if(s.origin>=32767) {
            for(int k=0;k<s.size;++k) {
                auto& p=belt(r,s,k);
                p.pos=int16_t(p.pos+s.origin);
            }
            s.origin=0;
        }
        if(popped) { word(6); word(i); }
        if(detail) {
            word(7); word(i); word(s.origin); word(s.next); word(s.packed); word(s.size);
            for(int k=0;k<s.size;++k) {
                auto& p=belt(r,s,k);
                word(p.pos); word(p.tight); pile(p);
            }
        } else if(origin!=s.origin) { word(8); word(i); }
        word(moved?9:5); word(i);
    }
    void runHub(int i) {
        auto& r=rows[i]; auto& s=data.state[i];
        if(!r.on || !s.stored || !r.nout) return;
        int old=s.stored,prev=s.input,priorOutput=s.output,retry=-1;
        auto drain=[&](int port) {
            Packet p=at(r,port);
            for(int j=0;j<r.nout && p.amount;++j) {
                s.output=(s.output+1)%r.nout;
                first=true;
                int accepted=World::offer(i,links[r.out+s.output],p,tick,operations);
                p.drop(accepted);
            }
            s.stored-=at(r,port).amount-p.amount;
            at(r,port)=p.amount?p:Packet{};
            return !p.amount;
        };
        bool blocked=false;
        for(int k=1;k<=r.nin;++k) {
            int j=(prev+k)%r.nin,port=inputs[r.in+j];
            if(!at(r,port).amount) continue;
            if(!drain(port)) { blocked=true; break; }
            if(s.spare==port) {
                at(r,port)=s.reserve; s.reserve={}; s.spare=-1; retry=port;
            }
            s.input=j;
        }
        if(!blocked && retry>=0) drain(retry);
        if(old==s.stored && priorOutput==s.output) return;
        wake(i);
        word(10); word(i); word(s.input); word(s.output); word(s.stored); word(retry);
        // Existing timers survive empty slots. Only promotion from reserve
        // replaces a timer. Inputs and reserve creation use real receivers.
        for(int j=0;j<r.capacity;++j) pile(at(r,j));
    }
    int advance(int until) {
        if(failed || position>until || advancing) throw runtime_error("Bad range");
        advancing=true;
        if(tickets.empty()) {
            while(cursor<int(rows.size()) && rows[cursor].order<until) {
                if(rows[cursor].hub) runHub(cursor); else runBelt(cursor);
                ++cursor;
            }
        } else while(cursor<int(tickets.size()) && tickets[cursor].order<until) {
            if(!resting(cursor)) {
                if(rows[cursor].hub) runHub(cursor); else runBelt(cursor);
            }
            ++cursor;
        }
        advancing=false;
        position=until;
        int n=used; used=0; return n;
    }
};
}
#define API extern "C" __declspec(dllexport)
using live::Engine;
thread_local std::string detail;
API const char* fr_error() noexcept { return detail.c_str(); }
API Engine* fr_create(const int* data,int count,int* tape,int n,live::Callback cb) noexcept {
    if(!data || !tape || !cb || count<3 || n<1) return nullptr;
    try { live::Input input{data,count}; return new Engine(input,tape,n,cb); }
    catch(const std::exception& ex) { detail=ex.what(); return nullptr; }
    catch(...) { return nullptr; }
}
API void fr_free(Engine* e) noexcept { delete e; }
API int fr_refusals(Engine* e,const int* values,int stride) noexcept {
    if(!e || !values || stride<1 || stride>256 || e->refused || e->tick>=0 || e->failed || e->advancing) return -1;
    for(auto& r:e->rows) if(r.nout>stride) return -1;
    e->refused=values;
    e->stride=stride;
    return 1;
}
API int fr_begin(Engine* e,int tick) noexcept {
    if(!e || e->failed || e->advancing || (e->tick>=0 && (e->cursor!=int(e->rows.size()) || tick!=e->tick+1))) return -1;
    e->tick=tick; e->cursor=e->used=0; e->position=-1; return 1;
}
API int fr_advance(Engine* e,int until) noexcept {
    if(!e || e->failed) return -1;
    try { return e->advance(until); }
    catch(const std::exception& ex) { detail=ex.what(); e->failed=true; return -1; }
    catch(...) { e->failed=true; return -1; }
}
API int fr_receive(Engine* e,int i,int port,int product,int quantity,int limit,int category,int cap,int* given) noexcept {
    if(!e || e->failed || !given || e->used) return -1;
    try {
        *given=e->receive(i,port,product,quantity,limit,category,cap);
        int n=e->used; e->used=0; return n;
    } catch(...) { e->failed=true; return -1; }
}
API int fr_gate(Engine* e,int i,int port) noexcept {
    if(!e || e->failed) return -1;
    try { return e->gate(i,port)?1:0; } catch(...) { e->failed=true; return -1; }
}
