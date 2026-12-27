// Ordered, closed-domain logistics replay. No game process or game DLL involved.
#include <algorithm>
#include <chrono>
#include <cstdint>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <map>
#include <numeric>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>
#ifdef _OPENMP
#include <omp.h>
#endif

using namespace std;
using Clock=chrono::steady_clock;
static void check(bool ok, const string& msg) { if(!ok) throw runtime_error(msg); }
static vector<string> split(const string& s,char sep) {
    vector<string> v;
    if(s.empty()) return v;
    size_t first=0;
    for(;;) {
        auto k=s.find(sep,first);
        v.push_back(s.substr(first,k-first));
        if(k==string::npos) return v;
        first=k+1;
    }
}
static vector<int> nums(const string& s,char sep=':') {
    vector<int> a;
    for(auto &x:split(s,sep)) a.push_back(stoi(x));
    return a;
}
struct Packet {
    int product=0, pos=0;
    int amount=0, limit=3;
    bool mixed=false, tight=false;
    // Optional concrete member identities. The source uses a 16-bit
    // ProductSlimId. Unresolved or old six-column captures stay opaque.
    static constexpr uint16_t unknown=UINT16_MAX;
    uint16_t member[3]={unknown,unknown,unknown};
    bool resolved() const {
        if(!mixed || amount<=0 || amount>3) return false;
        for(int i=0;i<amount;++i) if(member[i]==unknown) return false;
        return true;
    }
    void decode(const vector<int>& fields) {
        if(!mixed || fields.size()<10 || fields[6]!=1) return;
        for(int i=0;i<3 && i<amount;++i)
            if(fields[i+7]>=0 && fields[i+7]<unknown) member[i]=uint16_t(fields[i+7]);
    }
    void trim(int n) {
        amount=n;
        if(mixed) for(int i=n;i<3;++i) member[i]=unknown;
    }
    void drop(int n) {
        if(mixed && n) {
            for(int i=n;i<amount;++i) member[i-n]=member[i];
            trim(amount-n);
        } else amount-=n;
    }
    int append(const Packet& p,int cap) {
        if(product!=p.product || amount>=cap || mixed!=p.mixed) return 0;
        if(mixed && (!resolved() || !p.resolved())) return 0;
        if(mixed) cap=min(cap,3);
        int n=min(p.amount,cap-amount);
        if(mixed) for(int i=0;i<n;++i) member[amount+i]=p.member[i];
        amount+=n;
        return n;
    }
    // pos is the insertion step on hubs, relative position on belts.
    bool operator==(const Packet&) const = default;
};
struct Link {
    int to=-1,port=-1;
    int endpoint=-1; // original ID retained even for unmodeled receivers
};
struct BoundaryFeed {
    virtual int reply(int from,Link dst,const Packet& offer,int tick)=0;
    virtual ~BoundaryFeed()=default;
};
struct Row {
    int id=0,order=0;
    bool hub=false,on=true,allow=true;
    int out=0,nout=0,in=0,nin=0,start=0,capacity=0;
    int spacing=1,end=0,limit=3;
};
struct State {
    int head=0,size=0,origin=0,next=-1;
    bool packed=false;
    int input=-1,output=-1,spare=-1,stored=0;
    Packet reserve{};
    bool operator==(const State&) const = default;
};
struct Data {
    vector<Packet> cells;
    vector<State> state;
    bool operator==(const Data&) const = default;
};
struct alignas(64) Counters {
    long long accepted=0, units=0, merged=0, boundary=0, mixed=0, pushed=0, moved=0, reserves=0;
    void add(const Counters& b) {
        accepted+=b.accepted; units+=b.units; merged+=b.merged; boundary+=b.boundary;
        mixed+=b.mixed; pushed+=b.pushed; moved+=b.moved; reserves+=b.reserves;
    }
    bool operator==(const Counters&) const = default;
};
struct World {
    vector<Row> rows;
    vector<Link> links;
    vector<int> inputs;
    Data data;
    bool legacy=false;
    bool extended=false;
    // Only active in an ordered replay. Closed-domain benchmarks and
    // parallel plans must never share an event reader.
    BoundaryFeed* feed=nullptr;
    // Optional per-row write flags. A single component worker owns each byte,
    // including writes received from upstream rows, until the step barrier.
    vector<unsigned char> changed;
    void mark(int i) {
        if(!changed.empty()) changed[i]=1;
    }

    Packet& at(const Row& r,int i) { return data.cells[r.start+i]; }
    Packet& belt(const Row& r,const State& s,int i) {
        i+=s.head;
        return at(r,i<r.capacity ? i : i-r.capacity);
    }
    void load(istream& file) {
        string line;
        check(bool(getline(file,line)),"Missing CSV header.");
        legacy=line.find("positions")!=string::npos;
        check(legacy||line.find("targets,inputs,items,params,reserve")!=string::npos,"Unexpected CSV.");
        map<int,int> ids;
        int last=-1;
        while(getline(file,line)) {
            if(!line.empty()&&line.back()=='\r') line.pop_back();
            if(line.empty()) continue;
            auto f=split(line,',');
            check(f.size()==9,"Expected nine columns.");
            if(f[2]=="E") continue;
            check(f[2]=="T"||f[2]=="Z","Unexpected type.");
            Row r;
            State s;
            r.order=stoi(f[0]); r.id=stoi(f[1]); r.hub=f[2]=="Z"; r.on=stoi(f[legacy?8:3])!=0;
            check(r.order>last && !ids.count(r.id),"Duplicate or unordered entity.");
            last=r.order;
            ids[r.id]=int(rows.size());
            r.out=int(links.size());
            for(auto& edge:split(f[legacy?3:4],'|')) {
                if(edge.empty()) { links.push_back({}); ++r.nout; continue; }
                auto v=nums(edge);
                links.push_back({v.at(0), legacy?-1:v.at(1)});
                ++r.nout;
            }
            if(!r.hub) {
                check(r.nout<=1,"Multiple belt outputs.");
                if(legacy) { r.spacing=stoi(f[5]); r.end=stoi(f[6]); r.limit=stoi(f[7]); }
                else {
                    auto v=nums(f[7]);
                    r.spacing=v.at(0); r.end=v.at(1); r.limit=v.at(2); r.allow=v.at(3)!=0;
                    s.next=v.at(4); s.packed=v.at(5)!=0;
                }
                check(r.spacing>=1 && r.limit>0 && r.end<=65536,"Invalid belt geometry.");
                r.start=int(data.cells.size());
                for(auto& item:split(f[legacy?4:6],'|')) {
                    auto v=nums(item);
                    Packet p{v.at(2),v.at(0),v.at(1),legacy?3:v.at(4),
                             !legacy&&v.at(3)!=0, v.size()>5&&v[5]!=0};
                    check(p.amount>0&&p.limit>=1 && p.amount<=3,"Invalid packet.");
                    if(v.size()>6) { p.decode(v); extended=true; }
                    data.cells.push_back(p);
                    ++s.size;
                }
                r.capacity=max(s.size+2,max(0,r.end)/r.spacing+3);
                data.cells.resize(r.start+r.capacity);
            }
            rows.push_back(r);
            data.state.push_back(s);
            if(r.hub) {
                if(legacy) deferred.emplace_back();
                else deferred.push_back({f[5],f[6],f[7],f[8]});
            }
        }
        check(!rows.empty(),"Empty graph.");
        vector<int> ports(rows.size());
        for(auto& e:links) {
            e.endpoint=e.to;
            auto i=ids.find(e.to);
            e.to=i==ids.end() ? -1 : i->second;
            if(e.to<0 || !rows[e.to].hub) continue;
            if(legacy) e.port=ports[e.to]++;
            check(e.port>=0 && e.port<256,"Invalid incoming hub port.");
            ports[e.to]=max(ports[e.to],e.port+1);
        }
        int j=0;
        for(int i=0;i<int(rows.size());++i) {
            auto& r=rows[i]; auto& s=data.state[i];
            if(!r.hub) continue;
            auto& info=deferred[j++];
            vector<int> connected;
            r.capacity=ports[i];
            if(legacy) {
                connected.resize(ports[i]); iota(connected.begin(),connected.end(),0);
            } else {
                auto v=nums(info[2]);
                s.input=v.at(0); s.output=v.at(1);
                check(s.input>=-1 && s.output>=-1,"Invalid rotation.");
                for(auto& each:split(info[0],'|')) connected.push_back(nums(each).at(0));
                for(auto& item:split(info[1],'|')) r.capacity=max(r.capacity,nums(item).at(0)+1);
            }
            r.in=int(inputs.size());
            for(int p:connected) { check(p>=0,"Invalid port."); inputs.push_back(p); ++r.nin; r.capacity=max(r.capacity,p+1); }
            check(r.capacity<=256,"Invalid hub size.");
            r.start=int(data.cells.size()); data.cells.resize(r.start+r.capacity);
            if(legacy) continue;
            auto pile=[&](const string& x) {
                auto v=nums(x);
                int p=v.at(0);
                check((v.size()==6||v.size()==10) && p>=0 && p<r.capacity && v.at(1)>=0,"Invalid pile.");
                s.stored+=v[1];
                Packet item{v[2],v.at(5)?-1:-2,v[1],v.at(4),v.at(3)!=0,false};
                if(v.size()>6) { item.decode(v); extended=true; }
                return pair<int,Packet>{p,item};
            };
            for(auto& item:split(info[1],'|')) {
                auto [port,p]=pile(item); at(r,port)=p;
            }
            if(!info[3].empty()) {
                auto [port,p]=pile(info[3]); s.spare=port; s.reserve=p;
            }
        }
        deferred.clear();
    }
    vector<vector<string>> deferred;

    // Plain piles use at most one arrival per physical input per step.
    // A prior-step backlog may use one shared reserve, never a second.
    int offer(int from,Link dst,Packet p,int tick,Counters& c) {
        if(dst.to<0 || dst.to==from) {
            if(feed && dst.to<0 && from>=0 && (!p.mixed || p.resolved())) {
                // The game presents a mixed pile as contiguous runs of
                // identical concrete products. A partial reply ends the send.
                int total=0;
                while(total<p.amount) {
                    Packet request=p;
                    if(p.mixed) {
                        request.product=p.member[total]; request.amount=1;
                        while(total+request.amount<p.amount &&
                              p.member[total+request.amount]==request.product) ++request.amount;
                    }
                    int accepted=feed->reply(from,dst,request,tick);
                    if(accepted<0 || accepted>request.amount) throw runtime_error("Invalid boundary reply.");
                    total+=accepted;
                    if(accepted!=request.amount) break;
                }
                if(total) { mark(from); return total; }
            }
            ++c.boundary; return 0;
        }
        if(p.mixed && !p.resolved()) { ++c.mixed; return 0; }
        const Row& r=rows[dst.to]; State& s=data.state[dst.to];
        // Transport.CanReceiveProducts requires IsFullyConnected. The
        // offer proves an input exists. An absent output vetoes receipt,
        // even on an enabled belt that can still advance existing cargo.
        if(!r.on || (!r.hub && r.nout==0)) return 0;
        int given=0;
        if(r.hub) {
            auto& cell=at(r,dst.port);
            p.pos=tick; p.tight=false;
            if(cell.amount && cell.pos==tick) {
                if(!p.mixed) return 0;
                given=cell.append(p,p.limit);
            } else if(s.spare==dst.port && s.reserve.pos==tick) {
                if(!p.mixed) return 0;
                given=s.reserve.append(p,p.limit);
            } else if(!cell.amount) { cell=p; given=p.amount; }
            else if(!s.reserve.amount) { s.spare=dst.port; s.reserve=p; ++c.reserves; given=p.amount; }
            else return 0;
            if(!given) return 0;
            s.stored+=given;
        } else {
            int cap=min(p.limit,r.limit);
            if(s.size && !r.allow && belt(r,s,0).product!=p.product) return 0;
            int gap=1;
            if(s.size) {
                auto& tail=belt(r,s,s.size-1);
                gap=tail.pos+s.origin-r.spacing;
                if(gap<0) {
                    given=tail.append(p,cap);
                    if(!given) return 0;
                    ++c.merged;
                }
            }
            if(gap>=0) {
                if(s.size>=r.capacity) throw runtime_error("Queue capacity invariant.");
                given=min(cap,p.amount);
                p.trim(given); p.pos=-s.origin; p.tight=gap==0;
                if(gap!=0) {
                    if(s.packed) s.next=s.size;
                    s.packed=false;
                }
                belt(r,s,s.size)=p;
                ++s.size; ++c.pushed;
            }
        }
        if(from>=0) mark(from);
        mark(dst.to);
        ++c.accepted; c.units+=given;
        return given;
    }
    void line(int i,int tick,Counters& c) {
        auto& r=rows[i]; auto& s=data.state[i];
        if(!s.size) return;
        auto& p=belt(r,s,0);
        if(s.origin+p.pos<r.end) { ++s.origin; ++c.moved; return; }
        if(r.nout) p.drop(offer(i,links[r.out],p,tick,c));
        if(!p.amount) {
            p={};
            if(++s.head==r.capacity) s.head=0;
            --s.size; --s.next;
            if(s.size && s.origin+belt(r,s,0).pos<r.end) ++s.origin;
            ++c.moved; return;
        }
        if(s.packed) return;
        bool all=true;
        int k=s.next>=1 && s.next<s.size ? s.next : 1;
        for(;k<s.size;++k) {
            auto& a=belt(r,s,k);
            if(a.tight) continue;
            int gap=belt(r,s,k-1).pos-a.pos-r.spacing;
            if(gap<=0) { if(!gap) { a.tight=true; mark(i); } all=false; continue; }
            if(gap==1) { ++a.pos; a.tight=true; ++k; }
            s.next=k;
            if(k<s.size/2) {
                for(int j=0;j<k;++j) --belt(r,s,j).pos;
                ++s.origin;
            } else {
                for(int j=k;j<s.size;++j) ++belt(r,s,j).pos;
            }
            ++c.moved; return;
        }
        s.packed=all;
    }
    void hub(int i,int tick,Counters& c) {
        auto& r=rows[i]; auto& s=data.state[i];
        if(!s.stored || !r.nout) return;
        auto drain=[&](int port) {
            auto& pile=at(r,port);
            if(pile.mixed && !pile.resolved()) { ++c.mixed; return false; }
            for(int j=0;j<r.nout && pile.amount;++j) {
                s.output=(s.output+1)%r.nout;
                int accepted=offer(i,links[r.out+s.output],pile,tick,c);
                s.stored-=accepted; pile.drop(accepted);
            }
            if(pile.amount) return false;
            pile={}; return true;
        };
        int prev=s.input,retry=-1;
        for(int k=1;k<=r.nin;++k) {
            int j=(prev+k)%r.nin, port=inputs[r.in+j];
            if(!at(r,port).amount) continue;
            if(!drain(port)) return;
            if(s.spare==port) {
                at(r,port)=s.reserve; s.reserve={}; s.spare=-1; retry=port;
            }
            s.input=j;
        }
        if(retry>=0) drain(retry);
    }
    void run(int i,int tick,Counters& c) {
        if(!changed.empty()) {
            const auto& r=rows[i];
            const auto& s=data.state[i];
            if(r.hub) {
                // Expiring the current-step flag changes observable state
                // even if the hub itself performs no transfers this tick.
                if(s.stored && !changed[i]) {
                    if(s.reserve.amount && s.reserve.pos==tick-1) mark(i);
                    for(int k=0;k<r.capacity && !changed[i];++k) {
                        const auto& cell=at(r,k);
                        if(cell.amount && cell.pos==tick-1) mark(i);
                    }
                }
                int prev=s.output;
                if(r.on) hub(i,tick,c);
                if(prev!=s.output) mark(i);
            } else if(r.on) {
#ifdef CSL_COMMIT
                // A pure translation can be submitted as one integer command.
                // Any earlier append/merge has already marked this row. Any
                // later write supersedes this command via mark(i).
                if(!changed[i] && s.size && s.origin+belt(r,s,0).pos<r.end) {
                    line(i,tick,c);
                    changed[i]=2;
                    return;
                }
#endif
                auto moves=c.moved;
                bool packed=s.packed;
                line(i,tick,c);
                if(moves!=c.moved || packed!=s.packed) mark(i);
            }
            return;
        }
        if(!rows[i].on) return;
        if(rows[i].hub) hub(i,tick,c); else line(i,tick,c);
    }
    map<int,long long> inventory() {
        map<int,long long> totals;
        int i=0;
        for(auto& r:rows) {
            auto& s=data.state[i++];
            check(s.size>=0 && s.size<=r.capacity,"Queue size.");
            int n=0;
            auto add=[&](const Packet& p) {
                check(p.amount>=0,"Negative quantity.");
                if(p.resolved()) {
                    for(int k=0;k<p.amount;++k) ++totals[p.member[k]];
                } else if(p.amount) totals[p.product]+=p.amount;
                n+=p.amount;
            };
            if(r.hub) {
                for(int j=0;j<r.capacity;++j) add(at(r,j));
                add(s.reserve); check(n==s.stored,"Hub quantity mismatch.");
            } else {
                for(int j=0;j<s.size;++j) {
                    auto& p=belt(r,s,j);
                    check(p.amount>0,"Empty belt package.");
                    add(p);
                }
            }
        }
        return totals;
    }
};

// Freeze boundary writes, so every mutable cell belongs to exactly one
// weakly connected component. A lane iterates in original dispatch order.
struct Plan {
    vector<vector<int>> lanes;
    int components=0, largest=0;
    Plan(const World& w,int workers,const vector<pair<int,int>>& coLocate={}):lanes(workers) {
        int n=int(w.rows.size());
        vector<int> root(n); iota(root.begin(),root.end(),0);
        auto find=[&](int i) {
            while(root[i]!=i) { root[i]=root[root[i]]; i=root[i]; }
            return i;
        };
        for(int i=0;i<n;++i) {
            auto& r=w.rows[i];
            for(int j=0;j<r.nout;++j) {
                int to=w.links[r.out+j].to;
                if(to>=0) root[find(to)]=find(i);
            }
        }
        vector<int> size(n),order;
        for(auto [a,b]:coLocate) root[find(a)]=find(b);
        for(int i=0;i<n;++i) if(!size[find(i)]++) order.push_back(find(i));
        sort(order.begin(),order.end(),[&](int a,int b){ return size[a]>size[b]; });
        components=int(order.size()); largest=size[order.front()];
        vector<int> work(workers),lane(n);
        for(int comp:order) {
            int l=int(min_element(work.begin(),work.end())-work.begin());
            lane[comp]=l; work[l]+=size[comp];
        }
        for(int i=0;i<n;++i) lanes[lane[find(i)]].push_back(i);
    }
};

struct Result { Counters stats; double ms=0; };
static Result simulate(World& w,const Plan& plan,int ticks,int tick0=0) {
    int n=int(plan.lanes.size());
    vector<Counters> counters(n);
    auto start=Clock::now();
    if(n==1) {
        for(int t=tick0;t<tick0+ticks;++t)
            for(int j=0;j<int(w.rows.size());++j) w.run(j,t,counters[0]);
    } else {
#ifdef _OPENMP
        // Required barrier at every simulated step. Worker worklists and
        // ownership are persistent, no worker allocates or reorders commits.
        #pragma omp parallel num_threads(n)
        {
            for(int t=tick0;t<tick0+ticks;++t) {
                #pragma omp for schedule(static,1)
                for(int lane=0;lane<n;++lane) {
                    for(int j:plan.lanes[lane]) w.run(j,t,counters[lane]);
                }
            }
        }
#else
        throw runtime_error("This build has no OpenMP runtime.");
#endif
    }
    Result result;
    result.ms=chrono::duration<double,milli>(Clock::now()-start).count()/ticks;
    for(auto& c:counters) result.stats.add(c);
    return result;
}

// Adjacent capture comparison. Ignore physical ring wrapping and simulated
// origins; compare absolute physical positions and expose all differences.
struct Difference {
    string field;
    int actual=0, expected=0, index=-1;
    int ours=0, game=0;
    bool stock=false, positions=false, flags=false;
    void compare(const char* key,int a,int b,int idx=-1) {
        if(a==b) return;
        if(field.empty()) { field=key; actual=a; expected=b; index=idx; }
    }
    void packet(Packet a,Packet b,int idx,bool hub,int now) {
        ours+=a.amount; game+=b.amount;
        bool unequal=a.amount!=b.amount || a.product!=b.product || a.mixed!=b.mixed;
        stock|=unequal;
        compare("quantity",a.amount,b.amount,idx);
        compare("product",a.product,b.product,idx);
        compare("mixed",a.mixed,b.mixed,idx);
        if(a.mixed && b.mixed) for(int k=0;k<3;++k) {
            compare("member",a.member[k],b.member[k],idx);
            if(a.member[k]!=b.member[k]) stock=true;
        }
        if(a.amount && b.amount) {
            if(hub) {
                compare("fresh",a.pos==now,b.pos==-1,idx);
                flags|=(a.pos==now)!=(b.pos==-1);
            } else {
                compare("absolute_position",a.pos,b.pos,idx);
                compare("tight",a.tight,b.tight,idx);
                positions|=a.pos!=b.pos; flags|=a.tight!=b.tight;
            }
        }
    }
};
static Difference diff(World& w,int i,World& game,int j,int now) {
    Difference d;
    auto& a=w.rows[i]; auto& b=game.rows[j];
    auto& p=w.data.state[i]; auto& q=game.data.state[j];
    d.compare("type",a.hub,b.hub);
    if(a.hub!=b.hub) return d;
    d.compare("enabled",a.on,b.on);
    if(!a.hub) {
        d.compare("count",p.size,q.size);
        for(int k=0;k<max(p.size,q.size);++k) {
            Packet l=k<p.size ? w.belt(a,p,k):Packet{};
            Packet r=k<q.size ? game.belt(b,q,k):Packet{};
            l.pos+=p.origin; r.pos+=q.origin;
            d.packet(l,r,k,false,now);
        }
        d.compare("first_movable",p.next,q.next);
        d.compare("packed",p.packed,q.packed);
        d.flags|=p.next!=q.next||p.packed!=q.packed;
    } else {
        for(int k=0;k<max(a.capacity,b.capacity);++k)
            d.packet(k<a.capacity ? w.at(a,k):Packet{},k<b.capacity ? game.at(b,k):Packet{},k,true,now);
        d.packet(p.reserve,q.reserve,-2,true,now);
        d.compare("reserve_port",p.spare,q.spare);
        d.compare("input_cursor",p.input,q.input);
        d.compare("output_cursor",p.output,q.output);
        d.flags|=p.spare!=q.spare || p.input!=q.input || p.output!=q.output;
    }
    return d;
}
struct Coverage {
    int all=0, bad=0, live=0, wrongLive=0, stock=0, pos=0, flags=0;
    long long absolute=0, net=0;
    void add(const Difference& d,bool changed) {
        ++all;
        if(changed) ++live;
        if(!d.field.empty()) {
            ++bad; wrongLive+=changed;
            stock+=d.stock; pos+=d.positions; flags+=d.flags;
            absolute+=abs(d.ours-d.game); net+=d.ours-d.game;
        }
    }
    void report(const string& label) const {
        cout<<label<<" checked="<<all<<" mismatch="<<bad<<" changed="<<live<<" mismatch_changed="<<wrongLive
            <<" stock="<<stock<<" position="<<pos<<" flags="<<flags<<" abs_quantity="<<absolute<<" net="<<net<<'\n';
    }
};
static void adjacent(World& seed,World& next,ostream* csv=nullptr) {
    check(!seed.legacy && !next.legacy,"Need two detailed snapshots.");
    auto w=seed;
    const auto initial=seed.inventory();
    next.inventory();
    auto stats=simulate(w,Plan(w,1),1).stats;
    check(w.inventory()==initial,"Closed world conservation.");
    auto parallel=seed;
    auto pstats=simulate(parallel,Plan(seed,8),1).stats;
    check(parallel.data==w.data&&stats==pstats,"Adjacent parallel disagreement.");
    map<int,int> lookup;
    for(int j=0;j<int(next.rows.size());++j) lookup.emplace(next.rows[j].id,j);
    int n=int(w.rows.size()), missing=0;
    vector<int> incoming(n),external(n),mixed(n),group(n);
    iota(group.begin(),group.end(),0);
    auto root=[&](int i) {
        while(group[i]!=i) { group[i]=group[group[i]]; i=group[i]; }
        return i;
    };
    for(int i=0;i<n;++i) {
        auto& r=w.rows[i];
        auto& s=seed.data.state[i];
        for(int j=0;j<r.nout;++j) {
            int q=w.links[r.out+j].to;
            if(q<0 || q==i) external[i]=1;
            else { ++incoming[q]; group[root(i)]=root(q); }
        }
        for(int j=0;j<r.capacity;++j) mixed[i]|=int(seed.at(r,j).mixed);
        mixed[i]|=int(s.reserve.mixed);
    }
    vector<int> touched(n);
    for(int i=0;i<n;++i) {
        auto& r=w.rows[i];
        external[i]|=incoming[i]<(r.hub?r.nin:1);
        touched[root(i)]|=external[i]||mixed[i];
    }
    cout<<"adjacent steps=1 internal_transfers="<<stats.accepted<<" units="<<stats.units
        <<" external_refusals="<<stats.boundary<<" mixed_refusals="<<stats.mixed<<" parallel=PASS\n";
    if(csv) *csv<<"order,id,type,domain,game_changed,mismatch,first_field,index,sim,game,sim_units,game_units,stock,positions,flags\n";
    map<string,Coverage> buckets;
    map<string,int> first,fields;
    for(int i=0;i<n;++i) {
        auto& r=w.rows[i];
        auto key=lookup.find(r.id);
        if(key==lookup.end()) { ++missing; continue; }
        int j=key->second;
        auto d=diff(w,i,next,j,0);
        bool changed=!diff(seed,i,next,j,-1).field.empty();
        string scope=external[i]?"boundary":mixed[i]?"mixed":touched[root(i)]?"interior":"closed";
        string kind=r.hub?"Z":"T";
        buckets["all"].add(d,changed);
        buckets[kind].add(d,changed);
        buckets[scope].add(d,changed);
        if(!d.field.empty()) ++fields[d.field];
        if(!d.field.empty() && first[scope]++==0)
            cout<<"first_"<<scope<<" order="<<r.order<<" id="<<r.id<<" type="<<kind
                <<" field="<<d.field<<" index="<<d.index<<" sim="<<d.actual<<" game="<<d.expected<<'\n';
        if(csv) *csv<<r.order<<','<<r.id<<','<<kind<<','<<scope<<','<<changed<<','<<!d.field.empty()
            <<','<<d.field<<','<<d.index<<','<<d.actual<<','<<d.expected<<','<<d.ours<<','<<d.game<<','
            <<d.stock<<','<<d.positions<<','<<d.flags<<'\n';
    }
    for(auto& kv:buckets) kv.second.report(kv.first);
    cout<<"first_field_counts";
    for(auto& kv:fields) cout<<" "<<kv.first<<"="<<kv.second;
    cout<<'\n';
    cout<<"missing="<<missing<<" added="<<next.rows.size()-buckets["all"].all
        <<" modeled_fields_match="<<((missing==0 && !buckets["all"].bad && next.rows.size()==size_t(n))?"yes":"no")<<'\n';
}

static void tests() {
    // Ordinary cargo arriving at an empty junction reaches the next belt
    // and becomes movable in the same step. An old pile may use a reserve.
    string header="order,id,type,enabled,targets,inputs,items,params,reserve\n";
    istringstream cases(header+
        "0,1,T,1,2:3,,2:3:8:0:3:0,2:2:3:1:-1:0,\n"
        "1,2,Z,1,3:0|4:0,3,3:2:5:0:3:0,-1:-1,\n"
        "2,3,T,1,99:0,,,2:8:3:1:-1:0,\n"
        "3,4,T,1,99:0,,,2:8:3:1:-1:0,\n"
        "4,5,T,1,6:0,,2:3:7:0:3:0,2:2:3:1:-1:0,\n"
        "5,6,T,1,99:0,,0:1:7:0:3:0,2:5:3:1:-1:0,\n"
        "6,7,T,1,6:0,,2:3:7:1:3:0,2:2:3:1:-1:0,\n"
        "7,8,T,1,,,5:2:5:0:3:0|2:1:5:0:3:0|0:1:5:0:3:0,2:5:3:1:-1:0,\n"
        "8,9,T,1,10:1,,2:3:3:0:3:0,2:2:3:1:-1:0,\n"
        "9,10,Z,1,88:0,1,1:1:9:0:3:1,-1:-1,\n"
        "10,11,T,1,12:0,,2:1:9:0:3:0,2:2:3:1:-1:0,\n"
        "11,12,T,1,99:0,,2:3:9:0:3:0,2:2:3:1:-1:0,\n"
        "12,13,T,1,14:0,,2:3:8:0:3:0,2:2:3:1:-1:0,\n"
        "13,14,T,1,,,,2:8:3:1:-1:0,\n");
    World w; w.load(cases);
    w.at(w.rows[9],1).pos=0; // extra synthetic arrival within the next simulated tick
    auto counts=w.inventory();
    Plan serial(w,1);
    auto c=simulate(w,serial,1).stats;
    auto& s=w.data.state;
    check(s[0].size==0 && s[1].stored==0 && s[1].output==1 && c.reserves==1,"Reserve delivery.");
    check(w.at(w.rows[2],0).product==5 && w.at(w.rows[3],0).product==8 &&
          s[2].origin==1 && s[3].origin==1,"Ordered forwarding.");
    check(w.at(w.rows[4],0).amount==1 && w.at(w.rows[5],0).amount==3 && c.merged==1,"Tail merge.");
    check(s[6].size==1 && c.mixed==1,"Mixed guard.");
    check(w.at(w.rows[7],1).pos==3 && w.at(w.rows[7],2).pos==1 && s[7].next==2,"Gap close.");
    check(s[8].size==1 && s[9].stored==1 && s[9].spare==-1,"Same-step plain input veto.");
    check(s[11].size==2 && w.at(w.rows[11],1).tight,"Exact spacing.");
    check(s[12].size==1 && s[13].size==0,"An enabled belt without output cannot receive.");
    check(w.inventory()==counts,"Mass after one step.");
    auto copy=w;
    Plan multi(copy,4);
    for(int i=1;i<=120;++i) {
        auto expected=simulate(w,serial,1,i);
        auto actual=simulate(copy,multi,1,i);
        check(w.data==copy.data && expected.stats==actual.stats && w.inventory()==counts,"Per-step mismatch.");
    }
    istringstream inp(header+
        "0,41,T,1,42:0,,1:2:9:0:3:0,2:1:3:1:-1:0,\n"
        "1,42,Z,1,99:0,0,0:1:8:0:3:1,-1:-1,\n");
    istringstream out(header+
        "0,41,T,1,42:0,,,2:1:3:1:-2:0,\n"
        "1,42,Z,1,99:0,0,0:1:8:0:3:0,-1:0,0:2:9:0:3:1\n");
    World before,after;
    before.load(inp); after.load(out);
    simulate(before,Plan(before,1),1);
    for(int j=0;j<2;++j) check(diff(before,j,after,j,0).field.empty(),"Adjacent fixture.");
    ++after.data.state[1].reserve.amount;
    check(diff(before,1,after,1,0).field=="quantity","Adjacent mismatch location.");
    cout<<"PASS ordered delivery, reserve, rotation, gap, partial merge, mixed, same-step veto, product mass and parallel checkpoints\n";
}

static double median(vector<double> a) {
    sort(a.begin(),a.end()); return a[a.size()/2];
}
static void bench(World& w,int ticks,int repetitions) {
    Data seed=w.data;
    auto inventory=w.inventory();
    int lines=0,packages=0,buffered=0,external=0,mixed=0;
    for(int i=0;i<int(w.rows.size());++i) {
        auto& r=w.rows[i]; auto& s=w.data.state[i];
        if(!r.hub) { ++lines; packages+=s.size; }
        else buffered+=s.stored;
    }
    for(auto& e:w.links) if(e.to<0) ++external;
    for(auto& p:w.data.cells) mixed+=p.mixed;
    cout<<fixed<<setprecision(5);
    cout<<"schema="<<(w.legacy?"legacy-inferred":"detailed")<<" belts="<<lines
        <<" hubs="<<w.rows.size()-lines<<" packets="<<packages<<" hub_units="<<buffered
        <<" boundary_edges="<<external<<" mixed_cells="<<mixed<<" products="<<inventory.size()
        <<" ticks="<<ticks<<" repetitions="<<repetitions<<'\n';
    const int workerCounts[]={1,2,4,8};
    vector<Plan> plans;
    for(int n:workerCounts) plans.emplace_back(w,n);
    cout<<"components="<<plans[0].components<<" largest="<<plans[0].largest<<'\n';
    auto oracle=w;
    // Per-step differential on the first 24, and exact full end-state for
    // every measured run. Checks and copying are outside the clock.
    for(int i=0;i<min(24,ticks);++i) {
        auto x=simulate(oracle,plans.front(),1,i);
        auto y=simulate(w,plans.back(),1,i);
        check(x.stats==y.stats && w.data==oracle.data && w.inventory()==inventory,"Parallel checkpoint.");
    }
    oracle.data=seed;
    auto ref=simulate(oracle,plans[0],ticks).stats;
    check(oracle.inventory()==inventory,"Final inventory.");
    vector<vector<double>> timings(plans.size());
    for(int i=0;i<repetitions;++i) for(int k=0;k<int(plans.size());++k) {
        int a=(i+k)%int(plans.size());
        w.data=seed;
        auto out=simulate(w,plans[a],ticks);
        check(out.stats==ref && w.data==oracle.data,"Final state disagreement.");
        timings[a].push_back(out.ms);
    }
    for(int k=0;k<int(plans.size());++k) {
        cout<<"workers="<<workerCounts[k]<<" step_ms="<<median(timings[k])<<" min="
            <<*min_element(timings[k].begin(),timings[k].end())<<" max="<<*max_element(timings[k].begin(),timings[k].end())<<'\n';
    }
    cout<<"accepted="<<ref.accepted<<" units="<<ref.units<<" pushed="<<ref.pushed<<" merged="<<ref.merged
        <<" reserves="<<ref.reserves<<" moved="<<ref.moved<<" boundary_veto="<<ref.boundary
        <<" mixed_veto="<<ref.mixed<<" per_product_conservation=PASS state=PASS\n";
    w.data=seed;
    for(int i=0;i<ticks;) {
        int n=min(16,ticks-i);
        auto c=simulate(w,plans.front(),n,i).stats;
        cout<<"steps="<<i<<'-'<<(i+n-1)<<" units="<<c.units<<" moved="<<c.moved<<'\n';
        i+=n;
    }
    // Benchmark only memory traffic for a double copy of the dense payload.
    // No claims about Mono extraction, object writes or interop time.
    vector<double> costs;
    Data scratch=seed, replica=seed;
    for(int r=0;r<repetitions;++r) {
        auto t=Clock::now();
        for(int i=0;i<ticks;++i) {
            scratch=(i%2 ? seed : w.data);
            replica=scratch;
            volatile int guard=replica.state[i%replica.state.size()].origin;
            (void)guard;
        }
        costs.push_back(chrono::duration<double,milli>(Clock::now()-t).count()/ticks);
    }
    check(replica==(ticks%2 ? w.data : seed),"Copy check.");
    cout<<"dynamic_bytes="<<seed.state.size()*sizeof(State)+seed.cells.size()*sizeof(Packet)
        <<" double_copy_ms="<<median(costs)<<'\n';
}

#include "Frontier.h"
#include "Journal.h"
#include "OrderedReplay.h"

#ifdef CSL_COMMIT
#include "Commit.h"
#else
int main(int argc,char** argv) {
    try {
#ifdef _OPENMP
        omp_set_dynamic(0);
#endif
        if(argc==2 && string(argv[1])=="--test") { tests(); ordered::tests(); return 0; }
        if(argc>=2 && (string(argv[1])=="--events" || string(argv[1])=="--series"))
            return ordered::command(argc,argv);
        if((argc==4 || argc==5) && string(argv[1])=="--journal") {
            ifstream a(argv[2]), b(argv[3]);
            World seed,next; seed.load(a); next.load(b);
            check(!seed.extended && !next.extended,"Journal format lacks mixed-member fields.");
            journalBench(seed,next,argc==5 ? argv[4] : "");
            recordBench(seed);
            return 0;
        }
        if(argc==4 && (string(argv[1])=="--frontier" || string(argv[1])=="--adaptive" || string(argv[1])=="--fused")) {
            ifstream a(argv[2]), b(argv[3]);
            World seed,next; seed.load(a); next.load(b);
            frontier(seed,next,string(argv[1])!="--frontier",string(argv[1])=="--fused");
            return 0;
        }
        if((argc==4 || argc==5) && string(argv[1])=="--compare") {
            ifstream a(argv[2]), b(argv[3]);
            World seed,next; seed.load(a); next.load(b);
            ofstream csv;
            if(argc==5) { csv.open(argv[4]); check(csv.good(),"Cannot write diagnostics."); }
            adjacent(seed,next,argc==5 ? &csv : nullptr);
            return 0;
        }
        check(argc>=2,"usage: csl_core input.csv [steps] [repeats] or --test or --compare before.csv after.csv [report.csv]");
        int n=argc>2?stoi(argv[2]):96, r=argc>3?stoi(argv[3]):5;
        check(n>0&&n<=10000 && r>0&&r<=100,"Invalid steps/repeats.");
        ifstream input(argv[1]); check(input.good(),"Cannot open CSV.");
        World w; w.load(input); bench(w,n,r);
    } catch(const exception& ex) { cerr<<"ERROR "<<ex.what()<<'\n'; return 1; }
    return 0;
}
#endif
