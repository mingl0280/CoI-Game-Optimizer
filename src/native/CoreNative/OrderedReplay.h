// Live boundary requests, not a state-restoration journal. The simulator
// reads outbound replies. It never sees the inbound accepted-quantity column
// or the next snapshot. Those are available only to the verifier.
//
// --events seed.csv io.csv next.csv [diagnostics.csv]
// --series directory runId 8 [diagnostics.csv]
// Checks loaded T/Z behavior conditional on external interactions. It does
// not run the outside machines, grid or UI. A candidate output that never
// reached IoPortData.SendAsMuchAs in the capture is conservatively rejected.
// Not-recorded offers can therefore include valid early-gate rejections.
// State mismatch is reported as data; malformed input and broken mass
// invariants fail the command. "modeled_fields_match" excludes versions,
// global sequence IDs, power bookkeeping, timers and animation.
#include <filesystem>
#include <memory>
#include <unordered_map>

namespace ordered {
struct Event {
    char kind=0;
    int order=-1, owner=-1, peer=-1, port=-1;
    int product=0, quantity=0, reply=0, limit=0;
    int placeholder=-1, placeholderLimit=0;
    bool mixed=false, nested=false;
    int sequence=-1, sourcePort=-1;
};
struct Inputs {
    vector<Event> events;
    vector<unsigned char> stopped;
    int power=0,step=-1,unresolved=0,nested=0,direct=0,indirect=0;
};
struct Trace {
    Inputs input;
    vector<int> expected;
    vector<string> labels;
};
static Trace parse(const World& w,istream& file) {
    check(!w.legacy,"Events require a detailed capture.");
    string line;
    check(bool(getline(file,line)),"Missing IO trace.");
    if(line.starts_with("\xef\xbb\xbf")) line.erase(0,3);
    if(!line.empty() && line.back()=='\r') line.pop_back();
    const string base="order,kind,owner,peer,port,product,quantity,accepted,limit,mixed";
    check(line==base || line.starts_with(base+","),"Unexpected IO header.");
    auto names=split(line,',');
    map<string,size_t> columns;
    for(size_t i=0;i<names.size();++i) columns[names[i]]=i;
    map<int,int> index;
    for(int i=0;i<int(w.rows.size());++i) index[w.rows[i].id]=i;
    Trace trace;
    auto& x=trace.input;
    x.stopped.resize(w.rows.size());
    int seq=-1, previous=-1;
    while(getline(file,line)) {
        if(!line.empty() && line.back()=='\r') line.pop_back();
        if(line.empty()) continue;
        auto v=split(line,',');
        check(v.size()==names.size(),"Truncated IO row.");
        auto get=[&](const string& name,string otherwise) {
            return columns.count(name) && !v[columns.at(name)].empty() ? v[columns.at(name)] : otherwise;
        };
        auto number=[&](const string& name,int otherwise) {
            auto s=get(name,"");
            return s.empty()?otherwise:stoi(s);
        };
        check(v[1]=="P" || v[1]=="I" || v[1]=="O","Unknown IO kind.");
        Event e;
        e.sequence=number("seq",seq+1);
        check(e.sequence==seq+1,"Missing or reordered IO event, sequence "+to_string(e.sequence));
        seq=e.sequence;
        e.kind=v[1][0]; e.order=stoi(v[0]);
        const int step=number("step",-1);
        if(x.step==-1) x.step=step;
        check(step==x.step,"Trace spans more than one step.");
        check(e.order>=previous,"Unordered IO rows at sequence "+to_string(seq));
        previous=e.order;
        int id=stoi(v[2]);
        check(index.count(id)!=0,"Unknown T/Z owner "+to_string(id));
        e.owner=index.at(id);
        const auto& r=w.rows[e.owner];
        if(e.kind=='P') {
            check(!r.hub && r.order==e.order && !x.stopped[e.owner],"Invalid/duplicate movement gate.");
            x.stopped[e.owner]=1;
            ++x.power;
            continue;
        }
        e.peer=stoi(v[3]); e.port=stoi(v[4]); e.product=stoi(v[5]);
        e.quantity=stoi(v[6]); int observed=stoi(v[7]);
        e.limit=stoi(v[8]); e.mixed=stoi(v[9])!=0;
        e.placeholder=number("placeholderId",-1);
        e.placeholderLimit=number("placeholderLimit",0);
        const int flags=number("flags",0);
        e.nested=(flags&1)!=0;
        check((flags&24)==0,"IO hook exception or invalid amount.");
        x.unresolved+=(flags&4)!=0; x.nested+=(flags&1)!=0;
        x.direct+=(flags&2)!=0; x.indirect+=(flags&32)!=0;
        e.sourcePort=number("sourcePort",-1);
        trace.labels.push_back(get("peerKind",get(e.kind=='I'?"srcKind":"dstKind","other")));
        check(e.quantity>=0 && e.quantity<=0x00ffffff && observed>=0 && observed<=e.quantity,
            "Invalid quantity at sequence "+to_string(seq));
        if(e.kind=='O') {
            check(r.order==e.order,"Output event outside its sender's roster position.");
            e.reply=observed;
        } else if(r.hub) {
            check(e.port>=0 && e.port<r.capacity &&
                  find(w.inputs.begin()+r.in,w.inputs.begin()+r.in+r.nin,e.port)!=w.inputs.begin()+r.in+r.nin,
                  "Invalid hub input at sequence "+to_string(seq));
        }
        check(e.quantity==0 || e.limit>0,"Invalid product limit.");
        x.events.push_back(e);
        trace.expected.push_back(observed);
    }
    return trace;
}

// The two per-worker counters are intentionally aligned on separate
// cache lines, including when used in this single-threaded verifier.
#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable:4324)
#endif
struct Feed final : BoundaryFeed {
    const Inputs& events;
    World& world;
    int tick,order=-1;
    size_t cursor=0;
    int notObserved=0, mixedInputs=0;
    vector<int> transfers;
    Counters incoming,internal;
    Feed(const Inputs& e,World& w,int t):events(e),world(w),tick(t),transfers(e.events.size(),-1) {}

    void inputs() {
        while(cursor<events.events.size()) {
            auto& e=events.events[cursor];
            if(e.order!=order || e.kind!='I') break;
            Packet p{e.product,0,e.quantity,e.limit,e.mixed,false};
            if(e.mixed) {
                ++mixedInputs;
                if(e.placeholder>=0 && e.placeholderLimit>0 &&
                   e.product>=0 && e.product<Packet::unknown) {
                    p.product=e.placeholder; p.limit=e.placeholderLimit;
                    p.amount=min(3,e.quantity);
                    fill_n(p.member,p.amount,uint16_t(e.product));
                }
            }
            int given=e.quantity>0 ? world.offer(-1,{e.owner,e.port},p,tick,incoming) : 0;
            transfers[cursor++]=given;
        }
    }
    // An absent output event means either an early gate rejected the
    // attempt before recording, or the simulated requests diverged. Never
    // consume a reply for a different sender, endpoint, product or quantity.
    int reply(int from,Link dst,const Packet& p,int when) override {
        if(cursor<events.events.size()) {
            auto& e=events.events[cursor];
            if(e.kind=='O' && e.owner==from && e.order==order && e.peer==dst.endpoint &&
               e.port==dst.port && e.product==p.product && e.quantity==p.amount &&
               e.mixed==p.mixed && when==tick) {
                transfers[cursor++]=e.reply;
                // A receiver can forward through another boundary in the
                // same call, before the sender commits its remainder.
                inputs();
                return e.reply;
            }
        }
        ++notObserved;
        return 0;
    }
    void finish() {
        // An unmatched output never becomes a credit. Continue independently
        // evaluating later incoming requests so a mismatch stays localized.
        while(cursor<events.events.size() && events.events[cursor].order==order) {
            if(events.events[cursor].kind=='O') ++cursor;
            else inputs();
        }
    }
    void reset(int t) {
        cursor=0; order=-1; tick=t; notObserved=mixedInputs=0;
        incoming={}; internal={};
        transfers.assign(events.events.size(),-1);
    }
    void visit(int i) {
        int position=world.rows[i].order;
        while(cursor<events.events.size() && events.events[cursor].order<position) {
            order=events.events[cursor].order;
            finish();
        }
        order=position;
        inputs();
        if(!events.stopped[i]) world.run(i,tick,internal);
        finish();
    }
    void flush() {
        while(cursor<events.events.size()) {
            order=events.events[cursor].order;
            finish();
        }
    }
    void run() {
        check(world.feed==nullptr,"Nested trace replay.");
        world.feed=this;
        struct Clear { World& w; ~Clear() { w.feed=nullptr; } } clear{world};
        for(int i=0;i<int(world.rows.size());++i) visit(i);
        flush();
    }
};
#ifdef _MSC_VER
#pragma warning(pop)
#endif

struct Counts {
    int inputs=0, outputs=0, wrongInputs=0, missed=0, missedZero=0;
    long long sent=0, received=0;
    void apply(char kind,int observed,int actual) {
        if(kind=='I') {
            ++inputs; received+=actual; wrongInputs+=actual!=observed;
        } else {
            ++outputs;
            if(actual<0) {
                if(observed) ++missed; else ++missedZero;
            } else sent+=actual;
        }
    }
    void report(const string& name) const {
        cout<<name<<" I="<<inputs<<" received="<<received<<" I_errors="<<wrongInputs
            <<" O="<<outputs<<" sent="<<sent<<" O_missing="<<missed<<" O_missing_zero="<<missedZero<<'\n';
    }
};
struct Audit {
    Counts all;
    map<string,Counts> peers;
    int missing=0;
    void record(const Trace& trace,const Feed& feed,const map<int,long long>& before,
                map<int,long long> after, int t) {
        auto expected=before;
        auto& events=trace.input.events;
        int n=0;
        for(size_t k=0;k<events.size();++k) {
            const auto& e=events[k];
            int computed=feed.transfers[k];
            int actual=trace.expected[k];
            if(computed!=actual && n++==0)
                cout<<"first_io_error tick="<<t<<" seq="<<e.sequence<<" order="<<e.order
                    <<" kind="<<e.kind<<" owner="<<feed.world.rows[e.owner].id<<" peer="<<e.peer
                    <<" port="<<e.port<<" product="<<e.product<<" request="<<e.quantity
                    <<" sim="<<computed<<" recorded="<<actual<<'\n';
            all.apply(e.kind,actual,computed);
            peers[trace.labels[k]].apply(e.kind,actual,computed);
            if(computed>0) expected[e.product]+=(e.kind=='I'?computed:-computed);
        }
        for(auto& [prod,q]:expected)
            check(after[prod]==q,"Conservation error, product "+to_string(prod));
        for(auto& [prod,q]:after)
            check(expected[prod]==q,"Unexpected product "+to_string(prod));
        missing+=n;
    }
};

static bool topology(const World& a,const World& b) {
    if(a.rows.size()!=b.rows.size() || a.inputs!=b.inputs || a.links.size()!=b.links.size()) return false;
    for(size_t i=0;i<a.links.size();++i)
        if(a.links[i].endpoint!=b.links[i].endpoint || a.links[i].port!=b.links[i].port) return false;
    for(size_t i=0;i<a.rows.size();++i) {
        auto& r=a.rows[i]; auto& s=b.rows[i];
        if(r.order!=s.order || r.id!=s.id || r.hub!=s.hub || r.on!=s.on || r.allow!=s.allow ||
           r.nin!=s.nin || r.nout!=s.nout || r.end!=s.end || r.limit!=s.limit || r.spacing!=s.spacing)
            return false;
    }
    return true;
}
static World read(const filesystem::path& path) {
    ifstream f(path);
    check(f.good(),"Cannot open "+path.string());
    World w;
    w.load(f);
    check(!w.legacy,"Need detailed capture.");
    return w;
}
static int compare(World& w,World& prev,World& next,int tick,Coverage& sum,ostream* csv,const string& label) {
    check(topology(w,next) && topology(prev,next),"Topology changed during replay.");
    Coverage frame;
    for(int i=0;i<int(w.rows.size());++i) {
        Difference d=diff(w,i,next,i,tick);
        bool live=!diff(prev,i,next,i,-1).field.empty();
        auto& r=w.rows[i];
        if(!d.field.empty()) {
            if(!frame.bad)
                cout<<"first_"<<label<<" tick="<<tick<<" order="<<r.order<<" owner="<<r.id
                    <<" field="<<d.field<<" index="<<d.index<<" sim="<<d.actual<<" expected="<<d.expected<<'\n';
            if(csv) *csv<<label<<','<<tick<<','<<r.order<<','<<r.id<<','<<d.field<<','<<d.index<<','
                <<d.actual<<','<<d.expected<<','<<d.ours<<','<<d.game<<','<<live<<'\n';
        }
        frame.add(d,live);
        sum.add(d,live);
    }
    frame.report(label+"_"+to_string(tick));
    return frame.bad;
}

// Start each benchmark sample with one static input snapshot. Timed code
// consumes requests + outbound replies only. Preallocated per-event result
// vectors and per-step barriers belong to this serial replay, no game calls.
static void bench(const World& seed,const vector<Trace>& traces,const Data& golden) {
    World run=seed;
    vector<Feed> feeds;
    feeds.reserve(traces.size());
    for(int t=0;t<int(traces.size());++t) feeds.emplace_back(traces[t].input,run,t);
    vector<double> timings;
    for(int sample=0;sample<34;++sample) {
        run.data=seed.data;
        for(auto& f:feeds) {
            f.cursor=0; f.order=-1; f.notObserved=f.mixedInputs=0;
            f.incoming={}; f.internal={};
            fill(f.transfers.begin(),f.transfers.end(),-1);
        }
        auto start=Clock::now();
        for(auto& f:feeds) f.run();
        auto ms=chrono::duration<double,milli>(Clock::now()-start).count()/feeds.size();
        check(run.data==golden,"Nondeterministic ordered replay.");
        if(sample>=3) timings.push_back(ms);
    }
    cout<<fixed<<setprecision(5)<<"ordered_serial_ms="<<median(timings)
        <<" min="<<*min_element(timings.begin(),timings.end())
        <<" max="<<*max_element(timings.begin(),timings.end())
        <<" samples="<<timings.size()<<" deterministic=PASS\n";
}

#include "OrderedParallel.h"

static int command(int argc,char** argv) {
    bool series=string(argv[1])=="--series";
    check(argc==5 || argc==6,
          "--events seed.csv events.csv next.csv [errors.csv] or --series directory run ticks [errors.csv]");
    int n=series ? stoi(argv[4]) : 1;
    check(n>0 && n<=512,"Expected 1 to 512 simulation steps.");
    auto path=[&](int i,bool events=false) {
        if(!series) return filesystem::path(events ? argv[3] : (i==0 ? argv[2] : argv[4]));
        return filesystem::path(argv[2])/((events?"io-"s:"core-"s)+argv[3]+"-"+to_string(i)+".csv");
    };
    ofstream errors;
    if(argc==6) {
        filesystem::path output=filesystem::absolute(argv[5]).lexically_normal();
        for(int i=0;i<=n;++i) for(bool io:{false,true}) {
            if(!i&&io) continue;
            check(output!=filesystem::absolute(path(i,io)).lexically_normal() &&
                    (!filesystem::exists(output)||!filesystem::equivalent(output,path(i,io))),
                  "Diagnostics cannot overwrite an input file.");
        }
        errors.open(output);
        check(errors.good(),"Cannot open diagnostics.");
        errors<<"method,tick,order,id,field,index,sim,expected,sim_units,expected_units,changed\n";
    }
    auto seed=read(path(0));
    World resident=seed;
    vector<Trace> traces;
    int firstStep=-1;
    for(int i=1;i<=n;++i) {
        ifstream f(path(i,true));
        traces.push_back(parse(seed,f));
        int step=traces.back().input.step;
        if(step!=-1) {
            if(firstStep==-1) firstStep=step-i+1;
            check(firstStep+i-1==step,"Missing or duplicated simulation step.");
        }
    }
    // Deliberately finish the whole continuous simulation BEFORE opening
    // any subsequent world snapshot, to make state leakage impossible.
    vector<Data> snapshots;
    vector<vector<int>> replies;
    vector<int> absent;
    snapshots.reserve(n);
    Audit results;
    int power=0,unobserved=0,mixed=0,unresolved=0,direct=0,nested=0,indirect=0;
    int knownPiles=0,opaque=0;
    for(const auto& item:seed.data.cells)
        if(item.mixed) { if(item.resolved()) ++knownPiles; else ++opaque; }
    for(const auto& s:seed.data.state)
        if(s.reserve.mixed) { if(s.reserve.resolved()) ++knownPiles; else ++opaque; }
    cout<<"seed_rows="<<seed.rows.size()<<" mixed_resolved="<<knownPiles<<" mixed_opaque="<<opaque<<'\n';
    for(int t=0;t<n;++t) {
        auto before=resident.inventory();
        Feed feed(traces[t].input,resident,t);
        feed.run();
        results.record(traces[t],feed,before,resident.inventory(),t);
        snapshots.push_back(resident.data);
        replies.push_back(feed.transfers);
        absent.push_back(feed.notObserved);
        power+=traces[t].input.power;
        unobserved+=feed.notObserved;
        mixed+=feed.mixedInputs;
        unresolved+=traces[t].input.unresolved;
        nested+=traces[t].input.nested;
        direct+=traces[t].input.direct;
        indirect+=traces[t].input.indirect;
        cout<<"tick="<<t<<" step="<<traces[t].input.step<<" internal="<<feed.internal.accepted
            <<" internal_units="<<feed.internal.units<<" external_offers_not_recorded="<<feed.notObserved
            <<" movement_veto="<<traces[t].input.power<<" mass=PASS\n";
    }
    results.all.report("all_peers");
    cout<<"trace_flags unresolved="<<unresolved<<" nested="<<nested
        <<" direct="<<direct<<" indirect="<<indirect<<'\n';
    for(auto& kv:results.peers) kv.second.report(kv.first);
    bench(seed,traces,resident.data);
    if(series) parallelBench(seed,traces,snapshots,replies,absent);
    Coverage continuous,oneStep,closed,noPower;
    auto prev=seed;
    World checkStep=seed;
    for(int t=0;t<n;++t) {
        auto next=read(path(t+1));
        swap(checkStep.data,snapshots[t]);
        compare(checkStep,prev,next,t,continuous,argc==6?&errors:nullptr,"continuous");
        auto independent=prev;
        Feed f(traces[t].input,independent,0);
        f.run();
        compare(independent,prev,next,0,oneStep,nullptr,"from_checkpoint");
        auto baseline=prev;
        Counters c;
        for(int i=0;i<int(baseline.rows.size());++i) baseline.run(i,0,c);
        compare(baseline,prev,next,0,closed,nullptr,"without_events");
        if(power) {
            auto inputs=traces[t].input;
            fill(inputs.stopped.begin(),inputs.stopped.end(),static_cast<unsigned char>(0));
            auto candidate=prev;
            Feed g(inputs,candidate,0);
            g.run();
            compare(candidate,prev,next,0,noPower,nullptr,"without_power_gate");
        }
        prev=move(next);
    }
    continuous.report("continuous_total");
    oneStep.report("checkpoint_total");
    closed.report("without_events_total");
    if(power) noPower.report("without_power_gate_total");
    cout<<"frames="<<n<<" movement_veto="<<power<<" mixed_requests="<<mixed
        <<" external_offers_not_recorded="<<unobserved<<" event_mismatches="<<results.missing
        <<" modeled_fields_match="<<(!continuous.bad&&!oneStep.bad?"yes":"no")<<"\n";
    return 0;
}

static void tests() {
    istringstream rows(
        "order,id,type,enabled,targets,inputs,items,params,reserve\n"
        "3,10,T,1,99:1,,2:3:7:0:3:0,2:2:3:1:-1:0,\n"
        "6,12,T,1,13:2,,,2:6:3:1:-1:0,\n"
        "7,13,Z,1,91:3|92:1,2,,-1:-1,\n");
    World seed; seed.load(rows);
    const string header="order,kind,owner,peer,port,product,quantity,accepted,limit,mixed,sourcePort,step,seq,current,srcKind,dstKind,flags,peerKind\n";
    istringstream io(header+
        "3,O,10,99,1,7,3,1,3,0,0,15,0,10,Transport,Lift,0,Lift\n"
        "3,I,12,99,0,9,2,2,3,0,1,15,1,10,Lift,Transport,1,Lift\n"
        "4,I,13,88,2,7,3,3,3,0,2,15,2,88,Machine,MiniZipper,0,Machine\n"
        "5,I,13,87,2,8,2,0,3,0,3,15,3,87,Storage,MiniZipper,0,Storage\n"
        "6,P,12,0,0,0,0,0,0,0,0,15,4,12,Transport,Power,0,Power\n"
        "7,O,13,91,3,7,3,1,3,0,0,15,5,13,MiniZipper,Storage,0,Storage\n"
        "7,O,13,92,1,7,2,2,3,0,1,15,6,13,MiniZipper,Machine,0,Machine\n");
    auto trace=parse(seed,io);
    auto test=seed;
    Feed feed(trace.input,test,0);
    feed.run();
    Audit result;
    result.record(trace,feed,seed.inventory(),test.inventory(),0);
    check(!result.missing && !feed.notObserved && result.all.sent==4 && result.all.received==5,
          "Boundary quantities.");
    check(test.at(test.rows[0],0).amount==2 && test.at(test.rows[1],0).amount==2 &&
          test.data.state[1].origin==0 && test.data.state[2].stored==0 &&
          test.data.state[2].output==1,"Commit order or movement gate.");
    ParallelStep concurrent(seed,4);
    concurrent.route(trace.input,0);
    concurrent.execute();
    concurrent.verify(feed.transfers,feed.notObserved);
    check(concurrent.replans==1 && concurrent.w.data==test.data,"Nested event routing.");
    Inputs warehouse;
    warehouse.stopped.resize(seed.rows.size());
    for(int i=0;i<2;++i) {
        Event e;
        e.kind='I'; e.order=1; e.owner=i; e.sourcePort=i; e.peer=901;
        e.product=7; e.quantity=1; e.limit=3;
        warehouse.events.push_back(e);
    }
    concurrent.route(warehouse,1);
    check(concurrent.laneOf[0]!=concurrent.laneOf[1],"Independent physical ports were joined.");
    warehouse.events[1].sourcePort=0;
    concurrent.route(warehouse,1);
    check(concurrent.laneOf[0]==concurrent.laneOf[1],"Shared physical port was split.");
    auto opposite=seed;
    auto modified=trace;
    // Corrupt an inbound observation. It cannot affect the simulation.
    modified.expected[1]=0;
    Feed repeat(modified.input,opposite,0);
    repeat.run();
    check(opposite.data==test.data && repeat.transfers[1]==2,"Inbound acceptance leaked.");
    auto failed=seed;
    auto wrong=trace.input;
    wrong.events[0].quantity=2;
    Feed mismatched(wrong,failed,0);
    mismatched.run();
    check(mismatched.transfers[0]==-1 && failed.at(failed.rows[0],0).amount==3,
          "Mismatching external reply was applied.");
    auto noGate=seed;
    auto unlocked=trace.input;
    unlocked.stopped[1]=0;
    Feed allowed(unlocked,noGate,0);
    allowed.run();
    check(noGate.data.state[1].origin==1,"Power test did not cover movement.");
    istringstream mrows(
        "order,id,type,enabled,targets,inputs,items,params,reserve\n"
        "4,31,Z,1,32:0,2,,-1:-1,\n"
        "5,32,T,1,94:1,,,2:0:3:1:-1:0,\n"
        "6,33,T,1,95:1,,2:3:5:1:3:1:1:7:8:8,2:2:3:1:-1:1,\n");
    World mixed;
    mixed.load(mrows);
    istringstream mio(header.substr(0,header.size()-1)+",placeholderId,placeholderLimit\n"+
        "1,I,31,61,2,7,2,2,3,1,0,15,0,61,Machine,MiniZipper,0,Machine,5,3\n"
        "2,I,31,62,2,8,2,1,3,1,0,15,1,62,Storage,MiniZipper,0,Storage,5,3\n"
        "5,O,32,94,1,7,2,2,3,1,0,15,2,32,Transport,Lift,0,Lift,5,3\n"
        "5,O,32,94,1,8,1,0,3,1,0,15,3,32,Transport,Lift,0,Lift,5,3\n"
        "6,O,33,95,1,7,1,1,3,1,0,15,4,33,Transport,Machine,0,Machine,5,3\n"
        "6,O,33,95,1,8,2,1,3,1,0,15,5,33,Transport,Machine,0,Machine,5,3\n");
    auto mt=parse(mixed,mio);
    auto initial=mixed.inventory();
    Feed mf(mt.input,mixed,0);
    mf.run();
    Audit ma;
    ma.record(mt,mf,initial,mixed.inventory(),0);
    check(!ma.missing && ma.all.sent==4 && ma.all.received==3 &&
          mixed.at(mixed.rows[1],0).member[0]==8 &&
          mixed.at(mixed.rows[2],0).member[0]==8 &&
          mixed.inventory().at(8)==2,"Concrete mixed-member order and conservation.");
    cout<<"PASS external requests, same-update forwarding, partial replies, rejection, ordered power veto, mixed member order and observation separation\n";
}
} // namespace ordered
