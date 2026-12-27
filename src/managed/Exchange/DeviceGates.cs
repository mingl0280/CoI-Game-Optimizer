using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Output=Mafi.Core.Factory.Machines.Machine.MachineOutputBuffer;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    // A refusal is scoped to the exact physical inlet. We cannot reuse a
    // hub refusal across a tick boundary unless its reserve is occupied.
    // A full belt tail can make room by translation, even though the
    // remote source has no local subscriber in 'first'. Clear on motion.
    private ushort[]? latched;
    internal static class DeviceGates
    {
        private static int mode;
        private static long attempts,rejected,cached,checkedLive,errors,multi,rotations;
        internal const int Factory=1,Docks=2;
        internal static void Select(int active)
        {
            mode=active;
            attempts=rejected=cached=checkedLive=errors=multi=rotations=0;
        }
        internal static string Report()=>
            $"dg_mode={mode} dg_attempts={attempts} dg_held={rejected} dg_hits={cached} dg_checks={checkedLive} dg_errors={errors} dg_multi={multi} dg_rotations={rotations}";
        internal static void Begin(FluxInline lane)
        {
            if(mode!=0 && lane.latched==null) lane.latched=new ushort[lane.nodes.Length];
        }
        private static readonly AccessTools.FieldRef<ProductBuffer,int> Rotation=Field<ProductBuffer,int>("m_memberRotation");
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool MachineSend(Output o)
        {
            if((mode&Factory)==0) return false;
            ref var single=ref Exchange.Outlet(o);
            if(single.IsValid)
            {
                if(!Closed(ref single)) return false;
            }
            else
            {
                ref var all=ref Exchange.Multi(o);
                ref int prev=ref Exchange.Previous(o);
                if(all.Count==0) return false;
                ++multi;
                for(int j=0;j<all.Count && o.Quantity.IsPositive;++j)
                {
                    prev=unchecked(prev+1)%all.Count;
                    var port=all[prev];
                    if(!Closed(ref port)) Exchange.Original(o,port);
                }
            }
            ref var hash=ref Rotation(o);
            hash=unchecked(hash+1);
            ++rotations;
            return true;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Dock(ref IoPortData port)=>(mode&Docks)!=0 && Closed(ref port);
        private static bool Closed(ref IoPortData port)
        {
            var net=Exchange.current;
            if(net==null || net.cancelled || net.latched==null) return false;
            var target=port.ConnectedTo.ValueOrNull;
            if(!(target is Transport) && !(target is MiniZipper)) return false;
            int i=net.Find(target.Id.Value);
            if(i<0 || !ReferenceEquals(target,(object?)net.belts[i]??net.hubs[i])) return false;
            int index=port.ConnectedPortToken.PortIndex;
            ref var mark=ref net.latched[i];
            ++attempts;
            if(mark==index+1)
            {
                ++cached;
                if((cached&511)==0)
                {
                    ++checkedLive;
                    if(net.Open(i,index))
                    {
                        ++errors;
                        mark=0;
                        return false;
                    }
                }
            }
            else
            {
                if(net.Open(i,index)) return false;
                if(net.modes[i]>0 && net.Stable(i)) mark=(ushort)(index+1);
            }
            ++rejected;
            return true;
        }
    }
}
