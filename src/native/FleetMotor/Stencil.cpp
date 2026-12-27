// This is an alternative translation unit for Motor.cpp. It includes all
// previous entry points without changing their ABI. Do not link both files.
#include "Motor.cpp"
#include <immintrin.h>
namespace {
struct Seed {
    Tile start,a,b,c;
    Mask mask;
    int count;
    int reserved;
};
struct Lane {
    Tile base;
    int flags;
    int length;
    Mask rows[12];
    int row[12];
};
struct Stencil {
    Seed key;
    int count;
    int total;
    Lane lane[12];

    static bool equal(const Seed &x,const Seed &y) {
        return x.count==y.count&&x.start==y.start&&x.a==y.a&&
            (x.count<2||x.b==y.b)&&(x.count<3||x.c==y.c)&&
            x.mask.hi==y.mask.hi&&x.mask.lo==y.mask.lo;
    }
    bool add(Tile point,int width) {
        if(static_cast<u32>(point.x)>65535||static_cast<u32>(point.y)>65535)return false;
        Tile base={point.x>>3,point.y>>3};
        Lane* cell=nullptr;
        for(int i=0;i<count;i++)if(lane[i].base==base){cell=lane+i;break;}
        if(!cell){
            if(count==12)return false;
            cell=lane+count++;
            cell->length=0;cell->base=base;cell->flags=0;
            for(int i=0;i<12;i++)cell->row[i]=-1;
        }
        int x=point.x&7,y=point.y&7;
        int need=(x+width>8?1:0)|(y+width>8?2:0);
        if(need)cell->flags|=need==3?7:need;
        u64 l=key.mask.lo,h=key.mask.hi&0x00ffffffffffffffULL;
        int shift=x*10;
        if(shift>=64){h=l<<(shift-64);l=0;}
        else if(shift){h=(h<<shift)|(l>>(64-shift));l<<=shift;}
        for(int j=y;j<y+width;j++){
            auto &index=cell->row[j];
            if(index==-1){index=cell->length++;cell->rows[index]={0,0};}
            auto &r=cell->rows[index];
            r.lo|=l;r.hi|=h;
        }
        ++total;
        return true;
    }
    bool build(const Seed &s,const std::int8_t* offsets) {
        if(!s.count)return false;
        if(count&&equal(key,s))return true;
        count=0;total=0;
        int width=int(s.mask.hi>>56);
        if(width<1||width>5||s.count<1||static_cast<u32>(s.start.x)>65535||
           static_cast<u32>(s.start.y)>65535||static_cast<u32>(s.a.x)>65535||static_cast<u32>(s.a.y)>65535)return false;
        int x=s.a.x-s.start.x,y=s.a.y-s.start.y;
        if(x<-32||x>32||y<-32||y>32)return false;
        int n=std::max(std::abs(x),std::abs(y))+1;
        auto line=offsets+66*((y+32)*65+(x+32));
        key=s;
        for(int i=0;i<n;++i)
            if(!add({s.start.x+line[i*2],s.start.y+line[i*2+1]},width)){count=0;return false;}
        if((s.count>1&&!add(s.b,width))||(s.count>2&&!add(s.c,width))){count=0;return false;}
        // Replace row-index lookup by an ordered list. Once published the
        // owner can check all occupied bits with a single OR reduction.
        for(int i=0;i<count;i++){
            auto &p=lane[i];
            int ordered[12];
            for(int j=0;j<12;j++)if(p.row[j]>=0)ordered[p.row[j]]=j;
            std::memcpy(p.row,ordered,p.length*sizeof(int));
        }
        return true;
    }
    bool current(const Trial &q) const {
        return count&&q.targets&&q.start==key.start&&q.a==key.a&&
            (q.targets<2||q.b==key.b)&&(q.targets<3||q.c==key.c)&&
            q.mask.hi==key.mask.hi&&q.mask.lo==key.mask.lo&&std::min(q.targets,3)==key.count;
    }
    bool test(Checks& c) const {
        const auto& q=c.q;
        if(!c.bounded(q.start)||!c.bounded(q.a)||(q.targets>1&&!c.bounded(q.b))||
            (q.targets>2&&!c.bounded(q.c)))return false;
        int ids[12]{};
        for(int j=0;j<count;j++){
            const auto& b=lane[j].base;
            const int id=b.x+b.y*c.g.cols;
            if(static_cast<unsigned>(id)>=static_cast<unsigned>(c.g.size))return false;
            ids[j]=id;
            _mm_prefetch(reinterpret_cast<const char*>(c.g.data+id),_MM_HINT_T0);
            _mm_prefetch(reinterpret_cast<const char*>(c.g.pins+id),_MM_HINT_T0);
            _mm_prefetch(reinterpret_cast<const char*>(c.g.words+id*12+lane[j].row[0]),_MM_HINT_T0);
        }
        u64 blocked=0;
        for(int j=0;j<count;j++){
            const int id=ids[j];
            const auto &s=lane[j];
            ptr p=c.get(id);
            const int *d=c.g.delta;
            if(!p||!load<u8>(p,d[4])||!load<u8>(p,d[5])||!load<u8>(p,d[6])||
                !c.clean(p)||load<int>(p,d[7])!=id)return false;
            if((s.flags&1)&&!c.neighbor(p,id+1,8))return false;
            if((s.flags&2)&&!c.neighbor(p,id+c.g.cols,9))return false;
            if((s.flags&4)&&!c.neighbor(p,id+c.g.cols+1,10))return false;
            const auto m=c.g.words+12*id;
            for(int k=0;k<s.length;k++){
                auto v=m[s.row[k]];
                blocked|=(v.lo&s.rows[k].lo)|(v.hi&s.rows[k].hi);
            }
        }
        return blocked==0;
    }
};
}

FM fm_stencil_check(int seed,int trial) {
    return seed==sizeof(Seed)&&trial==sizeof(Trial)?int(sizeof(Stencil)):0;
}
FM fm_stencil_compile(Stencil* storage,const Seed* seeds,const std::int8_t* offsets,int begin,int end,int stride) {
    int compiled=0;
    for(int i=begin;i<end;i+=stride)if(seeds[i].count&&storage[i].build(seeds[i],offsets))++compiled;
    return compiled;
}
FM fm_stencil_step(const Board* map,Trial* request,const Stencil* s,int* counters) {
    Trial &q=*request;
    if(!s||!s->current(q))return fm_step(map,request);
    ++counters[0];counters[1]+=s->total;counters[2]+=s->count;
    q.need=-1;
    Checks c{*map,q};
    int width=int(q.mask.hi>>56),pick=0;
    if(width<1||width>5||!c.matches())return 0;
    if(!s->test(c))return 0;
    if(q.check&&!c.obstacle(pick))return 0;
    const auto& r=q.rows[pick];
    if(!r.valid||r.gap<=q.tolerance||!(r.before==q.before))return 0;
    if(r.crossed){
        Tile p{q.before.x-width/2,q.before.y-width/2};
        if(!c.bounded(p)||!c.visit(p,width))return 0;
    }
    if(q.apply)c.commit(r);
    return 1+pick;
}
