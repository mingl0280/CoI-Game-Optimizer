using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Products;
using Queue=Mafi.Collections.Queueue<Mafi.Core.Factory.Transports.TransportedProductMutable>;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Pinned
    {
        // Turn's borrowed graph already pins each belt, queue and zipper
        // when Travel is available. A retired lease is never reused here,
        // even when a new graph happens to occupy the same raw address.
        internal static object? AtlasLease=>borrowed;
        internal static bool OwnsTravel(FluxInline lane)
        {
            var t=borrowed;
            if(t==null || t.Retired || !ReferenceEquals(t.Owner,lane)) return false;
            for(int i=0;i<t.Graph->Size;++i) if(t.Graph->Data[i].Travel==null) return false;
            return true;
        }
    }
    internal static unsafe partial class Turn
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ALine
        {
            internal IntPtr Tail,Gap,Version,Latest,Packed,Recent,Previous,Arrival;
            internal IntPtr Enabled,Gone,Connected,State,Clearing,Manager,Expected,Sequence,Color,Mix;
            internal IntPtr Queue,QueueId,Electricity,Tolerance;
            internal int Delay;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ASlot
        {
            internal IntPtr Product,Bits,Time;
            internal int Row,Port,Key,Count;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct AHub
        {
            internal IntPtr LastIn,LastOut,Spare,Slots,Times,Expected,Ticks,Enabled,Gone;
            internal int Base,Capacity,First,Count;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ANode
        {
            internal ALine* Line;
            internal AHub* Hub;
            internal int Start,End;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct AEdge
        {
            internal IntPtr Matches;
            internal int To,Port;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct AProto
        {
            internal IntPtr Expected,Max,Radioactivity,Slim;
            internal int Ok;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct AStats
        {
            internal long Steps,Active,Belts,Hubs,Held,Advance,Pops,Repairs,Release,Receive,Edits,Merged;
            internal fixed long Stops[16],Tails[16];
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ABoard
        {
            internal ANode* Nodes;
            internal AEdge* Exits;
            internal int* Order,Up,From,Prior;
            internal ASlot* Slots;
            internal int* Dirty;
            internal AProto* Proto;
            internal IntPtr* Products;
            internal int* Ids;
            internal AStats* Tally;
            internal int Used,Mask,Size,Types;
            internal int Stamp,Transfer,Flags;
        }
        private static class AtlasFields
        {
            private const BindingFlags Instance=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance;
            private static readonly string Has=typeof(ExitedTransportProduct?).GetFields(Instance).Single(f=>f.FieldType==typeof(bool)).Name;
            private static readonly string Value=typeof(ExitedTransportProduct?).GetFields(Instance).Single(f=>f.FieldType==typeof(ExitedTransportProduct)).Name;
            private static Func<T,IntPtr> Addr<T,U>(string path) where T:class
            {
                var dm=new DynamicMethod("AT_"+typeof(T).Name,typeof(IntPtr),new[]{typeof(T)},typeof(Turn),true);
                var il=dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                var t=typeof(T);
                if(t.IsArray)
                {
                    t=t.GetElementType()!;
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ldelema,t);
                }
                foreach(var part in path.Split('/'))
                {
                    var field=AccessTools.Field(t,part);
                    if(field==null || field.IsStatic || !field.FieldType.IsValueType)
                        throw new NotSupportedException("Unexpected active path "+path);
                    il.Emit(OpCodes.Ldflda,field);
                    t=field.FieldType;
                }
                if(t!=typeof(U)) throw new NotSupportedException("Active field type "+path+" "+t);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Ret);
                return (Func<T,IntPtr>)dm.CreateDelegate(typeof(Func<T,IntPtr>));
            }
            internal static readonly Read<Transport> Belt=Compile<Transport>("1:i:m_firstMovableProduct",
                "2:i:<ProductsStateVersion>k__BackingField","4:b:m_allProductsAreImmediatelyBehindFirstProduct",
                "5:b:m_recentlyExitedProduct/"+Has,"7:i:m_recentlyExitedProduct/"+Value+"/ExitStep/Value",
                "8:b:<IsEnabled>k__BackingField","9:b:<IsDestroyed>k__BackingField","10:b:<IsFullyConnected>k__BackingField",
                "11:i:m_constructionState","12:r:m_clearingBuffers/Value","13:r:<TransportManager>k__BackingField",
                "18:r:m_products","20:r:m_electricityConsumer/Value","21:b:m_canWorkOnLowPower");
            internal static readonly Func<Transport,IntPtr> Previous=Addr<Transport,TransportedProductMutable>("m_recentlyExitedProduct/"+Value+"/Product");
            internal static readonly Func<Transport,IntPtr> Latest=Addr<Transport,ushort>("<LastInsertedProduct>k__BackingField/Value");
            internal static readonly Func<Queue,IntPtr> Tail=Addr<Queue,int>("m_tail");
            internal static readonly Func<TransportsManager,IntPtr> Sequence=Addr<TransportsManager,uint>("m_seqNumber");
            internal static readonly Func<TransportProto,IntPtr> Mix=Addr<TransportProto,bool>("AllowMixedProducts");
            internal static readonly Func<TransportProto.Gfx,IntPtr> Color=Addr<TransportProto.Gfx,bool>("UsePerProductColoring");
            internal static readonly Read<ProductProto> Product=Compile<ProductProto>("1:i:MaxQuantityPerTransportedProduct/Value","2:i:Radioactivity");
            internal static readonly Func<ProductProto,IntPtr> Slim=Addr<ProductProto,ushort>("m_slimId/Value");
            internal static readonly Read<MiniZipper> Hub=Compile<MiniZipper>("0:i:m_lastUsedInputPortIndex","1:i:m_lastUsedOutputPortIndex",
                "2:i:m_reservePortIndex","3:r:m_inputBuffer","4:r:m_inputBufferSteps","7:b:<IsEnabled>k__BackingField","8:b:<IsDestroyed>k__BackingField");
            internal static readonly Read<MiniZipper> Spare=Compile<MiniZipper>("0:r:m_reservePile/Product","1:u:m_reservePile/m_packed","2:i:m_reserveStep/Value");
            internal static readonly Read<MixedPile[]> Slot=Compile<MixedPile[]>("0:r:Product","1:u:m_packed");
            internal static readonly Func<SimStep[],IntPtr> Time=Addr<SimStep[],int>("Value");
            internal static void Check()
            {
                var packet=new TransportedProductMutable[2];
                fixed(TransportedProductMutable* p=packet)
                {
                    if(sizeof(TransportedProductMutable)!=12 || (IntPtr)p!=Addr<TransportedProductMutable[],short>("TrajectoryIndexRelative")(packet) ||
                       (IntPtr)p+2!=Addr<TransportedProductMutable[],ushort>("LastSeenIndexAbsoluteForUi")(packet) ||
                       (IntPtr)p+4!=Addr<TransportedProductMutable[],ushort>("SlimId/Value")(packet) ||
                       (IntPtr)p+6!=Addr<TransportedProductMutable[],byte>("QuantityAndData")(packet) ||
                       (IntPtr)p+7!=Addr<TransportedProductMutable[],byte>("SeqNumber")(packet) ||
                       (IntPtr)p+8!=Addr<TransportedProductMutable[],uint>("m_memberSlots")(packet))
                        throw new NotSupportedException("Changed packet projection");
                }
                if(!MixedPile.None.IsEmpty || sizeof(SimStep)!=4)
                    throw new NotSupportedException("Changed empty slot");
            }
        }
        private sealed partial class Table
        {
            internal ABoard* Board;
            internal bool Unsupported;
            internal int Resume;
            internal bool CompleteCuts;
            internal object? Anchor;
            internal AStats[]? Meter;
            private MixedPile[]?[]? containers;
            private T* Vectors<T>(T[] values) where T:unmanaged
            {
                Pin(values);
                fixed(T* p=values) return p;
            }
            private void BindLine(int i,ALine* dest,Transport belt,HashSet<object> pinned)
            {
                var queue=Lane.queues[i]!;
                var proto=belt.Prototype;
                var manager=belt.TransportManager;
                if(manager==null || proto==null || proto.Graphics==null || belt.Trajectory==null) return;
                if(pinned.Add(proto)) Pin(proto);
                if(pinned.Add(manager)) Pin(manager);
                if(pinned.Add(proto.Graphics)) Pin(proto.Graphics);
                AtlasFields.Belt(belt,(IntPtr*)dest);
                if(!ReferenceEquals(queue,belt.TransportedProducts)) return;
                dest->QueueId=*(IntPtr*)dest->Queue;
                dest->Tail=AtlasFields.Tail(queue);
                dest->Latest=AtlasFields.Latest(belt);
                dest->Previous=AtlasFields.Previous(belt);
                dest->Expected=*(IntPtr*)dest->Manager;
                dest->Sequence=AtlasFields.Sequence(manager);
                dest->Mix=AtlasFields.Mix(proto);
                dest->Color=AtlasFields.Color(proto.Graphics);
                dest->Delay=belt.Trajectory.ExitAnimationStepsCount;
                Board->Nodes[i].Line=dest;
            }
            private void BindHub(int i,AHub* dest,MiniZipper hub,ref int offset)
            {
                var slots=FluxInline.Slots(hub);
                var times=Times(hub);
                ref var node=ref Lane.nodes[i];
                if(slots.Length==0 || slots.Length!=times.Length) return;
                Pin(slots); Pin(times);
                containers![i]=slots;
                AtlasFields.Hub(hub,(IntPtr*)dest);
                dest->Expected=*(IntPtr*)dest->Slots;
                dest->Ticks=*(IntPtr*)dest->Times;
                dest->Base=offset;
                dest->Capacity=slots.Length;
                dest->First=node.FirstIn;
                dest->Count=node.PastIn-node.FirstIn;
                var start=ArrayAt<MixedPile>.At(slots,0);
                int stride=slots.Length<2?0:checked((int)((long)ArrayAt<MixedPile>.At(slots,1)-(long)start));
                if(slots.Length>1 && (stride<12 || stride>64)) throw new NotSupportedException("Unexpected pile stride");
                var data=Board->Slots+offset;
                AtlasFields.Slot(slots,(IntPtr*)data);
                data->Time=AtlasFields.Time(times);
                for(int k=0;k<slots.Length;++k)
                {
                    data[k].Product=data->Product+k*stride;
                    data[k].Bits=data->Bits+k*stride;
                    data[k].Time=data->Time+k*4;
                    data[k].Row=i;
                    data[k].Port=k;
                    data[k].Key=-1;
                }
                var spare=data+slots.Length;
                AtlasFields.Spare(hub,(IntPtr*)spare);
                spare->Row=i; spare->Port=-1; spare->Key=-1;
                offset+=slots.Length+1;
                Board->Nodes[i].Hub=dest;
            }
            private void BindPrototypes()
            {
                var db=Lane.db;
                var n=db.Length;
                if(n==0 || n>65536) throw new NotSupportedException("Unexpected product map");
                Pin(db);
                Board->Products=(IntPtr*)ArrayAt<ProductProto>.At(db,0);
                Board->Proto=Block<AProto>(n);
                Board->Types=n;
                int size=2;
                while(size<2*n) size*=2;
                Board->Mask=size-1;
                var lookup=Board->Ids=Block<int>(size);
                for(int k=0;k<size;++k) lookup[k]=-1;
                for(int k=0;k<n;++k)
                {
                    var p=db[k];
                    if(p==null || !Plain(p) || p.SlimId.Value!=k) continue;
                    Pin(p);
                    var dest=Board->Proto+k;
                    AtlasFields.Product(p,(IntPtr*)dest);
                    dest->Slim=AtlasFields.Slim(p);
                    var id=dest->Expected=Board->Products[k];
                    long bits=(long)id;
                    int pos=(int)(((bits>>3)^(bits>>13))&Board->Mask);
                    while(lookup[pos]>=0) pos=(pos+1)&Board->Mask;
                    lookup[pos]=k;
                    dest->Ok=1;
                }
            }
            private void BindPorts()
            {
                var cache=new Dictionary<(ProductType,ProductType,bool),IntPtr>();
                var db=Lane.db;
                for(int i=0;i<Lane.exits.Length;++i)
                {
                    ref var edge=ref Lane.exits[i];
                    var link=Board->Exits+i;
                    link->To=edge.To;
                    link->Port=edge.Port;
                    if(edge.To<0) continue;
                    var belt=Lane.belts[edge.To];
                    if(belt!=null && belt.Prototype.PortsShape==null) continue;
                    var origin=edge.Data.AllowedProductType;
                    var destination=belt==null?default:belt.Prototype.PortsShape.AllowedProductType;
                    var key=(origin,destination,belt!=null);
                    if(!cache.TryGetValue(key,out var mask))
                    {
                        var valid=Block<byte>(db.Length);
                        for(int t=0;t<db.Length;++t)
                            if(Board->Proto[t].Ok!=0 && db[t].Type.Matches(origin) &&
                               (belt==null || destination.Matches(db[t].Type))) valid[t]=1;
                        cache[key]=mask=(IntPtr)valid;
                    }
                    link->Matches=mask;
                }
            }
            internal void AttachAtlas()
            {
                int n=Lane.nodes.Length;
                int rows=0,slots=0;
                for(int i=0;i<n;++i) if(Lane.hubs[i] is MiniZipper merger)
                {
                    ++rows;
                    slots=checked(slots+FluxInline.Slots(merger).Length+1);
                }
                containers=new MixedPile[]?[n];
                Board=Block<ABoard>(1);
                Board->Size=n;
                Board->Tally=Vectors(Meter=new AStats[1]);
                Board->Nodes=Block<ANode>(n);
                Board->Exits=Block<AEdge>(Lane.exits.Length);
                Board->Up=Vectors(Lane.first);
                Board->Order=Vectors(Lane.inputs);
                Board->From=Vectors(Lane.from);
                Board->Prior=Vectors(Lane.prior);
                Board->Slots=Block<ASlot>(slots);
                Board->Dirty=Block<int>(slots);
                int pos=0;
                CompleteCuts=true;
                for(int i=0;i<Owner.Length;++i)
                    if(Ranges[i]>i && ((uint)Cut[i+1]>=(uint)Lane.before.Length || Lane.before[Cut[i+1]]!=++pos))
                    { CompleteCuts=false; break; }
                BindPrototypes();
                var lines=Block<ALine>(n-rows);
                var hubs=Block<AHub>(rows);
                int count=0;
                var pinned=new HashSet<object>(ReferenceIdentity.Instance);
                for(int i=0;i<n;++i)
                {
                    ref var node=ref Lane.nodes[i];
                    Board->Nodes[i].Start=node.Start;
                    Board->Nodes[i].End=node.Past;
                    if(Lane.belts[i] is Transport belt) BindLine(i,lines++,belt,pinned);
                    else BindHub(i,hubs++,Lane.hubs[i]!,ref count);
                }
                BindPorts();
            }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal void ApplyAtlas()
            {
                var board=Board;
                for(int i=0;i<board->Used;++i)
                {
                    var p=board->Slots+board->Dirty[i];
                    var pile=p->Count==0?MixedPile.None:MixedPile.FromPlain(Lane.db[p->Key],new Quantity(p->Count));
                    if(p->Port<0) Reserve(Lane.hubs[p->Row]!)=pile;
                    else containers![p->Row]![p->Port]=pile;
                    p->Key=-1;
                }
                board->Used=0;
            }
        }
        private sealed class ReferenceIdentity:IEqualityComparer<object>
        {
            internal static readonly ReferenceIdentity Instance=new();
            public new bool Equals(object? left,object? right)=>ReferenceEquals(left,right);
            public int GetHashCode(object value)=>RuntimeHelpers.GetHashCode(value);
        }

        internal static class Atlas
        {
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int Abi(int node,int line,int junction,int slot,int proto,int edge,int board,int tally);
            private static Drive? saved;
            private static Drive jump=null!;
            private static int selected,errors,skips,builds;
            private static long elapsed;
            private static AStats[]? recent;
            private static AStats total;
            private static bool installed;
            private static AStats Sum(AStats a,AStats b)
            {
                var p=(long*)&a; var q=(long*)&b;
                for(int i=0;i<sizeof(AStats)/sizeof(long);++i) p[i]+=q[i];
                return a;
            }
            internal static string Report()
            {
                var c=Sum(total,recent==null?default:recent[0]);
                return FormattableString.Invariant($"at_cap={(installed?127:0)} at_mode={selected} at_build={builds} at_build_ms={elapsed*1000d/Stopwatch.Frequency:F4} at_calls={c.Steps} at_rows={c.Active} at_belts={c.Belts} at_hubs={c.Hubs} at_held={c.Held} at_shifts={c.Advance} at_pop={c.Pops} at_fix={c.Repairs} at_release={c.Release} at_push={c.Receive} at_put={c.Edits} at_merge={c.Merged} at_skip={skips} at_error={errors}");
            }
            internal static void Reset()
            {
                Select(0);
                saved=null;
                installed=false;
                recent=null;
            }
            internal static void Select(int flags)
            {
                if(walking!=null) throw new InvalidOperationException("Can only change Atlas between steps");
                if(flags!=0 && ((flags&1)==0 || (uint)flags>127)) throw new ArgumentOutOfRangeException(nameof(flags));
                if(saved!=null && run==jump) run=saved;
                selected=installed?flags:0;
                skips=errors=builds=0;
                elapsed=0;
                total=default;
                if(recent!=null) recent[0]=default;
                if(selected!=0) run=jump;
            }
            internal static bool Install(int flags)
            {
                Reset();
                if(run==null || !Pinned.Supported) return false;
                if(!Clean(typeof(Transport),"receiveFromPort") || !Clean(typeof(TransportsManager),"GetNextSeqNumber") ||
                   !Clean(typeof(Queue),"Enqueue") || !Clean(typeof(Queue),"Dequeue") || !Clean(typeof(Queue),"incVersion") ||
                   !Clean(typeof(Transport),"get_CanReceiveProducts") || !Clean(typeof(Transport),"get_IsProductsRemovalInProgress") ||
                   !Clean(typeof(TransportedProductMutable),"get_Quantity") || !Clean(typeof(TransportedProductMutable),"set_Quantity") ||
                   !Clean(typeof(MixedPile),"get_Quantity") || !Clean(typeof(MixedPile),"get_IsEmpty") ||
                   !(AccessTools.DeclaredMethod(typeof(Queue),"incVersion")?.GetMethodBody()?.GetILAsByteArray()?.Length==1))
                    return false;
                foreach(var holder in new[]{typeof(MixedPile),typeof(ExitedTransportProduct),typeof(TransportedProductMutable)})
                foreach(var method in holder.GetMethods(BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)
                    .Where(m=>m.Name=="FromPlain").Cast<MethodBase>().Concat(holder.GetConstructors()))
                    if(Harmony.GetPatchInfo(method)?.Owners.Count>0) return false;
                AtlasFields.Check();
                var abi=ResidentLibrary.Bind<Abi>("at_abi");
                jump=ResidentLibrary.Bind<Drive>("at_run");
                if(abi(sizeof(ANode),sizeof(ALine),sizeof(AHub),sizeof(ASlot),sizeof(AProto),sizeof(AEdge),sizeof(ABoard),sizeof(AStats))!=0x4892)
                    throw new NotSupportedException("Atlas ABI mismatch");
                saved=run;
                installed=true;
                Select(flags);
                return true;
            }
            private static bool Attach(Table t)
            {
                if(!t.Lane.direct || !Pinned.OwnsTravel(t.Lane))
                {
                    t.Unsupported=true;
                    ++skips;
                    return false;
                }
                long start=Stopwatch.GetTimestamp();
                try
                {
                    t.Anchor=Pinned.AtlasLease;
                    t.AttachAtlas();
                    ++builds;
                    total=Sum(total,recent==null?default:recent[0]);
                    recent=t.Meter;
                    return true;
                }
                catch(Exception error)
                {
                    ++errors;
                    t.Unsupported=true;
                    t.Board=null;
                    Mafi.Log.Info("[CSL] Active transport fallback "+error);
                    return false;
                }
                finally { elapsed+=Stopwatch.GetTimestamp()-start; }
            }
            internal static void Prepare(object current)
            {
                var t=(Table)current;
                var state=t.State;
                var cookie=(ABoard**)(state+1);
                *cookie=null;
                t.Resume=0;
                if(selected==0 || (state->Flags&32)==0 || t.Unsupported || t.Board==null && !Attach(t))
                    return;
                if(!ReferenceEquals(t.Anchor,Pinned.AtlasLease))
                {
                    ++skips;
                    t.Unsupported=true;
                    return;
                }
                if(recent==null)
                {
                    recent=t.Meter!;
                    recent[0]=default;
                }
                int flags=selected&31;
                if((Signal.Mode&Signal.Directed)!=0) flags|=32;
                t.Board->Stamp=t.Lane.now.Value;
                t.Board->Flags=flags;
                *cookie=t.Board;
                if(t.CompleteCuts)
                    t.Resume=(selected>>5) switch {1=>14,2=>6,3=>2,_=>0};
            }
        }
        private static class AtlasStep
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void Before(Table t)
            {
                if(t.Board!=null) t.Board->Transfer=Transfer;
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void Flush(Table t)
            {
                if(t.Board!=null && t.Board->Used!=0) t.ApplyAtlas();
                if(t.Plan!=null && t.Plan->First!=0) t.ApplyLifts();
                if(t.Plan!=null && (t.Plan->Flags&65544)==65544 && t.Plan->Resume>=0) t.ApplyQueues();
                if(t.Plan!=null && t.Plan->NetHead!=0) t.ApplyNetwork();
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static int Suffix(Table t,int index,int end)
            {
                if(Vault.Split) return Vault.Next(index,end);
                return t.Resume!=0 && end-index>t.Resume?index+1:end;
            }
        }
    }
}
