using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;

namespace CoISimProfiler;

internal static partial class Flux
{
    private static readonly AccessTools.FieldRef<Transport,int> Gap = Field<Transport,int>("m_firstMovableProduct");
    private static readonly AccessTools.StructFieldRef<ProductivityCounter,int> Left =
        AccessTools.StructFieldRefAccess<ProductivityCounter,int>("m_lastMonthCounter");
    private static readonly AccessTools.StructFieldRef<ProductivityCounterHistory.Data,ulong> Raw =
        AccessTools.StructFieldRefAccess<ProductivityCounterHistory.Data,ulong>("RawData");
    private static readonly AccessTools.StructFieldRef<TransportedProductMutable,uint> Members =
        AccessTools.StructFieldRefAccess<TransportedProductMutable,uint>("m_memberSlots");

    // Outside the measured interval. Complement the queue, hub, inventory
    // and energy signatures with counters that silent rejections can change.
    internal static string Snapshot(LystMutableDuringIter<IEntityWithSimUpdate> entries)
    {
        // The snapshot copies the private counter directly. Synchronize
        // pending native additions just as the public getters do.
        FluxInline.Turn.Vault.Publish();
        ulong hash=14695981039346656037UL;
        void Add(long value) => hash=unchecked((hash^(ulong)value)*1099511628211UL);
        for(int i=0;i<entries.Count;++i)
        {
            var row=entries[i];
            if(row==null || row.IsDestroyed) continue;
            if(row is Transport t)
            {
                Add(t.Id.Value); Add(t.ProductsStateVersion); Add(t.MovedStepsTotal);
                Add(t.IsMoving?1:0); Add(Low(t)?1:0); Add(Pending(t)?1:0);
                Add(Stop(t)); Add(Packed(t)?1:0); Add(Gap(t));
                var counter=Count(t);
                var monthly=counter.OngoingMonthlyData;
                Add(Left(ref counter)); Add(unchecked((long)Raw(ref monthly)));
                Add(counter.HistoricData?.Version??-1);
                var exit=t.RecentlyExitedProduct;
                if(!exit.HasValue) Add(-1);
                else
                {
                    var p=exit.Value.Product;
                    Add(exit.Value.ExitStep.Value); Add(p.SlimId.Value); Add(p.QuantityAndData);
                    Add(p.TrajectoryIndexRelative); Add(p.SeqNumber); Add(Members(ref p));
                }
            }
            else if(row is MiniZipper z)
            {
                Add(z.Id.Value); Add(Total(z).Value); Add(Stamp(z).Value);
                var times=Times(z);
                Add(times?.Length??-1);
                if(times!=null) foreach(var at in times) Add(at.Value);
            }
        }
        return "flux_sig="+hash.ToString("x16");
    }
}
