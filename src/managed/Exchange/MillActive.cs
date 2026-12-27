using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Animations;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Machines;
using Animations=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Entities.Animations.IAnimationStateImpl>;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Mill
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct StateItem
        {
            internal IntPtr Identity,Destination,Arg,Mult;
            internal int Kind,Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Work
        {
            internal IntPtr AnimRef,StatesRef,Paused,Util,HasUtil,Progress,HasProgress;
            internal IntPtr Utilization,Speed,Category,LowPower,LowCompute,RefillPower,RefillCompute;
            internal IntPtr Consumed,Bucket;
            internal IntPtr Animator,States;
            internal IntPtr* Elements;
            internal StateItem* Items;
            internal int Count,MaxPower,MaxCompute,Reserved;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int VerifyWork(int item,int run);
        private static bool canWork;
        private static long equipped,committed;
        private static bool useWork=true;
        // Called only between steps. Sharing a lease keeps the structural
        // map, pins, port latches and output cursors unchanged on a switch.
        internal static void WorkMode(bool on)
        {
            useWork=on;
            if(live==null) return;
            var rows=live.Rows;
            for(int i=0;i<rows.Length;i++)
                if(rows[i].Run!=IntPtr.Zero) rows[i].Reserved=on?0:1;
        }
        private static bool VerifyActive()
        {
            if(typeof(Percent).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") ||
               Percent.Hundred.RawValue!=100000 || !Percent.FromRaw(99900).IsNearHundred ||
               Percent.FromRaw(99899).IsNearHundred ||
               ResidentLibrary.Bind<VerifyWork>("mill_work_abi")(sizeof(StateItem),sizeof(Work))!=0x6407) return false;
            foreach(int token in new[]{0x8ad0,0x8adf,0x8cd7,0x9070,0x9bc3,0x9bd2,0x9bdb,0x9be3,0x11be,0x88c2,0x88c4})
            {
                var m=typeof(Machine).Module.ResolveMethod(0x06000000|token)!;
                if(Harmony.GetPatchInfo(m)?.Owners.Count>0) return false;
                foreach(var op in PatchProcessor.GetOriginalInstructions(m))
                    if(op.operand is MethodInfo child && child.DeclaringType!=typeof(Log) &&
                       Harmony.GetPatchInfo(child)?.Owners.Count>0) return false;
            }
            return A.Animate!=null && A.PowerLimit>0 && A.ComputeLimit>0;
        }
        private static class A
        {
            private static string Name(Type type)=>typeof(Percent?).GetFields(BindingFlags.NonPublic|BindingFlags.Instance)
                .Single(f=>f.FieldType==type).Name;
            private static int Limit(string field)=>((Duration)AccessTools.Field(typeof(Machine),field).GetValue(null)!).Ticks;
            internal static readonly int PowerLimit=Limit("MaxDurationWithNoPower");
            internal static readonly int ComputeLimit=Limit("MaxDurationWithNoComputing");
            internal static readonly Read<Machine> Provider=Compile<Machine>("r:<AnimationStatesProvider>k__BackingField");
            internal static readonly Read<Machine> Main=Compile<Machine>(
                "i:m_lastWorkUtilization/RawValue","i:<SpeedFactor>k__BackingField/RawValue",
                "s:m_productivityCounter/m_monthly/CategoryA","i:m_lowPowerChargeLeft/Ticks","i:m_lowComputingChargeLeft/Ticks",
                "i:m_speedOnLowPower/RawValue","i:m_speedOnLowComputing/RawValue");
            internal static readonly Read<ElectricityConsumer> Meter=Compile<ElectricityConsumer>(
                "b:<DidConsumeLastTick>k__BackingField","i:m_consumedInBucket");
            internal static readonly Read<AnimationStatesProvider> Animate=Compile<AnimationStatesProvider>(
                "r:m_animationStatesImpl/m_items","b:m_isPaused",
                "i:m_utilization/"+Name(typeof(Percent))+"/RawValue","b:m_utilization/"+Name(typeof(bool)),
                "i:m_progress/"+Name(typeof(Percent))+"/RawValue","b:m_progress/"+Name(typeof(bool)));
            internal static readonly AccessTools.FieldRef<AnimationStatesProvider,Animations> States=Field<AnimationStatesProvider,Animations>("m_animationStatesImpl");
            internal static readonly FieldInfo Data=AccessTools.Field(typeof(Animations),"m_items");
            internal static readonly Read<SimpleAnimationState> Simple=Compile<SimpleAnimationState>("i:m_progress/RawValue");
            internal static readonly Read<LoopAnimationState> Loop=Compile<LoopAnimationState>(
                "i:m_speed/RawValue","i:m_baseSpeed/RawValue","i:m_speedMult");
            internal static readonly Read<RepeatAnimationState> Repeat=Compile<RepeatAnimationState>(
                "i:m_currDuration/Ticks","i:m_currentProcessDuration/Ticks");
            internal static readonly Read<AnimationWithPauseState> Pause=Compile<AnimationWithPauseState>(
                "i:m_currDuration/Ticks","i:m_currentProcessDuration/Ticks");
            internal static readonly Func<IAnimationStateImpl[],IntPtr> First=Start();
            private static Func<IAnimationStateImpl[],IntPtr> Start()
            {
                var dm=new DynamicMethod("Mill_States",typeof(IntPtr),new[]{typeof(IAnimationStateImpl[])},typeof(Mill),true);
                var il=dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldelema,typeof(IAnimationStateImpl)); il.Emit(OpCodes.Conv_I); il.Emit(OpCodes.Ret);
                return (Func<IAnimationStateImpl[],IntPtr>)dm.CreateDelegate(typeof(Func<IAnimationStateImpl[],IntPtr>));
            }
        }

        private sealed partial class Lease
        {
            // Allocate by machine count, not the length of the full roster.
            // No managed references, and nothing is retained across a lease.
            private void BindWork()
            {
                int size=0;
                foreach(var m in Owners) if(m!=null) ++size;
                if(size==0) return;
                var work=new Work[size];
                var items=new StateItem[checked(8*size)];
                Pin(work); Pin(items);
                fixed(Work* basePtr=work)
                fixed(StateItem* first=items)
                {
                    int offset=0;
                    for(int i=0;i<Owners.Length;++i)
                    {
                        var m=Owners[i];
                        if(m==null) continue;
                        var a=basePtr+offset;
                        if(Attach(m,ref Rows[i],a,first+8*offset)) { ++equipped; ++offset; }
                        else *a=default;
                    }
                }
            }
            private bool Attach(Machine m,ref Row row,Work* a,StateItem* items)
            {
                var anim=m.AnimationStatesProvider;
                if(row.Broken==IntPtr.Zero || anim==null || anim.GetType()!=typeof(AnimationStatesProvider)) return false;
                if(row.Meter!=IntPtr.Zero)
                {
                    if(row.Charge==IntPtr.Zero || !(Source(m).ValueOrNull is ElectricityConsumer c)) return false;
                    A.Meter(c,&a->Consumed);
                }
                var list=(IAnimationStateImpl[]?)A.Data.GetValue(A.States(anim));
                if(list==null || list.Length>8 || list.GetType()!=typeof(IAnimationStateImpl[])) return false;
                Pin(anim); Pin(list);
                A.Provider(m,&a->AnimRef);
                A.Animate(anim,&a->StatesRef);
                A.Main(m,&a->Utilization);
                a->Animator=*(IntPtr*)a->AnimRef;
                a->States=*(IntPtr*)a->StatesRef;
                a->MaxPower=A.PowerLimit;
                a->MaxCompute=A.ComputeLimit;
                a->Count=list.Length;
                a->Items=items;
                if(list.Length!=0) a->Elements=(IntPtr*)A.First(list);
                for(int j=0;j<list.Length;j++)
                {
                    var state=list[j];
                    if(state==null) return false;
                    Pin(state);
                    var t=state.GetType();
                    var b=items+j;
                    b->Identity=a->Elements[j];
                    if(t==typeof(SimpleAnimationState)) { A.Simple((SimpleAnimationState)state,&b->Destination); b->Kind=1; }
                    else if(t==typeof(LoopAnimationState)) { A.Loop((LoopAnimationState)state,&b->Destination); b->Kind=2; }
                    else if(t==typeof(RepeatAnimationState)) { A.Repeat((RepeatAnimationState)state,&b->Destination); b->Kind=3; }
                    else if(t==typeof(AnimationWithPauseState)) { A.Pause((AnimationWithPauseState)state,&b->Destination); b->Kind=4; }
                    else return false;
                }
                row.Run=(IntPtr)a;
                row.Reserved=useWork?0:1;
                return true;
            }
        }
    }
}
