using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Factory.Machines;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        private sealed partial class Table
        {
            internal IntPtr* Heat;
            internal long Epoch;
            internal object? Projection;
            internal IntPtr ProjectedBoard;
            internal int OrbitPins;
            internal bool NoOrbit;

            // Pointers to fields of the pinned actor itself. Even the
            // reference-typed descriptors denote field addresses, never
            // the potentially movable objects to which they refer.
            internal void BuildHeat()
            {
                Heat=Block<IntPtr>(checked(Owner.Length*Orbit.Width));
                ++OrbitPins;
                for(int i=0;i<Owner.Length;i++)
                {
                    if(Ranges[i]!=i || !(Owner[i] is Entity e)) continue;
                    int tag=State->Rows[i].Type&7;
                    if(tag==3 || tag==4) continue; // Dock pointers belong to this table.
                    Pin(e);
                    ++OrbitPins;
                    var p=Heat+Orbit.Width*i;
                    HeatFields.Generic(e,p);
                    if(e is Machine m) HeatFields.Mill(m,p);
                    else if(e is DrivingEntity d) HeatFields.Dynamic(d,p);
                }
            }
        }
        private static class HeatFields
        {
            internal static readonly Read<Entity> Generic=Compile<Entity>(
                "0:b:<IsDestroyed>k__BackingField","1:b:<IsEnabled>k__BackingField","2:i:m_id/Value");
            internal static readonly Read<Machine> Mill=Compile<Machine>(
                "3:i:<CurrentState>k__BackingField","4:i:m_recipeResult/DurationDone/Ticks",
                "5:r:<Maintenance>k__BackingField","6:i:m_productivityCounter/m_lastMonthCounter",
                "7:i:m_outputBuffers/<Count>k__BackingField");
            internal static readonly Read<DrivingEntity> Dynamic=Compile<DrivingEntity>(
                "3:b:<IsDriving>k__BackingField","4:r:m_speedDriver","5:b:m_driveBackwards",
                "6:b:m_approachingRoad","7:b:m_doNotSlowDownForObstacles");
        }
        internal static class Orbit
        {
            internal const int Width=8;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Setup(int actor,int slots);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BeginJob(Window* state,IntPtr* heat,long revision,int mode);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EndJob();
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Close();
            private static Drive worker=null!;
            private static BeginJob start=null!;
            private static EndJob end=null!;
            private static Close close=null!;
            private static Drive? prior;
            private static bool installed;
            private static int mode;
            private static long revision,rows,frames,builds,elapsed,errors;
            internal static bool Install()
            {
                Reset();
                if(!Pinned.Supported || run==null) return false;
                _=HeatFields.Generic;
                _=HeatFields.Mill;
                _=HeatFields.Dynamic;
                var setup=ResidentLibrary.Bind<Setup>("or_init");
                start=ResidentLibrary.Bind<BeginJob>("or_begin");
                end=ResidentLibrary.Bind<EndJob>("or_end");
                close=ResidentLibrary.Bind<Close>("or_close");
                worker=ResidentLibrary.Bind<Drive>("or_run");
                installed=setup(IntPtr.Size*Width,Slots)==0x5921;
                return installed;
            }
            internal static void Select(int flags)
            {
                if(walking!=null || prior!=null) throw new InvalidOperationException("Active Orbit frame");
                if(flags<0 || flags>1 && ((flags-2)&~495)!=0) throw new ArgumentOutOfRangeException(nameof(flags));
                mode=installed?flags:0;
                rows=frames=builds=elapsed=errors=0;
            }
            internal static void Reset()
            {
                Select(0);
                if(installed) close();
                installed=false;
                worker=null!; start=null!; end=null!; close=null!;
            }
            internal static string Report()=>FormattableString.Invariant(
                $"ob_cap={(installed?1:0)} ob_mode={mode} ob_steps={frames} ob_rows={rows} ob_pins={live?.OrbitPins??0} ob_build={builds} ob_ms={elapsed*1000d/Stopwatch.Frequency:F4} ob_error={errors}");

            internal static void Enter()
            {
                if(mode==0 || !installed) return;
                var t=walking!;
                if(t.NoOrbit) return;
                var state=t.State;
                IntPtr board=*(IntPtr*)(state+1);
                bool changed=t.Epoch==0 || t.ProjectedBoard!=board || !ReferenceEquals(t.Projection,Pinned.AtlasLease);
                long at=changed?Stopwatch.GetTimestamp():0;
                try {
                    if(changed) {
                        if(t.Heat==null) t.BuildHeat();
                        t.Epoch=++revision;
                        t.Projection=Pinned.AtlasLease;
                        t.ProjectedBoard=board;
                        ++builds;
                    }
                    if(start(state,t.Heat,t.Epoch,mode)!=1) {
                        ++errors;
                        t.NoOrbit=true;
                        return;
                    }
                    prior=run;
                    run=worker;
                }
                catch(Exception e) {
                    t.NoOrbit=true;
                    ++errors;
                    Mafi.Log.Info("[CSL] Orbit unavailable "+e);
                }
                finally { if(changed) elapsed+=Stopwatch.GetTimestamp()-at; }
            }
            internal static void Leave()
            {
                if(prior==null) return;
                // End cancels queued work or waits for claimed workers.
                // Only after this may Turn dispose any retired roots.
                int count=end();
                run=prior;
                prior=null;
                rows+=count;
                ++frames;
            }
        }
    }
}
