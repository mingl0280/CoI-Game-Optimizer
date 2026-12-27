using System;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities;
using Mafi.Core.Factory;
using Mafi.Core.Factory.ComputingPower;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Products;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    internal static unsafe partial class Mill
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Ledger
        {
            public fixed long Stats[39];
            public int Position,Result;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ComputeRow
        {
            internal IntPtr Token,Charged,Required,Consumed,Bucket,Notification,Ticks,Enabled;
            internal int Position,Pad;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr NewBook(Layout* l,Row* rows,int size,int bytes,ComputeRow* cpu,int n,int stride);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int EnterBook(IntPtr ptr,Ledger* result,int mode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int BookCounters(IntPtr ptr,long* counts,int bytes);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int VisitBook(IntPtr ptr,int pos);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int LeaveBook(IntPtr ptr);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FreeBook(IntPtr ptr);
        private static NewBook createBook=null!;
        private static EnterBook enterBook=null!;
        private static BookCounters bookCounters=null!;
        private static VisitBook visitBook=null!;
        private static LeaveBook leaveBook=null!;
        private static FreeBook freeBook=null!;
        private static int bookMode,bookErrors;
        internal static bool JoinOutput=>(bookMode&128)!=0;
        private static long resumedWait,resumedWork,bookDirect,bookLoop;
        private static readonly Ledger[] resultBook=new Ledger[1];
        private static readonly long[] stations=new long[16];
        private static readonly string[] stationNames={"issued","checked","work","wait","declined","power","power_rebase",
            "cpu","cpu_rebase","defer","look","mixed","empty","reject","missing","inactive"};
        private static readonly string[] names={
            "epochs","accepted","work","idle","charged","deferred","blocked","rebased",
            "forecast","worker","import","hit","refill","check","changed","invalid",
            "disabled","staff","boost","product","compute","power","maint","speed",
            "recipe","cache","transition","unsupported","month","running","cold",
            "cpu_ready","cpu_work","cpu_fail","cpu_reset","sent_work","sent_wait","cpu_active","cpu_change"
        };
        private static readonly Read<ComputingConsumer> ComputeFields=Compile<ComputingConsumer>(
            "i:<ComputingCharged>k__BackingField/Value","i:<ComputingRequired>k__BackingField/Value",
            "b:<DidConsumeLastTick>k__BackingField","i:m_consumedInBucket",
            "u:m_notEnoughComputingNotif/<NotificationId>k__BackingField/Value","i:m_ticksWithoutPower","b:<IsEnabled>k__BackingField");
        private static readonly AccessTools.FieldRef<Machine,Option<IComputingConsumer>> ComputeSource=
            Field<Machine,Option<IComputingConsumer>>("m_computingConsumer");
        private static readonly AccessTools.FieldRef<Machine,ProductivityCounter> History=Field<Machine,ProductivityCounter>("m_productivityCounter");
        private static readonly AccessTools.FieldRef<Machine,bool> AllEmpty=Field<Machine,bool>("m_allConnectedOutputsBuffersEmpty");
        private static readonly AccessTools.FieldRef<Machine,Option<ProductProto>> Wanted=Field<Machine,Option<ProductProto>>("m_productInNeedOfTransport");
        private static Lease? activeBook;
        private static Machine? bookDeclined;
        private sealed partial class Lease
        {
            internal IntPtr Book;
            internal void BookInit()
            {
                Pin(resultBook);
                Pin(stations);
                // Only bind concrete, supported computing consumers. Pointers
                // stay valid through the end of this equipment lease.
                var map=new ComputeRow[32];
                int used=0;
                for(int i=0;i<Owners.Length;i++)
                {
                    var m=Owners[i];
                    if(m==null || !(ComputeSource(m).ValueOrNull is ComputingConsumer c) ||
                       c.GetType()!=typeof(ComputingConsumer)) continue;
                    Pin(c);
                    if(used==map.Length) Array.Resize(ref map,map.Length*2);
                    fixed(ComputeRow* e=&map[used++])
                    {
                        e->Position=i;
                        e->Token=*(IntPtr*)((byte*)Rows[i].Base+Offsets.D[6]);
                        ComputeFields(c,&e->Charged);
                    }
                }
                fixed(Layout* l=&Offsets)
                fixed(Row* r=Rows)
                fixed(ComputeRow* cp=map)
                    Book=createBook(l,r,Rows.Length,sizeof(Ledger),cp,used,sizeof(ComputeRow));
                fixed(long* counters=stations)
                    if(Book!=IntPtr.Zero && bookCounters(Book,counters,stations.Length*sizeof(long))!=1)
                        BookDispose();
            }
            private void BookDispose()
            {
                if(Book==IntPtr.Zero) return;
                if(this==activeBook) BookEnd();
                freeBook(Book);
                Book=IntPtr.Zero;
            }
        }
        private static void BookInstall()
        {
            createBook=ResidentLibrary.Bind<NewBook>("mb_open");
            enterBook=ResidentLibrary.Bind<EnterBook>("mb_enter");
            bookCounters=ResidentLibrary.Bind<BookCounters>("mb_counters");
            visitBook=ResidentLibrary.Bind<VisitBook>("mb_one");
            leaveBook=ResidentLibrary.Bind<LeaveBook>("mb_leave");
            freeBook=ResidentLibrary.Bind<FreeBook>("mb_free");
        }
        private static bool Known(System.Reflection.MethodInfo method, Type owner)
        {
            var p=Harmony.GetPatchInfo(method);
            return p!=null && p.Prefixes.Count==0 && p.Postfixes.Count==0 &&
                p.Finalizers.Count==0 && p.Transpilers.Count==1 &&
                p.Transpilers[0].PatchMethod.DeclaringType==owner;
        }
        internal static void BookSelect(int choice)
        {
            if(activeBook!=null) throw new InvalidOperationException("Machine roster still active");
            if(choice!=0 && choice!=1 && ((choice&3)!=3 || (choice&~SupportedBookModes)!=0)) throw new ArgumentOutOfRangeException(nameof(choice));
            bookMode=bookErrors=0;
            Array.Clear(stations,0,stations.Length);
            resumedWait=resumedWork=bookDirect=bookLoop=0;
            resultBook[0]=default;
            bookDeclined=null;
            if(choice==0) return;
            if((choice&8)!=0)
                foreach(int token in new[]{0x8c6d,0x8c6e,0x8c70})
                {
                    var method=typeof(Machine).Module.ResolveMethod(0x06000000|token)!;
                    if(Harmony.GetPatchInfo(method)?.Owners.Count>0) { ++bookErrors; return; }
                    foreach(var op in PatchProcessor.GetOriginalInstructions(method))
                        if(op.operand is System.Reflection.MethodInfo call && Harmony.GetPatchInfo(call)?.Owners.Count>0)
                            { ++bookErrors; return; }
                }
            if(!Known(AccessTools.DeclaredMethod(typeof(Machine),"SimUpdateInternal"),typeof(WaveFactory)) ||
               !Known(AccessTools.DeclaredMethod(typeof(Machine),"sendOutputs"),typeof(FactoryDrive)))
            {
                ++bookErrors;
                return;
            }
            bookMode=choice;
        }
        internal static bool BookBegin(FluxInline lane,IEntityWithSimUpdate[] roster)
        {
            var t=live;
            if(bookMode==0 || t==null || t.Lane!=lane || !resumeOn || t.Rows.Length!=roster.Length ||
               lane.cancelled || !ReferenceEquals(Exchange.current,lane) || activeBook!=null) return false;
            if(t.Book==IntPtr.Zero) t.BookInit();
            fixed(Ledger* l=resultBook)
                if(t.Book==IntPtr.Zero || enterBook(t.Book,l,bookMode)!=1)
                {
                    ++bookErrors;
                    bookMode=0;
                    return false;
                }
            activeBook=t;
            return true;
        }
        internal static void BookEnd()
        {
            var t=activeBook;
            bookDeclined=null;
            activeBook=null;
            if(t!=null && leaveBook(t.Book)!=1)
            {
                ++bookErrors;
                throw new InvalidOperationException("Unconsumed machine continuation");
            }
        }
        internal static bool BookStep(Machine m,int pos)
        {
            var t=activeBook;
            if(t==null) return false;
            ref var token=ref resultBook[0];
            int code=token.Result;
            if(code!=0)
            {
                if(token.Position!=pos || !ReferenceEquals(t.Owners[pos],m))
                    throw new InvalidOperationException("Out-of-order machine continuation");
                token.Result=0;
                ++bookLoop;
            }
            else
            {
                if((uint)pos>=(uint)t.Rows.Length || !ReferenceEquals(t.Owners[pos],m) || t.Lane.cancelled) return false;
                ++bookDirect;
                code=visitBook(t.Book,pos);
            }
            if(code<=0) { bookDeclined=m; return false; }
            if((code&2048)==0)
            {
                CheckRotations(t,pos,(code&1023)>>2);
                return true;
            }
            // The charging side has committed, but the callback may remove
            // this row or change the machine itself. Keep only the original
            // state code across the send and read the live counter afterwards.
            int state=(int)m.CurrentState;
            FactoryDrive.Flush(List(m),ref AllEmpty(m),ref Wanted(m));
            ref var stats=ref History(m);
            if((code&3)==3)
            {
                ++resumedWork;
                stats.ReportCategoryA();
            }
            else
            {
                ++resumedWait;
                if(state==6) stats.ReportCategoryB();
                else if(state==8) stats.ReportCategoryC();
                else stats.ReportCategoryD();
            }
            return true;
        }
        internal static string BookReport()
        {
            var b=new StringBuilder($"mbk_mode={bookMode} mbk_err={bookErrors} mbk_wait_send={resumedWait} mbk_work_send={resumedWork} mbk_direct={bookDirect} mbk_loop={bookLoop}");
            fixed(Ledger* l=resultBook)
                for(int i=0;i<names.Length;i++) b.Append(" mbk_").Append(names[i]).Append('=').Append(l->Stats[i]);
            for(int i=0;i<stationNames.Length;i++) b.Append(" stn_").Append(stationNames[i]).Append('=').Append(stations[i]);
            return b.ToString();
        }
    }
}
