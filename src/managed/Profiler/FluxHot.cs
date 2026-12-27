using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Output=Mafi.Core.Factory.Machines.Machine.MachineOutputBuffer;

namespace CoISimProfiler;

internal static partial class Flux
{
    // Typed, in-order runs. A continuation is never entered after a visible
    // side effect. In particular an unrecognized consumer or a notification
    // edge stops the run BEFORE CanConsume. Readers including inlined getters
    // see the real fields even in a callback in the very next row.
    internal static class Hot
    {
        internal static int mode;
        internal static long visits,rows,charged,rest,closed,hits,asked,build,run,dispatch,hotTicks;
        private static readonly AccessTools.FieldRef<Transport,Option<IElectricityConsumer>> Client=Field<Transport,Option<IElectricityConsumer>>("m_electricityConsumer");
        private static readonly AccessTools.FieldRef<Transport,bool> Tolerate=Field<Transport,bool>("m_canWorkOnLowPower");
        private static readonly AccessTools.FieldRef<ElectricityConsumer,int> Prior=Field<ElectricityConsumer,int>("m_ticksWithoutPower");
        private static readonly AccessTools.FieldRef<Output,IoPortData> OutPort=Field<Output,IoPortData>("m_portFast");
        private static readonly Action<ProductBuffer> Rotate=(Action<ProductBuffer>)AccessTools.DeclaredMethod(typeof(ProductBuffer),"AdvanceMixedMemberRotation").CreateDelegate(typeof(Action<ProductBuffer>));

        internal static void Select(int flags)
        {
            mode=flags;
            visits=rows=charged=rest=closed=hits=asked=build=run=dispatch=hotTicks=0;
        }
        internal static string Report()
        {
            double k=1000d/Stopwatch.Frequency;
            return FormattableString.Invariant($"hot_mode={mode} hot_groups={visits} hot_rows={rows} hot_charge={charged} hot_rest={rest} hot_closed={closed} hot_known={hits} hot_ask={asked} hot_prepare_ms={build*k:F5} hot_dispatch_ms={dispatch*k:F5} hot_pump_ms={hotTicks*k:F5} hot_trials={run}");
        }
        internal static void Install(Harmony owner)
        {
            foreach(int id in new[]{0x8046,0x8ac0,0x8aba,0x8abc,0x8ad2,0x700a,0x700f,0x7013,0x894f,0x938d})
                Clean((MethodInfo)typeof(Transport).Module.ResolveMethod(0x06000000|id)!);
            owner.Patch(Clean(AccessTools.DeclaredMethod(typeof(Hot),nameof(Pump))),transpiler:new HarmonyMethod(typeof(Hot),nameof(Fields)));
        }
        private static IEnumerable<CodeInstruction> Fields(IEnumerable<CodeInstruction> instructions)
        {
            var names=new Dictionary<string,string> {
                [nameof(Client)]="m_electricityConsumer",[nameof(Tolerate)]="m_canWorkOnLowPower",
                [nameof(Prior)]="m_ticksWithoutPower",[nameof(Low)]="m_powerLow",[nameof(Count)]="m_productivityCounter"
            };
            FieldInfo? field=null;
            int changed=0;
            foreach(var a in instructions)
            {
                if(a.opcode==OpCodes.Ldsfld && a.operand is FieldInfo f &&
                   (f.DeclaringType==typeof(Hot) || f.DeclaringType==typeof(Flux)) && names.ContainsKey(f.Name))
                {
                    Require(field==null,"nested hot field");
                    field=f;
                    a.opcode=OpCodes.Nop; a.operand=null;
                }
                else if(a.opcode==OpCodes.Callvirt && a.operand is MethodInfo m && m.Name=="Invoke" && m.ReturnType.IsByRef)
                {
                    Require(field!=null && field.FieldType==m.DeclaringType,"hot reference");
                    var actual=AccessTools.Field(m.GetParameters()[0].ParameterType,names[field!.Name]);
                    Require(!actual.IsStatic && m.ReturnType==actual.FieldType.MakeByRefType(),"hot ABI");
                    a.opcode=OpCodes.Ldflda; a.operand=actual;
                    field=null;
                    ++changed;
                }
                yield return a;
            }
            Require(field==null && changed==5,"hot binding count");
        }

        // No callbacks or topology changes within a run. The starting index
        // belongs to the enumerator and the final index to the stock suffix.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Pump(object graph,ref int index,int limit,IEntityWithSimUpdate[] items)
        {
            var g=(Map)graph;
            var op=g.Program;
            var expected=g.Owners;
            int n=Math.Min(limit,op.Length);
            int start=index;
            ++visits;
            while(index<n)
            {
                int i=index;
                var step=op[i];
                if(step==Op.Live || !ReferenceEquals(expected[i],items[i])) break;
                var e=(Entity)expected[i];
                if(e.IsDestroyed) break;
                if(step==Op.FreeHub) ++freeZ;
                else if(step==Op.FullHub) ++fullZ;
                else if(step==Op.DeviceHub)
                {
                    if(!g.Still(i)) { g.Write(e); break; }
                    ++Circuit.hubs;
                }
                else
                {
                    var b=(Transport)e;
                    if(!b.IsEnabled) break;
                    if(step==Op.FreeBelt) ++freeT;
                    else
                    {
                        if(b.IsProductsRemovalInProgress) break;
                        var power=Client(b).ValueOrNull;
                        bool low=false;
                        if(power!=null)
                        {
                            if(!(power is ElectricityConsumer p) || p.GetType()!=typeof(ElectricityConsumer)) break;
                            low=p.PowerCharged.Value<p.PowerRequired.Value;
                            if(!Tolerate(b) && (low || p.NotEnoughPower || Prior(p)!=0)) break;
                        }
                        if(step==Op.DeviceBelt)
                        {
                            if(!g.Still(i)) { g.Write(b); break; }
                            ++Circuit.belts;
                        }
                        else ++fullT;
                        if(power!=null) { ++charged; Low(b)=low; }
                    }
                    Count(b).ReportCategoryB();
                    ++rest;
                }
                ++index;
            }
            rows+=index-start;
        }

        internal static bool Held(Output output)
        {
            var g=map;
            if((mode&2)==0 || !busy || g==null || g.Invalid) return false;
            ++asked;
            ref var port=ref OutPort(output);
            if(!port.IsValid || !g.Observe(port)) return false;
            // The stock one-port reply still rotates even on early refusal.
            Rotate(output);
            ++closed;
            return true;
        }
    }
    private sealed partial class Map
    {
        private int[]? outlet;
        internal bool Observe(IoPortData port)
        {
            var peer=port.ConnectedTo.ValueOrNull;
            int j=Find(peer);
            if(j<0 || peer!.IsDestroyed) return false;
            int token=port.ConnectedPortToken.PortIndex+1;
            var markers=outlet??=new int[Owners.Length];
            if(watching[j] && markers[j]==token) { ++Hot.hits; return true; }
            if(!Blocked(port,Last)) return false;
            watching[j]=true;
            if(peer is Mafi.Core.Factory.Zippers.MiniZipper z) quantities[j]=Total(z).Value;
            markers[j]=token;
            return true;
        }
    }
}
