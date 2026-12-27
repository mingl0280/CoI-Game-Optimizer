using System;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Core.Factory;
using Mafi.Core.Factory.Transports;

namespace CoISimProfiler;

internal static partial class Flux
{
    internal static partial class Ordered
    {
        private static bool flights;
        private static long advances;
        private static Action<Transport> advance=null!;
        internal static void Flight(bool on)
        {
            if(flights!=on) Invalidate();
            flights=on;
        }
        private static void BindAdvance()
        {
            var t=typeof(Transport);
            var report=Clean(AccessTools.DeclaredMethod(typeof(ProductivityCounter),"ReportCategoryA"));
            foreach(var name in new[]{"ProductsIndexBase","MovedStepsTotal"})
            {
                Clean(AccessTools.PropertyGetter(t,name));
                Clean(AccessTools.PropertySetter(t,name));
            }
            foreach(var method in new[]{"moveAllProducts","normalizeProductIndices"})
                Clean(AccessTools.DeclaredMethod(t,method));
            var dm=new DynamicMethod("CSL_FlightAdvance",typeof(void),new[]{t},typeof(Flux),true);
            var il=dm.GetILGenerator();
            // No port, product, power, animation, notification or normalization
            // work is due before the horizon. Write the real four fields now.
            foreach(var name in new[]{"<ProductsIndexBase>k__BackingField","<MovedStepsTotal>k__BackingField"})
            {
                var field=AccessTools.Field(t,name);
                Require(field!=null && field.FieldType==typeof(int) && !field.IsStatic,name);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldfld,field!);
                il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stfld,field!);
            }
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld,AccessTools.Field(t,"<IsMoving>k__BackingField"));
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldflda,AccessTools.Field(t,"m_productivityCounter"));
            il.Emit(OpCodes.Call,report); il.Emit(OpCodes.Ret);
            advance=(Action<Transport>)dm.CreateDelegate(typeof(Action<Transport>));
        }
        private sealed partial class Track
        {
            private int[]? distance;
            private void SeedMoves()
            {
                distance=new int[Graph.Program.Length];
                for(int i=0;i<distance.Length;++i)
                    if(Graph.Owners[i] is Transport b) BeginMove(i,b);
            }
            internal void BeginMove(int i,Transport b)
            {
                if(Graph.Program[i]!=Op.Live || b.GetType()!=typeof(Transport) || b.IsDestroyed ||
                    !b.IsEnabled || Pending(b) || b.RecentlyExitedProduct.HasValue ||
                    Power(b).HasValue || b.IsTooLongTransportNotificationOn || b.IsProductsRemovalInProgress)
                    return;
                int id=b.Id.Value;
                if((uint)id>=(uint)ids.Length || ids[id]!=i+1) return;
                var queue=b.TransportedProducts;
                if(queue.Count==0) return;
                int basis=b.ProductsIndexBase;
                if((uint)basis>=32766u) return;
                long left=(long)Stop(b)-basis-queue[0].TrajectoryIndexRelative;
                if(left<=0) return;
                // The stock normalization tick (base becomes 32767) is live.
                distance![i]=(int)Math.Min(32766-basis,left);
                uint bit=1u<<(i&31);
                live[i>>5]&=~bit;
                idle[i>>5]|=bit;
            }
            private void EndMove(int i)
            {
                distance![i]=0;
                uint bit=1u<<(i&31);
                live[i>>5]|=bit;
                idle[i>>5]&=~bit;
            }
        }
    }
}
