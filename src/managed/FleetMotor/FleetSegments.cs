using System;
using System.Text;
using Mafi.Collections;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.Vehicles.TreeHarvesters;
using Mafi.Core.Vehicles.TreePlanters;
using Mafi.Core.Vehicles.Trucks;

internal sealed partial class FleetBridge
{
    // Read-only checkpoint census. The permissive cases are upper bounds:
    // the native row may still send, invalidate its plan or invoke a game
    // callback. A census never certifies that a window can be reordered.
    private struct SegmentTally
    {
        private int trucks,stretch,groups,count,two,four,eight,peak,joined,inside,work;
        internal void Add(bool target,bool transparent)
        {
            if(target)
            {
                if(trucks>0)inside+=stretch;
                stretch=0;trucks++;
            }
            else if(transparent){if(trucks>0)++stretch;}
            else Flush();
        }
        private void Flush()
        {
            if(trucks==0)return;
            ++groups;count+=trucks;peak=Math.Max(peak,trucks);
            if(trucks>=2)two+=trucks;
            if(trucks>=4)four+=trucks;
            if(trucks>=8)eight+=trucks;
            if(inside+stretch>0){joined+=trucks;work+=inside+stretch;}
            trucks=stretch=inside=0;
        }
        internal void Write(StringBuilder b,string name)
        {
            Flush();
            string k=" seg_"+name;
            b.Append(k).Append("_n=").Append(count)
             .Append(k).Append("_runs=").Append(groups)
             .Append(k).Append("_two=").Append(two)
             .Append(k).Append("_four=").Append(four)
             .Append(k).Append("_eight=").Append(eight)
             .Append(k).Append("_peak=").Append(peak)
             .Append(k).Append("_mix=").Append(joined)
             .Append(k).Append("_span=").Append(work);
        }
    }
    internal static string SegmentReport(LystMutableDuringIter<IEntityWithSimUpdate> list)
    {
        SegmentTally tight=default,lanes=default,industry=default,fleet=default,ground=default;
        int trucks=0,dig=0,forest=0,roads=0,drive=0,belts=0,plants=0;
        for(int i=0;i<list.Count;i++)
        {
            var entry=list[i];
            bool active=false,rider=false,onRoad=false;
            if(entry is Truck truck)
            {
                ++trucks;
                rider=true;
                onRoad=truck.IsDrivingOnRoad||truck.IsInRoadHeightTransition;
                if(onRoad)++roads;
                active=!onRoad&&truck.IsSpawned&&truck.IsEnabled&&Ordinary(truck)&&Segment(truck).HasValue;
                if(active)++drive;
            }
            else if(entry is Excavator e){++dig;rider=true;onRoad=e.IsDrivingOnRoad||e.IsInRoadHeightTransition;}
            else if(entry is TreeHarvester || entry is TreePlanter)
            {
                ++forest;rider=true;
                var v=(Vehicle)entry;
                onRoad=v.IsDrivingOnRoad||v.IsInRoadHeightTransition;
            }
            bool physical=entry is Transport || entry is MiniZipper;
            bool device=entry is Machine || entry is Storage || entry is Lift;
            if(physical)++belts;
            if(device)++plants;
            tight.Add(active,false);
            lanes.Add(active,physical);
            industry.Add(active,physical||device);
            ground.Add(rider&&!onRoad,physical||device);
            fleet.Add(rider,physical||device);
        }
        var b=new StringBuilder($"seg_items={list.Count} seg_trucks={trucks} seg_exc={dig} seg_tree={forest} "+
            $"seg_road={roads} seg_drive={drive} seg_native={belts} seg_devices={plants}");
        tight.Write(b,"tight");lanes.Write(b,"lane");industry.Write(b,"plant");
        ground.Write(b,"ground");fleet.Write(b,"fleet");
        return b.ToString();
    }
}
