using System;
using System.Runtime.InteropServices;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        internal static class Current
        {
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Command();
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BeginJob(Window* state,int mask);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Shutdown();
            private static BeginJob begin=null!;
            private static Command end=null!;
            private static Shutdown close=null!;
            private static Drive worker=null!;
            private static int mode;
            private static long fetched,runs,streamed,failures;
            private static Drive? prior;
            private static bool live,installed;
            internal static bool Install()
            {
                Reset();
                if(!Pinned.Supported || run==null) return false;
                var init=ResidentLibrary.Bind<Command>("cur_init");
                begin=ResidentLibrary.Bind<BeginJob>("cur_begin");
                end=ResidentLibrary.Bind<Command>("cur_end");
                close=ResidentLibrary.Bind<Shutdown>("cur_close");
                worker=ResidentLibrary.Bind<Drive>("cur_run");
                installed=init()==0x2032;
                return installed;
            }
            internal static void Select(int flags)
            {
                if(live || walking!=null) throw new InvalidOperationException("Change the scout only between frames");
                if((flags&~383)!=0) throw new ArgumentOutOfRangeException(nameof(flags));
                mode=installed?flags:0;
                fetched=runs=streamed=failures=0;
            }
            internal static void Reset()
            {
                if(live || walking!=null) throw new InvalidOperationException("Active scout");
                if(installed) close();
                installed=false; prior=null;
                worker=null!; begin=null!; end=null!; close=null!;
                Select(0);
            }
            internal static string Report()=>$"cur_cap={(installed?383:0)} cur_mode={mode} cur_steps={runs} cur_worker={streamed} cur_rows={fetched} cur_error={failures}";
            internal static void Enter()
            {
                if(mode==0 || !installed) return;
                var state=walking!.State;
                int flags=mode;
                if(*(IntPtr*)(state+1)!=IntPtr.Zero) flags|=128;
                if(begin(state,flags)!=1) { ++failures; return; }
                live=true;
                prior=run;
                run=worker;
            }
            internal static void Leave()
            {
                if(!live) return;
                // Cancel an unclaimed job or join it before returning
                // the lane's borrowed pins, even for a retired graph.
                int seen=end();
                live=false;
                run=prior!;
                prior=null;
                ++runs;
                if((mode&64)!=0)
                {
                    if(seen>0) ++streamed;
                    fetched+=seen;
                }
            }
        }
    }
}
