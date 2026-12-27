using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Machines;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        private sealed partial class Table
        {
            // Positive words encode the exclusive end of an owned range.
            // Negative words name a managed continuation. The native
            // classifier remains live and may start before either kind.
            internal int[]? Commands;
            internal byte[]? Delay;
        }
        internal static class Runway
        {
            private const int Compile=2,Adaptive=4,Direct=8;
            private const int Common=-1,Work=-2,Elevator=-3,Stock=-4,Exact=-5;
            private static int choice;
            private static Action<Machine>? ordinary;
            private static long maps,epochs,calls,steps,attempts,avoided,partial,expired,declined,directs,failures;
            internal static bool Enabled=>choice!=0;
            internal static void Select(int flags)
            {
                if((uint)flags>15 || flags!=0 && (flags&1)==0) throw new ArgumentOutOfRangeException(nameof(flags));
                choice=flags;
                maps=epochs=calls=steps=attempts=avoided=partial=expired=declined=directs=failures=0;
                ordinary=null;
                if((flags&Direct)!=0)
                {
                    var method=AccessTools.DeclaredMethod(typeof(Machine),"Mafi.Core.Entities.IEntityWithSimUpdate.SimUpdate");
                    if(method?.MetadataToken==0x060088d9 && method.GetMethodBody()?.GetILAsByteArray()?.Length==7 &&
                       !(Harmony.GetPatchInfo(method)?.Owners.Count>0))
                        ordinary=(Action<Machine>)method.CreateDelegate(typeof(Action<Machine>));
                    else choice&=~Direct;
                }
            }
            internal static string Report()=>
                $"rw_mode={choice} rw_build={maps} rw_steps={epochs} rw_items={calls} rw_move={steps} rw_trips={attempts} rw_avoided={avoided} rw_prefix={partial} rw_direct={directs} rw_cancel={expired} rw_fallback={declined} rw_fault={failures}";
            private static int[] Build(Table t)
            {
                var rows=new int[t.Owner.Length];
                for(int i=0;i<rows.Length;++i)
                {
                    int end=t.Ranges[i];
                    if(end>i) { rows[i]=end; continue; }
                    var item=t.Owner[i];
                    rows[i]=item is Machine?item.GetType()==typeof(Machine)?Exact:Work:
                           item is Lift?Elevator:item is Storage?Stock:Common;
                }
                t.Delay=new byte[rows.Length];
                ++maps;
                return t.Commands=rows;
            }

            // Enter once from the original iterator with a committed Turn
            // lease. On exit, index is the last COMPLETED physical position,
            // including any adjustments made by nested removals. Walk owns
            // the next increment and all exceptional or changed suffixes.
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static int Pump(FluxInline lane,ref int index,ref int limit,ref IEntityWithSimUpdate[] items)
            {
                var t=walking;
                if(choice==0 || t==null || index!=-1 || !ReferenceEquals(t,live) || (mode&128)==0 ||
                   !ReferenceEquals(t.Lane,lane) || limit!=t.Owner.Length || !ReferenceEquals(t.Source,items) ||
                   t.MillId!=Generation || !Pinned.Valid || lane.cancelled
                   || Flux.Stream.next!=int.MaxValue
                   )
                {
                    ++declined;
                    return 0;
                }
                var w=t.State;
                int size=w->Size;
                var saved=t.Owner;
                var actual=t.Source;
                var command=t.Commands??Build(t);
                var delay=t.Delay!;
                var launch=run;
                var machine=ordinary;
                int flags=choice;
                int devices=0,mills=0,lifts=0,stores=0,callbacks=0,issued=0,hold=0,initial=w->Lanes;
                int started=t.Remaining;
                ++epochs;
                IEntityWithSimUpdate? current=null;
                bool book=machine!=null && (flags&Compile)!=0 && Mill.BookBegin(lane,saved);
                try
                {
                try
                {
                    while(true)
                    {
                        if(lane.cancelled || limit!=size || !ReferenceEquals(items,actual) || w->Mismatch!=0 ||
                           t.MillId!=Generation || t!=live || !Pinned.Valid)
                        {
                            if(limit!=size || w->Mismatch!=0) Flux.Resident.Barrier();
                            ++expired;
                            break;
                        }
                        int i=index+1;
                        if((uint)i>=(uint)size) break;
                        int tag=w->Rows[i].Type;
                        bool launchable=(uint)(tag-1)<4 && (tag==1 || (mode&16)==0) &&
                           (tag!=1 || ((mode&32)==0 || command[i]-i>=5) && ((mode&64)==0 || lane.modes[lane.sent]!=0));
                        if(launchable)
                        {
                            if((flags&Adaptive)!=0 && delay[i]!=0
                               && (tag!=1 || !Vault.Split)
                              )
                            {
                                --delay[i];
                                ++hold;
                            }
                            else
                            {
                                ++issued;
                                int before=w->Lanes;
                                int start=i;
                                index=i;
                                AtlasStep.Before(t);
                                i=launch(w,i,lane.sent);
                                AtlasStep.Flush(t);
                                lane.sent+=w->Lanes-before;
                                if((flags&Adaptive)!=0 && i-start<=2) delay[start]=7;
                                if(i==size) { index=size-1; break; }
                                if(i<start || i>size) throw new InvalidOperationException("Unexpected runway prefix");
                                if(i!=start) ++partial;
                                if(w->Mismatch!=0)
                                {
                                    index=i-1;
                                    Flux.Resident.Barrier();
                                    ++expired;
                                    break;
                                }
                            }
                        }
                        var item=actual[i];
                        if(!ReferenceEquals(item,saved[i]))
                        {
                            index=i-1;
                            Flux.Resident.Barrier();
                            ++expired;
                            break;
                        }
                        int continuation=command[i];
                        if(continuation>0)
                        {
                            continuation=AtlasStep.Suffix(t,i,continuation);
                            ++t.Tails;
                            t.Remaining+=continuation-i;
                            index=continuation-1;
                            lane.Advance(t.Cut[continuation]);
                            continue;
                        }
                        index=i;
                        if(item.IsDestroyed)
                        {
                            // Preserve the stock diagnostic and deletion.
                            --index;
                            ++declined;
                            break;
                        }
                        current=item;
                        ++devices;
                        Columns.Cursor(i);
                        Exchange.Cursor(i);
                        Mill.Cursor(i);
                        if((flags&Compile)==0)
                            continuation=item is Machine?Work:item is Lift?Elevator:item is Storage?Stock:Common;
                        switch(continuation)
                        {
                            case Exact:
                            case Work:
                                ++mills;
                                if(continuation==Exact && machine!=null)
                                {
                                    if(book && Mill.BookStep((Machine)item,i)) break;
                                    ++callbacks;
                                    machine((Machine)item);
                                }
                                else item.SimUpdate();
                                break;
                            case Elevator:
                                ++lifts;
                                if(!FluxDocks.TryLift((Lift)item)) item.SimUpdate();
                                break;
                            case Stock:
                                ++stores;
                                if(!FluxDocks.TryStorage((Storage)item)) item.SimUpdate();
                                break;
                            default:
                                item.SimUpdate();
                                break;
                        }
                        current=null;
                    }
                }
                catch(Exception error) when(current!=null)
                {
                    ++failures;
                    Flux.InlineFault(current,error);
                }
                finally
                {
                    steps+=w->Lanes-initial+t.Remaining-started;
                    calls+=devices;
                    directs+=callbacks;
                    attempts+=issued;
                    avoided+=hold;
                    account(0,0,devices,mills,stores,lifts);
                }
                return devices;
                }
                finally { if(book) Mill.BookEnd(); }
            }
        }
    }
}
