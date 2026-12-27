// Include after the local world and comparison functions in main.cpp.
// A split of one ordered tick into a front that never observes unresolved
// external operations, and a tail that must run at the original dispatch sites.
// It changes no game state. Only the first snapshot is used for scheduling.
struct Frontier {
    vector<unsigned char> boundary, dirty, early, incoming;
    vector<vector<int>> lanes;
    vector<int> tail;
    vector<Counters> work;
    explicit Frontier(const World& w, const Plan& plan, bool dynamic=false)
        : boundary(w.rows.size()), dirty(boundary), early(boundary),
          incoming(boundary), lanes(plan.lanes.size()), work(lanes.size()) {
        // Every missing incoming port may receive from an unmodeled producer
        // at any point. External targets may observe a source as well.
        vector<vector<int>> ports(boundary.size());
        for(int i=0;i<int(w.rows.size());++i) {
            auto& r=w.rows[i];
            for(int j=0;j<r.nout;++j) {
                auto& e=w.links[r.out+j];
                if(e.to==i || (!dynamic && e.to<0)) boundary[i]=1;
                else if(e.to>=0) ports[e.to].push_back(e.port);
            }
        }
        for(int i=0;i<int(w.rows.size());++i) {
            auto& r=w.rows[i];
            if(!r.hub) {
                if(ports[i].size()!=1) boundary[i]=1;
            } else {
                auto first=w.inputs.begin()+r.in;
                vector<int> expected(first,first+r.nin);
                sort(expected.begin(),expected.end());
                sort(ports[i].begin(),ports[i].end());
                if(ports[i]!=expected) boundary[i]=1;
            }
            // This experiment restricts the entire step to an initially
            // plain cargo subset. No inferred mixed cargo is admitted.
            for(int k=0;k<r.capacity;++k)
                if(w.data.cells[r.start+k].mixed) boundary[i]=1;
            if(w.data.state[i].reserve.mixed) boundary[i]=1;
        }
        for(int l=0;l<int(lanes.size());++l) lanes[l].reserve(plan.lanes[l].size());
        tail.reserve(w.rows.size());
    }

    // Conservative forward pass. A delayed operation that reads or writes X
    // forces any later operation touching X to stay on the original thread.
    // Thus no early operation can cross a conflicting delayed one.
    void select(const World& w, const Plan& plan, bool dynamic=false) {
        dirty=boundary;
        if(dynamic) incoming=boundary;
        tail.clear();
        for(int i=0;i<int(w.rows.size());++i) {
            const auto& r=w.rows[i];
            bool defer=dirty[i]!=0;
            int reach=r.nout;
            if(dynamic) {
                // A delivery appends at position zero or merges into a
                // tail. Neither can make an existing head arrive sooner.
                // An empty hub can forward an earlier arrival immediately.
                const auto& s=w.data.state[i];
                bool send=r.hub ? (s.stored>0 || incoming[i]) :
                    (s.size ? s.origin+w.data.cells[r.start+s.head].pos>=r.end
                            : (r.end<=0 && incoming[i]));
                if(!send || !r.on) reach=0;
            }
            for(int k=0;!defer && k<reach;++k) {
                const int dst=w.links[r.out+k].to;
                defer=dst<0||dirty[dst];
            }
            early[i]=!defer;
            if(defer) {
                tail.push_back(i);
                dirty[i]=1;
            }
            if(!defer && !dynamic) continue;
            for(int k=0;k<reach;++k) {
                const int dst=w.links[r.out+k].to;
                if(dst<0) continue;
                if(defer) dirty[dst]=1;
                if(dynamic) incoming[dst]=1;
            }
        }
        for(int l=0;l<int(lanes.size());++l) {
            lanes[l].clear();
            for(int i:plan.lanes[l]) if(early[i]) lanes[l].push_back(i);
        }
    }

    Counters prefix(World& w,int tick) {
        int n=int(lanes.size());
        #pragma omp parallel for schedule(static,1) num_threads(n) if(n>1)
        for(int l=0;l<n;++l) {
            work[l]={};
            for(int i:lanes[l]) w.run(i,tick,work[l]);
        }
        Counters c;
        for(auto& x:work) c.add(x);
        return c;
    }
    // Walk disjoint components directly. A known hub can inspect the actual
    // earlier arrivals instead of assuming every upstream node delivered.
    // Delayed actions cannot change the position of an existing belt head.
    Counters fused(World& w,const Plan& p,int tick) {
        dirty=boundary;
        const int n=int(p.lanes.size());
        #pragma omp parallel for schedule(static,1) num_threads(n) if(n>1)
        for(int l=0;l<n;++l) {
            auto& counters=work[l];
            counters={};
            for(int i:p.lanes[l]) {
                const auto& r=w.rows[i];
                const auto& s=w.data.state[i];
                bool send=r.hub ? (s.stored>0 || dirty[i]) :
                    (s.size ? s.origin+w.data.cells[r.start+s.head].pos>=r.end
                            : (r.end<=0 && dirty[i]));
                const int reach=send && r.on ? r.nout : 0;
                bool defer=dirty[i]!=0;
                for(int k=0;!defer && k<reach;++k) {
                    int dst=w.links[r.out+k].to;
                    defer=dst<0 || dirty[dst];
                }
                early[i]=!defer;
                if(!defer) {
                    w.run(i,tick,counters);
                    continue;
                }
                dirty[i]=1;
                for(int k=0;k<reach;++k) {
                    int dst=w.links[r.out+k].to;
                    if(dst>=0) dirty[dst]=1;
                }
            }
        }
        Counters c;
        for(auto& x:work) c.add(x);
        return c;
    }
    Counters drain(World& w,int tick,Counters c) const {
        for(int i=0;i<int(early.size());++i) if(!early[i]) w.run(i,tick,c);
        return c;
    }
    Counters finish(World& w,int tick,Counters c) const {
        for(int i:tail) w.run(i,tick,c);
        return c;
    }
};

static void frontier(World& seed,World& next,bool dynamic=false,bool fused=false) {
    check(!seed.legacy && !next.legacy && seed.rows.size()==next.rows.size(),"Need a stable capture pair.");
    check(seed.inputs==next.inputs && seed.links.size()==next.links.size(),"Port count changed.");
    for(size_t j=0;j<seed.links.size();++j)
        check(seed.links[j].to==next.links[j].to&&seed.links[j].port==next.links[j].port,"Port changed.");
    for(size_t i=0;i<seed.rows.size();++i) {
        auto& r=seed.rows[i]; auto& n=next.rows[i];
        check(r.id==n.id && r.order==n.order && r.on==n.on && r.hub==n.hub &&
              r.nin==n.nin && r.nout==n.nout && r.end==n.end && r.limit==n.limit &&
              r.spacing==n.spacing && r.allow==n.allow,"Roster or static properties changed.");
    }
    World ref=seed, w=seed;
    auto baseline=simulate(ref,Plan(ref,1),1);
    cout<<"split_rows="<<seed.rows.size()<<" reference_accepted="<<baseline.stats.accepted
        <<" reference_moved="<<baseline.stats.moved<<'\n';
    for(int workers:{1,4,8}) {
        auto install=Clock::now();
        Plan p(w,workers);
        Frontier f(seed,p,dynamic);
        if(!dynamic) f.select(seed,p);
        double setup=chrono::duration<double,milli>(Clock::now()-install).count();
        vector<double> selection,front,tail,total;
        Counters pc;
        // Plan once at load. Reuse only for this exact seed. Topology,
        // membership or mixed-state changes must invalidate it in production.
        for(int k=0;k<34;++k) {
            w.data=seed.data;
            auto start=Clock::now();
            if(dynamic && !fused) f.select(w,p,true);
            auto a=Clock::now();
            pc=fused ? f.fused(w,p,0) : f.prefix(w,0);
            auto b=Clock::now();
            auto all=fused ? f.drain(w,0,pc) : f.finish(w,0,pc);
            auto c=Clock::now();
            check(w.data==ref.data && all==baseline.stats,"Split serial mismatch.");
            if(k<3) continue;
            selection.push_back(chrono::duration<double,milli>(a-start).count());
            front.push_back(chrono::duration<double,milli>(b-a).count());
            tail.push_back(chrono::duration<double,milli>(c-b).count());
            total.push_back(chrono::duration<double,milli>(c-start).count());
        }
        cout<<"workers="<<workers<<" setup_ms="<<setup<<" selection_ms="<<median(selection)<<" prefix_ms="<<median(front)
            <<" tail_ms="<<median(tail)<<" split_ms="<<median(total)<<" deterministic=PASS\n";
        if(workers!=1) continue;
        auto delayed=count(f.early.begin(),f.early.end(),0);
        cout<<"early="<<w.rows.size()-delayed<<" deferred="<<delayed
            <<" initial_exclusions="<<count(f.boundary.begin(),f.boundary.end(),1)
            <<" early_accepted="<<pc.accepted<<" early_moved="<<pc.moved<<'\n';
        map<string,Coverage> categories;
        map<string,int> fields;
        for(int i=0;i<int(w.rows.size());++i) {
            auto d=diff(w,i,next,i,0);
            auto changed=!diff(seed,i,next,i,-1).field.empty();
            string group=f.dirty[i]?(f.early[i]?"later_touched":"deferred"):"independent";
            categories[group].add(d,changed);
            if(!f.dirty[i]) {
                categories[w.rows[i].hub?"independent_Z":"independent_T"].add(d,changed);
                if(!d.field.empty()) ++fields[d.field];
            }
        }
        for(const auto& [k,v]:categories) v.report(k);
        cout<<"independent_first_errors";
        for(const auto& [k,v]:fields) cout<<" "<<k<<"="<<v;
        cout<<'\n';
    }
    if(fused) {
        auto oracle=seed;
        w=seed;
        Plan p(seed,4);
        Frontier f(seed,p,true);
        for(int t=0;t<96;++t) {
            Counters predicted=f.drain(w,t,f.fused(w,p,t)), serial;
            for(int i=0;i<int(seed.rows.size());++i) oracle.run(i,t,serial);
            check(predicted==serial && oracle.data==w.data,"Fused persistent replay mismatch.");
        }
        cout<<"persistent_closed_ticks=96 checked_after_each_tick=PASS\n";
    }
}
