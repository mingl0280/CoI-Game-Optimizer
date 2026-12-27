// Only T/Z storage is mutable in this replay. All receiver replies are
// supplied inputs; external machines are NOT simulated on these workers.
// Static connected components share neither packets nor counters. Additional
// same-step constraints co-locate synchronous peer callbacks and repeated
// uses of an external physical port. No later step informs this routing.
struct ParallelStep final : BoundaryFeed {
    World w;
    int n;
    vector<pair<int,int>> permanent,extra;
    unique_ptr<Plan> base, revised;
    const Plan* active=nullptr;
    vector<int> laneOf,baseLane,ownerAt;
    vector<Inputs> pieces;
    vector<vector<int>> original;
    vector<Feed> readers;
    vector<exception_ptr> errors;
    unordered_map<uint64_t,int> sources;
    int replans=0;
    static uint64_t portKey(int entity,int port) {
        return (uint64_t(uint32_t(entity))<<32)|uint32_t(port);
    }
    static vector<int> labels(const Plan& p,size_t count) {
        vector<int> v(count,-1);
        for(int l=0;l<int(p.lanes.size());++l) for(int k:p.lanes[l]) v[k]=l;
        return v;
    }
    ParallelStep(const World& seed,int workers):w(seed),n(workers),pieces(n),original(n),errors(n) {
        unordered_map<uint64_t,int> external;
        ownerAt.assign(size_t(w.rows.back().order)+1,-1);
        for(int i=0;i<int(w.rows.size());++i) {
            auto& r=w.rows[i];
            ownerAt[r.order]=i;
            for(int j=0;j<r.nout;++j) {
                auto& link=w.links[r.out+j];
                if(link.to>=0 || link.endpoint<0) continue;
                auto [at,fresh]=external.emplace(portKey(link.endpoint,link.port),i);
                if(!fresh && i!=at->second) permanent.emplace_back(i,at->second);
            }
        }
        base=make_unique<Plan>(w,n,permanent);
        baseLane=labels(*base,w.rows.size());
        for(int i=0;i<int(w.rows.size());++i) {
            auto& r=w.rows[i];
            for(int j=0;j<r.nout;++j) {
                int dest=w.links[r.out+j].to;
                check(dest<0 || baseLane[i]==baseLane[dest],"Component owner conflict.");
            }
        }
        readers.reserve(n);
        for(auto& x:pieces) readers.emplace_back(x,w,0);
    }
    void route(const Inputs& src,int tick) {
        bool revise=false;
        extra=permanent;
        auto tieRows=[&](int a,int b) {
            if(a>=0 && a!=b) {
                extra.emplace_back(a,b);
                revise|=baseLane[a]!=baseLane[b];
            }
        };
        sources.clear();
        // Equal roster positions do not imply a shared queue. An external
        // building can offer through several unrelated physical ports in
        // one update. The immutable requests on those different ports can
        // be replayed independently. Keep a callback chain together if the
        // active entity is internal, the trace marks nesting, or a physical
        // port cannot be resolved. Repeated offers to one row stay ordered.
        for(size_t lo=0;lo<src.events.size();) {
            size_t hi=lo;
            int position=src.events[lo].order;
            int caller=position>=0 && size_t(position)<ownerAt.size() ? ownerAt[position] : -1;
            bool chain=caller>=0;
            for(;hi<src.events.size() && src.events[hi].order==position;++hi) {
                auto& e=src.events[hi];
                chain|=e.nested || e.peer<0 || e.sourcePort<0;
                if(e.kind=='I' && e.peer>=0) {
                    auto [at,fresh]=sources.emplace(portKey(e.peer,e.sourcePort),e.owner);
                    if(!fresh) tieRows(at->second,e.owner);
                }
            }
            if(chain) for(size_t i=lo;i<hi;++i)
                tieRows(caller>=0 ? caller : src.events[lo].owner,src.events[i].owner);
            lo=hi;
        }
        if(revise) {
            revised=make_unique<Plan>(w,n,extra);
            active=revised.get();
            laneOf=labels(*active,w.rows.size());
            ++replans;
        } else {
            active=base.get();
            laneOf=baseLane;
        }
        for(int l=0;l<n;++l) {
            pieces[l].events.clear();
            pieces[l].stopped=src.stopped;
            original[l].clear();
        }
        for(int k=0;k<int(src.events.size());++k) {
            int lane=laneOf[src.events[k].owner];
            pieces[lane].events.push_back(src.events[k]);
            original[lane].push_back(k);
        }
        for(auto& f:readers) f.reset(tick);
    }
    int reply(int from,Link dst,const Packet& p,int tick) override {
        return readers[laneOf[from]].reply(from,dst,p,tick);
    }
    void execute() {
        check(w.feed==nullptr,"Nested component replay.");
        w.feed=this;
        // One barrier per actual step. Each lane owns its reader and writes
        // only rows belonging to it, including every incoming offer target.
        int team=n;
        #pragma omp parallel for schedule(static,1) if(team>1) num_threads(team)
        for(int lane=0;lane<team;++lane) {
            try {
                auto& reader=readers[lane];
                for(auto i:active->lanes[lane]) reader.visit(i);
                reader.flush();
            } catch(...) { errors[lane]=current_exception(); }
        }
        w.feed=nullptr;
        for(auto& err:errors) if(err) rethrow_exception(err);
    }
    void verify(const vector<int>& serial,int absent) const {
        int unrecorded=0;
        for(int l=0;l<n;++l) {
            unrecorded+=readers[l].notObserved;
            for(int j=0;j<int(original[l].size());++j)
                check(readers[l].transfers[j]==serial[original[l][j]],"Port reply/order mismatch.");
        }
        check(unrecorded==absent,"Unobserved offers differ.");
    }
};

static void parallelBench(const World& seed,const vector<Trace>& traces,const vector<Data>& golden,
                          const vector<vector<int>>& replies,const vector<int>& absent) {
    struct Run {
        unique_ptr<ParallelStep> batch;
        double setup=0;
        vector<double> prepare,execute,total;
    };
    vector<Run> cases(4);
    int k=0;
    for(int workers:{1,2,4,8}) {
        Run& test=cases[k++];
        auto start=Clock::now();
        test.batch=make_unique<ParallelStep>(seed,workers);
        auto& batch=*test.batch;
        test.setup=chrono::duration<double,milli>(Clock::now()-start).count();
        for(int i=0;i<int(traces.size());++i) {
            batch.route(traces[i].input,i);
            batch.execute();
            batch.verify(replies[i],absent[i]);
            check(batch.w.data==golden[i],"Parallel state differs at tick "+to_string(i));
        }
    }
    for(int sample=0;sample<34;++sample) for(int j=0;j<4;++j) {
        auto& test=cases[(sample+j)%4];
        auto& batch=*test.batch;
        batch.w.data=seed.data;
        batch.replans=0;
        double setup=0,run=0;
        for(int i=0;i<int(traces.size());++i) {
            auto a=Clock::now();
            batch.route(traces[i].input,i);
            auto b=Clock::now();
            batch.execute();
            auto c=Clock::now();
            setup+=chrono::duration<double,milli>(b-a).count();
            run+=chrono::duration<double,milli>(c-b).count();
        }
        check(batch.w.data==golden.back(),"Parallel replay changed across samples.");
        if(sample>=3) {
            test.prepare.push_back(setup/traces.size());
            test.execute.push_back(run/traces.size());
            test.total.push_back((setup+run)/traces.size());
        }
    }
    for(auto& test:cases) {
        auto& batch=*test.batch;
        cout<<"ordered_workers="<<batch.n<<" setup_ms="<<test.setup<<" components="<<batch.base->components
            <<" route_ms="<<median(test.prepare)<<" run_ms="<<median(test.execute)
            <<" step_ms="<<median(test.total)<<" min="<<*min_element(test.total.begin(),test.total.end())
            <<" max="<<*max_element(test.total.begin(),test.total.end())<<" samples="<<test.total.size()
            <<" replans="<<batch.replans<<" checkpoints="<<golden.size()
            <<" port_replies=PASS per_step_state=PASS\n";
    }
}
