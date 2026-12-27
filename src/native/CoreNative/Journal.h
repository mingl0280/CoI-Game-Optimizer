// Offline benchmark for transferring authoritative observations to a persistent
// World. Frame layout matches Validation/CoreDelta.py. Both endpoints are
// already native. The oracle supplies every correction, including interior
// knock-on effects. This does not simulate the external endpoints!
#include <cstring>
struct Journal {
    using Bytes=vector<unsigned char>;
    Bytes buf;
    vector<int> indices;
    int shifts=0;
    int observed=-1;
    size_t cursor=0;

    // Each world may have a different physical origin, ring head and current
    // timestamp. Imported snapshots mark current arrivals as -1.
    static int delta(World& a,World& b,int i,int now,int seen=-1) {
        auto& r=a.rows[i]; auto& q=b.rows[i];
        auto& s=a.data.state[i]; auto& t=b.data.state[i];
        if(r.hub) {
            auto equal=[now,seen](const Packet& x,const Packet& y) {
                return !x.amount && !y.amount ? true :
                    x.amount==y.amount && x.product==y.product && x.limit==y.limit &&
                    x.mixed==y.mixed && (x.pos==now)==(y.pos==seen);
            };
            if(s.stored!=t.stored || s.input!=t.input || s.output!=t.output ||
               s.spare!=t.spare || !equal(s.reserve,t.reserve)) return 2;
            for(int j=0;j<r.capacity;++j)
                if(!equal(a.at(r,j),b.at(q,j))) return 2;
            return 0;
        }
        if(s.size!=t.size || s.packed!=t.packed || s.next!=t.next) return 2;
        int shift=0;
        for(int j=0;j<s.size;++j) {
            auto& x=a.belt(r,s,j); auto& y=b.belt(q,t,j);
            if(x.product!=y.product || x.amount!=y.amount || x.mixed!=y.mixed ||
               x.tight!=y.tight || x.limit!=y.limit) return 2;
            int d=y.pos+t.origin-x.pos-s.origin;
            if(j==0) shift=d;
            if(d!=shift || d<0 || d>1) return 2;
        }
        return shift;
    }

    void word(int n) {
        static_assert(sizeof(int)==4);
        // Each replacement reserves its full range before writing payload.
        memcpy(buf.data()+cursor,&n,4);
        cursor+=4;
    }
    void pile(int port,const Packet& p) {
        word(port); word(p.amount); word(p.product); word(p.mixed); word(p.limit); word(p.pos==observed);
    }
    void replace(World& b,int i) {
        auto& r=b.rows[i]; auto& s=b.data.state[i];
        if(!r.hub) {
            buf.resize(cursor+36+24*size_t(s.size));
            word(6); word(r.spacing); word(r.end); word(r.limit); word(r.allow); word(s.next); word(s.packed);
            word(s.size*6);
            for(int j=0;j<s.size;++j) {
                auto& p=b.belt(r,s,j);
                word(p.pos+s.origin); word(p.amount); word(p.product); word(p.mixed); word(p.limit); word(p.tight);
            }
            word(0);
        } else {
            int count=0;
            for(int j=0;j<r.capacity;++j) if(b.at(r,j).amount) ++count;
            buf.resize(cursor+20+24*(size_t(count)+(s.reserve.amount?1:0)));
            word(2); word(s.input); word(s.output);
            word(6*count);
            for(int j=0;j<r.capacity;++j) if(b.at(r,j).amount) pile(j,b.at(r,j));
            word(s.reserve.amount ? 6 : 0);
            if(s.reserve.amount) pile(s.spare,s.reserve);
        }
    }
    void encode(World& a,World& b,int now,const vector<int>* known=nullptr) {
        buf.resize(4); cursor=4; indices.clear(); shifts=0;
        int n=int(known?known->size():a.rows.size());
        for(int k=0;k<n;++k) {
            int i=known ? (*known)[k] : k;
            int kind=delta(a,b,i,now,observed);
            if(!kind) continue;
            indices.push_back(i);
            buf.resize(cursor+5);
            word(i); buf[cursor++]=static_cast<unsigned char>(kind);
            if(kind==1) ++shifts; else replace(b,i);
        }
        if(cursor!=buf.size()) throw runtime_error("Encoder size mismatch.");
        int len=int(buf.size())-4;
        memcpy(buf.data(),&len,4);
    }

    // Internal trusted frames only. On error discard the entire offline world.
    void apply(World& w,int now) const {
        size_t pos=0;
        auto get=[&]() {
            if(buf.size()-pos<4) throw runtime_error("Truncated delta.");
            int x; memcpy(&x,buf.data()+pos,4); pos+=4;
            return x;
        };
        if(get()!=int(buf.size())-4) throw runtime_error("Frame length.");
        int last=-1;
        while(pos<buf.size()) {
            int i=get();
            if(i<=last || i>=int(w.rows.size()) || pos>=buf.size()) throw runtime_error("Delta index.");
            last=i;
            auto& r=w.rows[i]; auto& s=w.data.state[i];
            int op=buf[pos++];
            if(op==1 && !r.hub) { ++s.origin; continue; }
            if(op!=2 || get()!=(r.hub?2:6)) throw runtime_error("Invalid operation.");
            s={};
            if(r.hub) {
                s.input=get(); s.output=get();
            } else {
                if(get()!=r.spacing || get()!=r.end || get()!=r.limit || get()!=int(r.allow))
                    throw runtime_error("Topology changed.");
                s.next=get(); s.packed=get()!=0;
            }
            int count=get();
            if(count<0 || count%6 || count/6>r.capacity) throw runtime_error("Packet count.");
            auto read=[&](Packet& p) {
                p.amount=get(); p.product=get(); p.mixed=get()!=0; p.limit=get();
                if(r.hub) { p.pos=get()?now:now-1; s.stored+=p.amount; }
                else p.tight=get()!=0;
            };
            if(r.hub) {
                fill_n(w.data.cells.begin()+r.start,r.capacity,Packet{});
                for(int j=0;j<count/6;++j) {
                    int idx=get();
                    if(idx<0 || idx>=r.capacity || w.at(r,idx).amount) throw runtime_error("Slot.");
                    read(w.at(r,idx));
                }
                int res=get();
                if(res==6) {
                    s.spare=get();
                    if(s.spare<0 || s.spare>=r.capacity) throw runtime_error("Reserve.");
                    read(s.reserve);
                } else if(res!=0) throw runtime_error("Reserve length.");
            } else {
                s.size=count/6;
                for(int j=0;j<s.size;++j) {
                    auto& p=w.at(r,j); p.pos=get(); read(p);
                }
                if(get()) throw runtime_error("Unexpected reserve.");
            }
        }
    }
};

static void journalBench(World& seed,World& next,const string& framePath) {
    int marker=1;
    check(*reinterpret_cast<unsigned char*>(&marker)==1,"Little endian only.");
    check(!seed.legacy && !next.legacy && seed.rows.size()==next.rows.size(),"Need a stable capture pair.");
    check(seed.inputs==next.inputs && seed.links.size()==next.links.size(),"Port count changed.");
    for(size_t j=0;j<seed.links.size();++j)
        check(seed.links[j].to==next.links[j].to&&seed.links[j].port==next.links[j].port,"Port changed.");
    for(size_t i=0;i<seed.rows.size();++i) {
        auto& a=seed.rows[i]; auto& b=next.rows[i];
        check(a.id==b.id && a.order==b.order && a.hub==b.hub && a.on==b.on &&
            a.nout==b.nout && a.nin==b.nin && a.spacing==b.spacing && a.end==b.end &&
            a.limit==b.limit && a.allow==b.allow && (a.hub ? a.capacity==b.capacity :
            next.data.state[i].size<=a.capacity),"Roster or topology changed.");
    }
    for(int predict:{0,1}) {
        auto start=seed;
        if(predict) simulate(start,Plan(start,4),1);
        int now=predict-1;
        Journal log;
        log.encode(start,next,now);
        auto known=log.indices;
        auto gold=log.buf;
        cout<<(predict?"repair_closed":"snapshot_sync")<<" rows="<<known.size()
            <<" shifts="<<log.shifts<<" bytes="<<gold.size();
        if(!predict && !framePath.empty()) {
            ifstream in(framePath,ios::binary);
            check(in.good(),"Cannot open Python frame.");
            Journal::Bytes expected((istreambuf_iterator<char>(in)),istreambuf_iterator<char>());
            check(expected==gold,"Cross-language frame mismatch.");
            cout<<" python_frame=PASS";
        }
        auto replica=start;
        vector<double> scan,patch,dirty,total;
        for(int k=0;k<34;++k) {
            replica.data=start.data;
            auto a=Clock::now();
            log.encode(replica,next,now);
            auto b=Clock::now();
            log.apply(replica,now);
            auto c=Clock::now();
            check(gold==log.buf,"Non-deterministic delta.");
            for(int i=0;i<int(next.rows.size());++i)
                check(!Journal::delta(replica,next,i,now),"Round trip.");
            auto d=Clock::now();
            log.encode(start,next,now,&known);
            auto e=Clock::now();
            check(gold==log.buf,"Dirty set failed.");
            if(k<3) continue;
            scan.push_back(chrono::duration<double,milli>(b-a).count());
            patch.push_back(chrono::duration<double,milli>(c-b).count());
            total.push_back(chrono::duration<double,milli>(c-a).count());
            dirty.push_back(chrono::duration<double,milli>(e-d).count());
        }
        auto oracle=next;
        // Compare logical state, ignoring each ring's physical representation.
        // Rebase the reference's fresh timestamps for each output comparison.
        check(replica.inventory()==oracle.inventory(),"Inventory after sync.");
        for(int k=1;k<=32;++k) {
            Counters x,y;
            for(int i=0;i<int(next.rows.size());++i) {
                replica.run(i,now+k,x);
                oracle.run(i,k-1,y);
            }
            check(x==y,"Different events after sync.");
            for(int i=0;i<int(next.rows.size());++i) {
                auto& r=oracle.rows[i];
                if(r.hub) {
                    auto normalize=[&](Packet& p){ if(p.amount) p.pos=p.pos==k-1 ? -1 : -2; };
                    for(int j=0;j<r.capacity;++j) normalize(oracle.at(r,j));
                    normalize(oracle.data.state[i].reserve);
                }
                check(!Journal::delta(replica,oracle,i,now+k),"Different state after sync.");
            }
        }
        cout<<" scan_encode_ms="<<median(scan)<<" apply_ms="<<median(patch)
            <<" scan_plus_apply_ms="<<median(total)<<" known_rows_encode_ms="<<median(dirty)
            <<" roundtrip=PASS next_closed_ticks=32\n";
    }
}

// Compare two complete native-to-native paths. Each starts from the same
// snapshot. Only the tracked variant can consult flags populated by run().
// No after-capture data or precomputed list of edits is available here.
static void recordBench(World& seed) {
    Plan plan(seed,4);
    World w=seed, replica=seed, oracle=seed;
    Journal log, exhaustive;
    vector<int> candidates;
    candidates.reserve(w.rows.size());
    vector<double> compute[2], gather[2], patch[2], total[2];
    size_t firstRows=0,firstCandidates=0,firstBytes=0;
    auto run=[&](bool track,int t,bool measured) {
        auto start=Clock::now();
        if(track) fill(w.changed.begin(),w.changed.end(),static_cast<unsigned char>(0));
        auto stats=simulate(w,plan,1,t).stats;
        auto afterTick=Clock::now();
        if(track) {
            candidates.clear();
            for(int j=0;j<int(w.changed.size());++j) if(w.changed[j]) candidates.push_back(j);
        }
        log.observed=t;
        log.encode(replica,w,-1,track?&candidates:nullptr);
        auto beforeApply=Clock::now();
        log.apply(replica,-1); // mirror uses -1/-2 for current/previous
        auto stop=Clock::now();
        if(measured) {
            compute[track].push_back(chrono::duration<double,milli>(afterTick-start).count());
            gather[track].push_back(chrono::duration<double,milli>(beforeApply-afterTick).count());
            patch[track].push_back(chrono::duration<double,milli>(stop-beforeApply).count());
            total[track].push_back(chrono::duration<double,milli>(stop-start).count());
        }
        if(t==0 && track) {
            firstRows=log.indices.size(); firstCandidates=candidates.size(); firstBytes=log.buf.size();
        }
        for(int j=0;j<int(w.rows.size());++j) if(Journal::delta(replica,w,j,-1,t))
            throw runtime_error("Mirror disagrees at step "+to_string(t)+" id "+to_string(w.rows[j].id));
        return stats;
    };
    for(int k=0;k<34;++k) {
        for(int n=0;n<2;++n) {
            bool tracked=(k+n)%2==1;
            w.data=seed.data; replica.data=seed.data;
            w.changed.resize(tracked?w.rows.size():0);
            run(tracked,0,k>=3);
            if(k==0 && n==0) exhaustive.buf=log.buf;
            check(exhaustive.buf==log.buf,"Mismatched first frames.");
        }
    }
    for(int j=0;j<2;++j) {
        cout<<(j?"write_flags":"full_scan")<<" workers=4 steps=1 repeats=31 simulate_ms="<<median(compute[j])
            <<" gather_encode_ms="<<median(gather[j])<<" apply_ms="<<median(patch[j])
            <<" end_to_end_ms="<<median(total[j])<<'\n';
    }
    cout<<"tracked_first candidates="<<firstCandidates<<" rows="<<firstRows<<" bytes="<<firstBytes<<'\n';
    w=seed; replica=seed; w.changed.resize(w.rows.size());
    auto expected=seed;
    for(int t=0;t<96;++t) {
        Counters ref;
        for(int i=0;i<int(oracle.rows.size());++i) oracle.run(i,t,ref);
        exhaustive.observed=t;
        exhaustive.encode(expected,oracle,t-1);
        auto actual=run(true,t,false);
        check(oracle.data==w.data && ref==actual && exhaustive.buf==log.buf,"Dirty frame disagreement.");
        expected.data=oracle.data;
    }
    cout<<"tracked_ticks=96 checked_each_tick=PASS byte_exact=PASS\n";
}
