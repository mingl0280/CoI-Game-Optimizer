using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Simulation;
using Mafi.Unity.InstancedRendering.Products;

namespace CoISimProfiler;

internal static partial class WorldView
{
    // All transport collection is finished before UpdateEndForUi returns.
    // Camera selection, grid mutation, geometry checks and stream ownership
    // are established on the simulation thread. Only the already validated
    // private ranges, ordered publish and renderer prep leave that thread.
    internal static class Overlap
    {
        [ThreadStatic] private static EventNonSaveable? dispatch,flight;
        [ThreadStatic] private static object? instance;
        [ThreadStatic] private static bool eligible;
        private static bool on;
        private static MethodInfo? target;
        private static Action<object>? prepare;
        private static readonly HashSet<MethodInfo> allow=new HashSet<MethodInfo>();
        private static readonly HashSet<object> trusted=new HashSet<object>(new ReferenceIdentity());
        private static Lane? coordinator;
        private static ProductsRenderer? stream;
        private static long since,wait,work,elapsed;
        private static int sent,finished,early,adjacent,fault;
        internal static void Select(bool active) {on=active; Begin();}
        internal static void Begin()
        {
            if(flight!=null)throw new InvalidOperationException("Unfinished transport pass");
            sent=finished=early=adjacent=fault=0;
            wait=work=elapsed=0;
        }
        internal static string Report()
        {
            double ms=1000d/Stopwatch.Frequency;
            return FormattableString.Invariant($"vo_mode={(on?1:0)} vo_sent={sent} vo_done={finished} vo_early={early} vo_peers={adjacent} vo_fail={fault} vo_wait_ms={wait*ms:F4} vo_work_ms={work*ms:F4} vo_span_ms={elapsed*ms:F4}");
        }
        internal static void Reset()
        {
            on=false;
            if(coordinator!=null)
            {
                Join(false);
                coordinator.Dispose();
                coordinator=null;
            }
            dispatch=flight=null;
            instance=stream=null;
            eligible=false;
            target=null; prepare=null;
            allow.Clear(); trusted.Clear();
            Begin();
        }

        internal static void GridSource(ISimLoopEvents sim,object renderer)
        {
            eligible=on && dispatch!=null && ReferenceEquals(instance,renderer) &&
                ReferenceEquals(sim.UpdateEndForUi,dispatch);
        }
        internal static bool Pending()=>flight!=null;
        private static void Complete()
        {
            try
            {
                ParallelFrame(stream!,since);
                prepStart=Stopwatch.GetTimestamp();
                prepare!(parent);
                EndPrep();
            }
            finally
            {
                work+=Stopwatch.GetTimestamp()-since;
                stream=null;
                parent=null!;
                camera=null!;
            }
        }
        internal static bool Submit(ProductsRenderer owner,long start)
        {
            if(!eligible || !on || flight!=null || dispatch==null || !ReferenceEquals(instance,parent))return false;
            if(coordinator==null) coordinator=new Lane(0){Task=Complete};
            flight=dispatch;
            since=start;
            stream=owner;
            coordinator.Error=null;
            coordinator.Start();
            ++sent;
            return true;
        }
        private static void Join(bool fence)
        {
            if(flight==null)return;
            long stamp=Stopwatch.GetTimestamp();
            coordinator!.Wait();
            long now=Stopwatch.GetTimestamp();
            wait+=now-stamp;
            elapsed+=now-since;
            flight=null;
            if(fence)++early;
            ++finished;
            if(coordinator.Error!=null)
            {
                // Do not replay after any visible mutation, or charge a
                // worker exception to the next subscriber in the event.
                on=false;++fault;
                Log.Exception(coordinator.Error,"[CSL] transport frame worker");
                coordinator.Error=null;
            }
        }
        private static bool Single(Action cb)=>cb.GetInvocationList().Length==1;
        private static void Invoke(Action cb,EventNonSaveable evt)
        {
            if(flight!=null)
            {
                // Also fence any re-entrant event before its first callback.
                if(!ReferenceEquals(evt,flight) || (!trusted.Contains(cb) &&
                    !(allow.Contains(cb.Method) && Single(cb) && trusted.Add(cb)))) Join(true);
                else ++adjacent;
            }
            if(!on || !enabled || dispatch!=null || cb.Target?.GetType()!=target?.DeclaringType ||
               cb.Method!=target || !Single(cb))
            {
                cb();
                return;
            }
            dispatch=evt;
            instance=cb.Target;
            eligible=false;
            try { cb(); }
            finally { dispatch=null;instance=null;eligible=false; }
        }
        private static void FinishEvent(EventNonSaveable evt)
        {
            if(ReferenceEquals(evt,flight))Join(false);
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> input)
        {
            var c=input.ToList();
            var call=c.Single(v=>v.Calls(AccessTools.Method(typeof(Action),nameof(Action.Invoke))));
            var stop=c.Single(v=>v.opcode==OpCodes.Endfinally);
            // Fence on entry to the enumerator's finally, even if a mod
            // throws or the iterator is invalidated. Do not touch catch.
            var cleanup=c.Single(v=>v.blocks.Any(b=>b.blockType==ExceptionBlockType.BeginFinallyBlock));
            if(c.IndexOf(call)>=c.IndexOf(cleanup) || c.IndexOf(cleanup)>=c.IndexOf(stop) ||
               call.blocks.Count!=0 || call.opcode!=OpCodes.Callvirt)throw new NotSupportedException("Unknown event cleanup");
            c.InsertRange(c.IndexOf(cleanup),new[]{
                new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(cleanup).MoveBlocksFrom(cleanup),
                CodeInstruction.Call(typeof(Overlap),nameof(FinishEvent))});
            c.Insert(c.IndexOf(call),new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(call));
            call.opcode=OpCodes.Call;
            call.operand=AccessTools.Method(typeof(Overlap),nameof(Invoke));
            return c;
        }
        internal static void Install(Harmony h)
        {
            var u=typeof(ProductsRenderer).Assembly;
            var type=u.GetType(RendererName,true)!;
            target=AccessTools.DeclaredMethod(type,"updateSimEnd");
            var prep=AccessTools.DeclaredMethod(type,"prepareTransportUpdates");
            var evt=AccessTools.DeclaredMethod(typeof(EventNonSaveable),nameof(EventNonSaveable.Invoke));
            if(!CellOpt.Supported(u.ManifestModule.ModuleVersionId,typeof(SimLoopEvents).Module.ModuleVersionId,
                   typeof(EventNonSaveable).Module.ModuleVersionId) || evt.GetMethodBody()?.GetILAsByteArray()?.Length!=95 ||
               Harmony.GetPatchInfo(evt)?.Owners.Any(x=>!x.StartsWith("coisimlab.",StringComparison.Ordinal))==true)
                throw new NotSupportedException("Unknown transport event");
            // No registered peer here writes products or transport MBs.
            // Whitelist method identities, never by a delegate's short name.
            void Peer(Assembly a,string name,string method)
            {
                var t=a.GetType("Mafi.Unity."+name);
                if(t==null)return;
                var m=AccessTools.DeclaredMethod(t,method,Type.EmptyTypes);
                if(m!=null && m.ReturnType==typeof(void) && !(Harmony.GetPatchInfo(m)?.Owners.Count>0))
                    allow.Add(m);
            }
            Peer(u,"Ui.Controllers.Bridges.PathFindingBridgePreview","simUpdateRegular");
            Peer(u,"Ui.Controllers.PathFindingTransportPreview","simUpdateRegular");
            Peer(u,"Ui.Controllers.Trains.PathFindingTrainTrackPreview","simUpdateRegular");
            Peer(u,"Ui.Controllers.Trains.TrainTrackDirectionController","simUpdate");
            foreach(var dlc in AppDomain.CurrentDomain.GetAssemblies())
                if(dlc.GetName().Name=="Mafi.TrainsDlc.Unity" &&
                   dlc.ManifestModule.ModuleVersionId==new Guid("4a56cefb-e709-4a5d-8883-213bf5e257e2"))
                    Peer(dlc,"Ui.TrainTrackElectrificationUpgradeController","simUpdate");
            Peer(u,"Terrain.TerrainRenderer","simUpdate");
            Peer(u,"Terrain.WaterRendererFft","simUpdate");
            Peer(u,"Audio.Engine.SoundEngine","simAggregate");
            var dm=new DynamicMethod("CSL_TransportPrep",null,new[]{typeof(object)},type,true);
            var il=dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass,type);
            il.Emit(OpCodes.Call,prep);
            il.Emit(OpCodes.Ret);
            prepare=(Action<object>)dm.CreateDelegate(typeof(Action<object>));
            h.Patch(evt,transpiler:new HarmonyMethod(typeof(Overlap),nameof(Rewrite)){priority=Priority.Last});
        }
    }
}
