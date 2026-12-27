using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi.Collections;
using Mafi.Core.Simulation;
using Mafi.Unity.Entities;

namespace CoISimProfiler;

internal static partial class WorldView
{
    // Share the existing transport thread pool. The update callback never
    // returns to the game while a lane can still touch a snapshot.
    internal static class ViewJobs
    {
        private static int mode,frames,rows,dirty,miss,animations,states,animMiss;
        private static long movementTime,animTime;
        private static bool busy;
        private static object? cache;
        private static bool distinct;
        private static Action<object,int,int,Work>? range,animate;
        private static Func<object,int,object>? readMb;
        private static readonly HashSet<object> unique=new HashSet<object>(new ReferenceIdentity());
        private static Work[] jobs=Array.Empty<Work>();
        private sealed class Work
        {
            internal int First,End;
            internal object Source=null!;
            internal LystStruct<int> Indices=new LystStruct<int>(512);
            internal readonly Action Execute;
            internal Action<object,int,int,Work> Body=null!;
            internal Work() { Execute=()=>Body(Source,First,End,this); }
        }
        internal static void Select(int flags) {mode=flags; BeginWindow();}
        internal static void BeginWindow()
        {
            frames=rows=dirty=miss=animations=states=animMiss=0;
            movementTime=animTime=0;
        }
        internal static string Report()
        {
            double ms=1000d/Stopwatch.Frequency;
            return FormattableString.Invariant($"vj_mode={mode} vj_calls={frames} vj_rows={rows} vj_dirty={dirty} vj_miss={miss} vj_move_ms={movementTime*ms:F4} vj_anim={animations} vj_states={states} vj_reject={animMiss} vj_anim_ms={animTime*ms:F4}");
        }
        internal static void Reset()
        {
            mode=0; cache=null; distinct=busy=false; unique.Clear();
            known=Array.Empty<EntitiesAnimationsUpdater.EntityAnimationsData>();
            nativeEntities.Clear(); nativeSources.Clear();
            animationData=animationPrep=null;
            jobs=Array.Empty<Work>(); range=animate=null; readMb=null;
            BeginWindow();
        }
        private static void Fork(object owner,int length,Action<object,int,int,Work> body)
        {
            if(jobs.Length!=lanes.Length+1)
                jobs=Enumerable.Range(0,lanes.Length+1).Select(i=>new Work()).ToArray();
            int count=jobs.Length;
            int started=0;
            busy=true;
            try
            {
                for(int i=count-1;i>=0;--i)
                {
                    var job=jobs[i];
                    job.Source=owner; job.First=length*i/count; job.End=length*(i+1)/count;
                    job.Indices.Clear();
                    job.Body=body;
                    if(i==0) job.Execute();
                    else
                    {
                        var lane=lanes[i-1];
                        lane.Error=null;
                        lane.Task=job.Execute;
                        lane.Start();
                        ++started;
                    }
                }
            }
            finally
            {
                for(int i=lanes.Length-started;i<lanes.Length;i++)
                    lanes[i].Wait();
                foreach(var lane in lanes) lane.Task=null;
                foreach(var job in jobs) job.Source=null!;
                busy=false;
            }
            foreach(var lane in lanes)
                if(lane.Error!=null) throw new InvalidOperationException("Snapshot worker failed",lane.Error);
        }

        // The renderer replaces its movement array as a unit. Check that
        // each writable MB has a single owner before borrowing the array.
        private static bool Check(Array data)
        {
            if(ReferenceEquals(cache,data)) return distinct;
            distinct=false;cache=data;
            unique.Clear();
            try
            {
                for(int i=0;i<data.Length;i++)
                {
                    var mb=readMb!(data,i);
                    if(mb==null || !unique.Add(mb)) return false;
                }
                return distinct=true;
            }
            finally { unique.Clear(); }
        }
        private static bool Movement(object owner,Array data,int[] moved,ref LystStruct<int> indices)
        {
            if((mode&1)==0) return false;
            long start=Stopwatch.GetTimestamp();
            if(!enabled || busy || lanes.Length==0 || data.Length<512 || moved==null ||
               moved.Length<data.Length || !Check(data)) { ++miss; return false; }
            Fork(owner,data.Length,range!);
            foreach(var job in jobs) indices.AddRange(job.Indices);
            ++frames; rows+=data.Length;dirty+=indices.Count;
            movementTime+=Stopwatch.GetTimestamp()-start;
            return true;
        }

        private static IEnumerable<CodeInstruction> Prepare(IEnumerable<CodeInstruction> input,ILGenerator il)
        {
            var c=input.ToList();
            if(c.Count<309 || c[42].opcode!=OpCodes.Ldc_I4_0 ||
                (c[56].operand as MethodInfo)?.Name!="SyncTextureOffsets" ||
                (c[100].operand as MethodInfo)?.Name!="Add" || c[110].opcode!=OpCodes.Blt ||
                !(c[65].operand is FieldInfo moved) || moved.FieldType!=typeof(int[]) ||
                !(c[46].operand is FieldInfo data) || data.Name!="m_transportsWithMovementCache")
                throw new NotSupportedException("Movement loop changed");
            // Insert behind the original resize. Both a completed parallel
            // pass and the unchanged serial pass reach BeltVisual.Consume.
            var done=il.DefineLabel();
            c[111].labels.Add(done);
            c.InsertRange(42,new[]{
                new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[42]),
                new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,data),
                new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldfld,moved),
                new CodeInstruction(OpCodes.Ldloc_2),CodeInstruction.Call(typeof(ViewJobs),nameof(Movement)),
                new CodeInstruction(OpCodes.Brtrue,done)});
            return c;
        }

        // Use the installed build's loop body unchanged. The outer range and
        // thread-local index list are the only replacements. No managed
        // reflection is used per transport or animation.
        private static Action<object,int,int,Work> Compile(MethodInfo method,bool movement)
        {
            var original=PatchProcessor.GetOriginalInstructions(method,out ILGenerator _);
            if(original.Count!=(movement?309:59)) throw new NotSupportedException("View loop length");
            var owner=method.DeclaringType!;
            var dm=new DynamicMethod("CSL_Slice_"+method.Name,null,
                new[]{typeof(object),typeof(int),typeof(int),typeof(Work)},owner,true);
            var il=dm.GetILGenerator();
            var locals=method.GetMethodBody()!.LocalVariables.Select(l=>il.DeclareLocal(l.LocalType,l.IsPinned)).ToArray();
            var labels=new Dictionary<Label,Label>();
            Label Map(Label source)
            {
                if(!labels.TryGetValue(source,out var v)) labels.Add(source,v=il.DefineLabel());
                return v;
            }
            void Emit(CodeInstruction i)
            {
                foreach(var label in i.labels) il.MarkLabel(Map(label));
                if(i.blocks.Count!=0) throw new NotSupportedException("View region");
                var op=i.opcode;
                if(op==OpCodes.Ldarg_0)
                {
                    il.Emit(op);
                    il.Emit(OpCodes.Castclass,owner);
                    return;
                }
                switch(i.operand)
                {
                    case null: il.Emit(op);break;
                    case LocalVariableInfo l: il.Emit(op,locals[l.LocalIndex]);break;
                    case FieldInfo f: il.Emit(op,f);break;
                    case Type t: il.Emit(op,t);break;
                    case MethodInfo m: il.Emit(op,m);break;
                    case ConstructorInfo ctor: il.Emit(op,ctor);break;
                    case Label mark: il.Emit(op,Map(mark));break;
                    case float value: il.Emit(op,value);break;
                    default: throw new NotSupportedException("View operand "+i);
                }
            }
            if(movement)
            {
                for(int i=0;i<6;i++) Emit(original[i]);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldflda,AccessTools.Field(typeof(Work),nameof(Work.Indices)));
                il.Emit(OpCodes.Stloc_2);
            }
            else
            {
                // Use the arrays already selected by the simulation thread.
                il.Emit(OpCodes.Ldsfld,AccessTools.Field(typeof(ViewJobs),nameof(animationData)));
                il.Emit(OpCodes.Castclass,locals[0].LocalType);
                il.Emit(OpCodes.Stloc_0);
                il.Emit(OpCodes.Ldsfld,AccessTools.Field(typeof(ViewJobs),nameof(animationPrep)));
                il.Emit(OpCodes.Castclass,locals[2].LocalType);
                il.Emit(OpCodes.Stloc_2);
            }
            il.Emit(OpCodes.Ldarg_1);
            for(int i=movement?43:11;i<=(movement?105:55);i++) Emit(original[i]);
            il.Emit(OpCodes.Ldarg_2);
            Emit(original[movement?110:57]);
            il.Emit(OpCodes.Ret);
            return (Action<object,int,int,Work>)dm.CreateDelegate(typeof(Action<object,int,int,Work>));
        }

        private static Array? animationData,animationPrep;
        private static EntitiesAnimationsUpdater.EntityAnimationsData[] known=Array.Empty<EntitiesAnimationsUpdater.EntityAnimationsData>();
        private static readonly HashSet<Type> nativeEntities=new HashSet<Type>();
        private static readonly HashSet<Type> nativeSources=new HashSet<Type>();
        private static bool Known(Type type,bool isEntity)
        {
            var memo=isEntity?nativeEntities:nativeSources;
            if(memo.Contains(type)) return true;
            if(type.Assembly!=typeof(SimLoopEvents).Assembly &&
               (!isEntity || type.Module.ModuleVersionId!=new Guid("937064c5-cd18-4a6c-a614-ea9432417bbb"))) return false;
            var contract=type.GetInterfaces().FirstOrDefault(t=>t.Assembly==typeof(SimLoopEvents).Assembly &&
                t.FullName==(isEntity?"Mafi.Core.Entities.IEntity":"Mafi.Core.Entities.Animations.IAnimationState"));
            if(contract==null) return false;
            var map=type.GetInterfaceMap(contract);
            int n=Array.FindIndex(map.InterfaceMethods,m=>m.Name==(isEntity?"get_IsEnabled":"GetState"));
            if(n<0) return false;
            var target=map.TargetMethods[n];
            if(target.Module.Assembly!=typeof(SimLoopEvents).Assembly || Harmony.GetPatchInfo(target)?.Owners.Count>0) return false;
            if(isEntity)
            {
                if(target.DeclaringType!.FullName!="Mafi.Core.Entities.Entity") return false;
            }
            else if(target.DeclaringType!.Namespace!="Mafi.Core.Entities.Animations" ||
                    !(target.DeclaringType.Name is "AnimationWithPauseState" or "LoopAnimationState" or
                       "RepeatAnimationState" or "SimpleAnimationState")) return false;
            memo.Add(type);
            return true;
        }
        private static bool Animation(object owner,EntitiesAnimationsUpdater.EntityAnimationsData[] data,int length,
                                      Array prep,int prepLength)
        {
            if((mode&2)==0) return false;
            long start=Stopwatch.GetTimestamp();
            if(!enabled || busy || lanes.Length==0 || length<256 || length!=prepLength ||
                length>data.Length || length>prep.Length) { ++animMiss; return false; }
            // The keyed list is rebuilt on add/remove, including same-size
            // swaps. Both prep buffers are created by the original Add call,
            // with one private States array per entity, per buffer.
            if(length!=known.Length) known=new EntitiesAnimationsUpdater.EntityAnimationsData[length];
            for(int i=0;i<length;i++)
            {
                var item=data[i];
                if(item==null) { ++animMiss;return false; }
                if(ReferenceEquals(item,known[i])) continue;
                if(item.Entity==null || !Known(item.Entity.GetType(),true)) { ++animMiss;return false; }
                foreach(var a in item.Animations)
                    if(a==null || a.AnimationState==null || !Known(a.AnimationState.GetType(),false))
                        { ++animMiss;return false; }
                known[i]=item;
            }
            animationData=data;animationPrep=prep;
            try { Fork(owner,length,animate!); }
            finally { animationData=animationPrep=null; }
            ++animations; states+=length;
            animTime+=Stopwatch.GetTimestamp()-start;
            return true;
        }
        private static IEnumerable<CodeInstruction> Animate(IEnumerable<CodeInstruction> input,ILGenerator il)
        {
            var c=input.ToList();
            if(c.Count!=59 || (c[3].operand as MethodInfo)?.Name!="GetValuesBackingArray" ||
                (c[8].operand as MethodInfo)?.Name!="GetPrepBackingArray" ||
                (c[32].operand as MethodInfo)?.Name!="GetState" ||
                c[58].opcode!=OpCodes.Ret) throw new NotSupportedException("Animation loop changed");
            var done=il.DefineLabel();
            c[58].labels.Add(done);
            c.InsertRange(10,new[]{
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldloc_0),new CodeInstruction(OpCodes.Ldloc_1),
                new CodeInstruction(OpCodes.Ldloc_2),new CodeInstruction(OpCodes.Ldloc_3),
                CodeInstruction.Call(typeof(ViewJobs),nameof(Animation)),new CodeInstruction(OpCodes.Brtrue,done)});
            return c;
        }
        internal static void Install(Harmony h,Type renderer)
        {
            var move=AccessTools.DeclaredMethod(renderer,"prepareTransportUpdates");
            var anim=AccessTools.DeclaredMethod(typeof(EntitiesAnimationsUpdater),"SimEndUpdate");
            if(renderer.Module.ModuleVersionId!=new Guid("d6fd86f8-e18d-414c-b2bb-afece8f0d7b3") ||
               Harmony.GetPatchInfo(anim)?.Owners.Count>0 ||
               Harmony.GetPatchInfo(move)?.Owners.Any(x=>x!="coisimlab.wave.pipe") == true)
                throw new NotSupportedException("View callbacks in use");
            var array=AccessTools.Field(renderer,"m_transportsWithMovementCache").FieldType;
            var item=array.GetElementType()!;
            var field=AccessTools.Field(item,"Mb");
            foreach(var target in new[]{AccessTools.DeclaredMethod(field.FieldType,"SyncTextureOffsets"),
                    AccessTools.DeclaredMethod(renderer,"IsBlueprint"),
                    AccessTools.PropertyGetter(field.FieldType,"MovementTextureOffsetFrom"),
                    AccessTools.PropertyGetter(field.FieldType,"MovementTextureOffsetTo")})
                if(target==null || Harmony.GetPatchInfo(target)?.Owners.Count>0)
                    throw new NotSupportedException("Movement conflict");
            var dm=new DynamicMethod("CSL_MovementMB",typeof(object),new[]{typeof(object),typeof(int)},renderer,true);
            var il=dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Castclass,array);il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldelema,item);il.Emit(OpCodes.Ldfld,field);il.Emit(OpCodes.Ret);
            readMb=(Func<object,int,object>)dm.CreateDelegate(typeof(Func<object,int,object>));
            range=Compile(move,true);animate=Compile(anim,false);
            h.Patch(move,transpiler:new HarmonyMethod(typeof(ViewJobs),nameof(Prepare)){priority=Priority.Last});
            h.Patch(anim,transpiler:new HarmonyMethod(typeof(ViewJobs),nameof(Animate)));
        }
    }
}
