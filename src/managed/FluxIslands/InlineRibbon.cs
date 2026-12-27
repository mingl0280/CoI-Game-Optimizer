using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Factory;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Ports;
using Mafi.Core.Ports.Io;
using Meter=Mafi.Core.Factory.ElectricPower.ElectricityConsumer;
using Inlet=Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    // The layout follows the real cursor, including noncontiguous slices.
    // No cached inventory answers: even a full proof must see a replacement
    // slot, a changed first match, registration, capacity or a raw write.
    private struct Cell
    {
        internal Transport? Belt;
        internal Meter? Power;
        internal Machine? Machine;
        internal int Edge,Proof;
    }
    private Cell[]? ribbon;
    // Only external links participate in a stable Z proof. Keep them in
    // their exact source order. Their token and receiver are structural,
    // while all quantities and early responses remain live.
    private struct Outside
    {
        internal IEntityWithPortsEarlyExit? Gate;
        internal IoPortToken Port;
        internal int Proof,Edge;
    }
    private Outside[]? outside;

    internal static partial class Ribbon
    {
        internal const int Pack=1,Door=2,Motion=4,Front=8,Links=128;
        internal static int Mode;
        internal static long rows,direct,failed,last,charges,moving,empty,skip,spans,relays;
        internal static void Select(int mode)
        {
            if(mode!=0 && ((mode&Pack)==0 || (uint)mode>255 || (mode&Wait)!=0 && (mode&Pair)==0))
                throw new ArgumentOutOfRangeException(nameof(mode));
            Prepare(mode);
            Mode=mode;
            rows=direct=failed=last=charges=moving=empty=skip=spans=relays=0;
        }
        internal static string Report()=>
            $"rb_mode={Mode} rb_rows={rows} rb_spans={spans} rb_direct={direct} rb_fallback={failed} rb_roll={last} rb_paid={charges} rb_slide={moving} rb_empty={empty} rb_skip={skip} rb_links={relays}"+ParallelReport();
        internal static void Install(Harmony owner)
        {
            var dispatch=AccessTools.DeclaredMethod(typeof(FluxInline),nameof(Dispatch));
            var prior=Harmony.GetPatchInfo(dispatch);
            if(prior==null || prior.Owners.Count!=1 || !prior.Owners.Contains(owner.Id))
                throw new NotSupportedException("Install Inline before Ribbon");
            foreach(string name in new[]{"ReportCategoryA","ReportCategoryB","saveMonthlyData"})
                Check(AccessTools.DeclaredMethod(typeof(ProductivityCounter),name));
            foreach(string name in new[]{"CanConsume","TryConsume","updateNotification","get_NotEnoughPower",
                "get_PowerCharged","set_PowerCharged","get_PowerRequired","set_DidConsumeLastTick"})
                Check(AccessTools.DeclaredMethod(typeof(Meter),name));
            foreach(string name in new[]{"ProductsIndexBase","MovedStepsTotal","IsMoving"})
            {
                Check(AccessTools.PropertyGetter(typeof(Transport),name));
                Check(AccessTools.PropertySetter(typeof(Transport),name));
            }
            var runner=AccessTools.DeclaredMethod(typeof(FluxInline),nameof(CommitCells));
            Check(runner);
            InstallPair(owner);
            owner.Patch(runner,transpiler:new HarmonyMethod(typeof(Ribbon),nameof(Lower)));
            owner.Patch(dispatch,transpiler:new HarmonyMethod(typeof(Ribbon),nameof(Entry)){priority=Priority.Last});
            Select(0);
        }
        private static void Check(MethodInfo method)
        {
            if(method==null || Harmony.GetPatchInfo(method)?.Owners.Count>0)
                throw new NotSupportedException("Ribbon precondition "+method);
        }
        private static IEnumerable<CodeInstruction> Entry(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
        {
            var normal=generator.DefineLabel();
            yield return new CodeInstruction(OpCodes.Ldsfld,AccessTools.Field(typeof(Ribbon),nameof(Mode)));
            yield return new CodeInstruction(OpCodes.Brfalse,normal);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return new CodeInstruction(OpCodes.Ldarg_2);
            yield return new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(FluxInline),nameof(CommitCells)));
            yield return new CodeInstruction(OpCodes.Ret);
            bool first=true;
            foreach(var ins in instructions)
            {
                if(first) { ins.labels.Add(normal); first=false; }
                yield return ins;
            }
            if(first) throw new NotSupportedException("Empty dispatch");
        }
        private static IEnumerable<CodeInstruction> Lower(IEnumerable<CodeInstruction> instructions)
        {
            var getList=AccessTools.DeclaredMethod(typeof(Ribbon),nameof(Buffers));
            var getRegistration=AccessTools.DeclaredMethod(typeof(Ribbon),nameof(Registered));
            int a=0,b=0;
            foreach(var ins in GroupBind(instructions))
            {
                FieldInfo? field=null;
                if(ins.Calls(getList))
                {
                    field=AccessTools.Field(typeof(Machine),"m_inputBuffers");
                    if(field?.FieldType!=typeof(LystStruct<Inlet>)) throw new NotSupportedException("Input list");
                    ++a;
                }
                else if(ins.Calls(getRegistration))
                {
                    field=AccessTools.Field(typeof(Inlet),"m_isRegisteredToLogistics");
                    if(field?.FieldType!=typeof(bool)) throw new NotSupportedException("Input flag");
                    ++b;
                }
                if(field!=null)
                {
                    ins.opcode=OpCodes.Ldflda;
                    ins.operand=field;
                }
                yield return ins;
            }
            if(a!=1 || b!=1) throw new NotSupportedException("Incomplete Ribbon imports");
        }
        internal static ref LystStruct<Inlet> Buffers(Machine entity)=>throw new InvalidOperationException("Unbound list");
        internal static ref bool Registered(Inlet buffer)=>throw new InvalidOperationException("Unbound flag");
    }

    private Cell[] CompileCells()
    {
        // Resolve the primitive writer on the simulation thread.
        ApplyRun(0,0);
        var table=new Cell[nodes.Length];
        int external=0;
        for(int j=0;j<exits.Length;++j) if(exits[j].To<0) ++external;
        var links=outside=new Outside[external];
        int count=0;
        for(int i=0;i<table.Length;++i)
        {
            ref var row=ref table[i];
            ref var node=ref nodes[i];
            row.Belt=belts[i];
            if(node.Kind==2) row.Power=(Meter)Power(row.Belt!).Value;
            int start=count;
            for(int j=node.Start;j<node.Past;++j)
            {
                ref var e=ref exits[j];
                if(e.To>=0) continue;
                links[count++]=new Outside{Gate=e.Gate,Port=e.Data.ConnectedPortToken,Edge=j,Proof=e.Proof};
            }
            if(start==count) continue;
            if(count==start+1 && doors!=null && doors[links[start].Edge].Receiver is Machine receiver)
            {
                row.Edge=links[start].Edge;
                row.Proof=links[start].Proof;
                row.Machine=receiver;
            }
            else
            {
                row.Edge=~start;
                row.Proof=count;
            }
        }
        return table;
    }

    private bool RemainsClosed(ref Cell row,int key)
    {
        ++Ribbon.relays;
        var links=outside!;
        for(int j=~row.Edge;j<row.Proof;++j)
        {
            ref var target=ref links[j];
            if(target.Gate!=null)
            {
                ++liveDoors;
                if(target.Gate.CouldReceiveFromPortEarlyExit(target.Port)) return false;
                ++early;
            }
            else if(key==0 || proof[target.Proof]!=key ||
                doors!=null && !StillFull(target.Edge,key)) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CommitCells(int start,int end)
    {
        var entries=ribbon??=CompileCells();
        var states=modes;
        int mask=Ribbon.Mode;
        int minimum=(mask&Ribbon.Small)!=0?16:32;
        int next=(mask&(Ribbon.Small|Ribbon.Pair))!=0?start:end;
        if(start==0 && (mask&Ribbon.Pair)!=0) Ribbon.Pulse();
        int quietT=0,quietZ=0,paid=0,current=0,shift=0,front=0,empty=0,bound=0,fallback=0;
        for(int i=start;i<end;++i)
        {
            if(cancelled) break;
            running=i;
            Columns.Position(i);
            if(i>=next && end-i>=minimum)
            {
                int stop=SealRun(i,end);
                next=stop+1;
                if(stop-i>=minimum)
                {
                    Ribbon.Commit(this,i,stop,mask);
                    i=stop-1;
                    continue;
                }
            }
            int mode=states[i];
            if(mode==4) { ++quietZ; continue; }
            if(mode==1 && PostMonth(i,false)) { ++quietT; continue; }
            ref var row=ref entries[i];
            var b=row.Belt!;
            if(mode>=7)
            {
                int key=mode>>3;
                if((mask&Ribbon.Door)!=0 && row.Machine is Machine m && key>0 && proof[row.Proof]==key)
                {
                    // T and Z with just one external machine never need
                    // to walk their internal links on a closed reply.
                    // A predecessor is skipped only after its immutable
                    // product ID was proven distinct by the slow path.
                    ref var door=ref doors![row.Edge];
                    var product=door.Match;
                    if(product!=null && product.SlimId.Value+1==key && !m.IsDestroyed && m.IsEnabled)
                    {
                        ref var list=ref Ribbon.Buffers(m);
                        var items=list.GetBackingArray();
                        int n=list.Count;
                        if(n>0 && items!=null && (uint)n<=(uint)items.Length)
                        {
                            var inlet=items[0];
                            if(inlet!=null && n>1 && door.Seen.First!=null &&
                                ReferenceEquals(inlet.Product,door.Seen.First))
                            {
                                inlet=items[1];
                                if(inlet!=null && n>2 && door.Seen.Second!=null &&
                                    ReferenceEquals(inlet.Product,door.Seen.Second)) inlet=items[2];
                            }
                            if(inlet!=null && ReferenceEquals(inlet.Product,product) &&
                                !inlet.IsDestroyed && !Ribbon.Registered(inlet))
                            {
                                int min=inlet.MinCapacity.Value;
                                if(min==0 || min>0 && inlet.Capacity.Value>=0 &&
                                   inlet.Quantity.Value>=inlet.Capacity.Value)
                                {
                                    ++bound;
                                    if((mode&4)!=0) { ++quietZ; continue; }
                                    mode&=3;
                                    goto confirmed;
                                }
                            }
                        }
                    }
                    ++fallback;
                }
                if((mode&4)!=0)
                {
                    if(((mask&Ribbon.Links)!=0 && row.Edge<0) ? RemainsClosed(ref row,key) : Still(i,key))
                    {
                        ++quietZ;
                        continue;
                    }
                    states[i]=0;
                    Hub(i,hubs[i]!);
                    continue;
                }
                if(proof[i]!=key || doors!=null && !StillFull(nodes[i].Start,key))
                {
                    states[i]=0;
                    Belt(i,b,false);
                    continue;
                }
                mode&=3;
            }
            else if(mode>=5)
            {
                ref var edge=ref exits[nodes[i].Start];
                ++liveDoors;
                if(edge.Gate!.CouldReceiveFromPortEarlyExit(edge.Data.ConnectedPortToken))
                {
                    states[i]=0;
                    Belt(i,b,true);
                    continue;
                }
                ++early;
                mode&=3;
            }
        confirmed:
            bool advance=mode<0;
            if(mode==0)
            {
                if(b==null) { Hub(i,hubs[i]!); continue; }
                ref var node=ref nodes[i];
                if((mask&Ribbon.Front)==0 || node.Kind==0 || Recent(b).HasValue)
                {
                    Belt(i,b,false);
                    continue;
                }
                var q=queues[i]!;
                Moving(b)=false;
                if(Size(q)==0)
                {
                    mode=1;
                    ++empty;
                    if(rest) { states[i]=1; ++sleepT; }
                }
                else
                {
                    // Contact, packet splitting and callbacks remain in
                    // the exact stock-compatible implementation.
                    int origin=Origin(b);
                    int distance=node.Stop-origin-Cells(q)[Head(q)].TrajectoryIndexRelative;
                    if(distance<=0 || origin>=32766)
                    {
                        Belt(i,b,false);
                        continue;
                    }
                    mode=node.Kind;
                    advance=true;
                    ++front;
                    int remaining=Math.Min(32765-origin,distance-1);
                    if(latched!=null) latched[i]=0;
                    if(first[i]!=0)
                    {
                        ref var last=ref q.GetRefAt(q.Count-1);
                        int gap=node.Spacing-(origin+1+last.TrajectoryIndexRelative);
                        if(gap>=0 && last.Quantity.Value>=node.Limit)
                        {
                            if(gap==0) Wake(i);
                            else remaining=Math.Min(remaining,gap-1);
                        }
                    }
                    if(motion && remaining>0) states[i]=-((remaining<<3)|node.Kind);
                }
            }
            else if(advance)
            {
                ++shift;
                states[i]=mode> -16?0:mode+8;
                mode=(-mode)&7;
            }
            Meter? meter=null;
            if(mode==2)
            {
                ++current;
                meter=row.Power!;
                Low(b)=Stored(meter).Value<Required(meter).Value;
            }
            ref var counter=ref Count(b);
            ref var left=ref Left(ref counter);
            ref var month=ref Month(ref counter);
            if(advance)
            {
                ++Origin(b);
                ++Moved(b);
                Moving(b)=true;
                if(meter!=null && !Low(b))
                {
                    if((mask&Ribbon.Motion)!=0 && Unpaid(meter)==0 && !meter.NotEnoughPower)
                    {
                        int need=Required(meter).Value;
                        ref int chargeLeft=ref Watts(ref Stored(meter));
                        chargeLeft=unchecked(chargeLeft-need);
                        Paid(meter)=true;
                        Ledger(meter)=unchecked(Ledger(meter)+need);
                        ++paid;
                    }
                    else meter.TryConsume(false);
                }
                if(PostMonth(i,true)) continue;
                if(left==1) { ++Ribbon.last; counter.ReportCategoryA(); continue; }
                ++month.CategoryA;
            }
            else
            {
                ++quietT;
                if(PostMonth(i,false)) continue;
                if(left==1) { ++Ribbon.last; counter.ReportCategoryB(); continue; }
                ++month.CategoryB;
            }
            --left;
        }
        quiet+=quietT-empty;
        idle+=quietZ;
        charge+=current;
        glides+=shift;
        shifts+=shift+front;
        activeT+=empty+front;
        Ribbon.direct+=bound;
        Ribbon.failed+=fallback;
        Ribbon.charges+=paid;
        Ribbon.moving+=shift+front;
        Ribbon.empty+=empty;
        Ribbon.skip+=quietZ;
        Ribbon.rows+=end-start;
        ++Ribbon.spans;
    }
}
