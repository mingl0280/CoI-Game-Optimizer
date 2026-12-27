using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Roster=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntityWithSimUpdate>;

namespace CoISimProfiler;

internal sealed partial class FluxResident
{
    internal int StorageHost(int words,int sender,int port,int product,int amount,int gate)=>
        Callback(words,sender,port,product,amount,gate);
    internal IoPortData[][] StoragePorts=>ports;
}

internal sealed partial class FluxDevices
{
    internal sealed class StoragePlan
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Host(int words,int sender,int port,int product,int amount,int gate);
        private static class Api
        {
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate int Bind(IntPtr ctx,IntPtr table,int size,int begin,[In]int[] edges,int n,Host host);
            internal static readonly Bind fr_storage=ResidentLibrary.Bind<Bind>(nameof(fr_storage));
        }
        private readonly struct Edge
        {
            internal readonly int Order;
            internal readonly Storage Target;
            internal Edge(int order,Storage target) { Order=order; Target=target; }
        }

        private readonly FluxDevices self;
        private readonly Host callback;
        private readonly int begin;
        private readonly Edge[] edges;
        private readonly int[] table;
        private int cursor,initial;
        private long sampled,full,expires;
        private bool armed;

        internal StoragePlan(FluxDevices self,Roster entries)
        {
            this.self=self;
            callback=BeforeHost;
            var mod=typeof(Storage).Module;
            if(mod.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b"))
                throw new NotSupportedException("Unknown storage method");
            var gate=AccessTools.DeclaredMethod(typeof(StorageBase),
                "Mafi.Core.Ports.IEntityWithPortsEarlyExit.CouldReceiveFromPortEarlyExit");
            if(gate?.GetMethodBody()?.GetILAsByteArray()?.Length!=39 || Harmony.GetPatchInfo(gate)?.Owners.Count>0)
                throw new NotSupportedException("Modified storage gate");
            var sources=self.lane.StoragePorts;
            var ordered=new List<Edge>();
            var links=new List<int>();
            int i=0;
            for(int order=0;order<entries.Count && i<self.rows.Length;++order)
            {
                if(!ReferenceEquals(entries[order],self.rows[i])) continue;
                for(int j=0;j<sources[i].Length;++j)
                {
                    if(!(sources[i][j].ConnectedTo.ValueOrNull is Storage storage) ||
                       storage.GetType()!=typeof(Storage) || storage.IsDestroyed) continue;
                    ordered.Add(new Edge(order,storage));
                    links.Add(i); links.Add(j);
                }
                ++i;
            }
            if(i!=self.rows.Length) throw new NotSupportedException("Order changed during binding");
            edges=ordered.ToArray();
            begin=self.liftStops.Length;
            table=new int[begin+edges.Length];
            if(edges.Length==0) return;
            Array.Copy(self.liftStops,table,begin);
            var pin=GCHandle.Alloc(table,GCHandleType.Pinned);
            try
            {
                if(Api.fr_storage(self.ctx,pin.AddrOfPinnedObject(),table.Length,begin,links.ToArray(),links.Count,callback)!=1)
                    throw new NotSupportedException("Storage gate binding");
            }
            catch { pin.Free(); throw; }
            if(self.stopPin.IsAllocated) self.stopPin.Free();
            self.stopPin=pin;
            self.liftStops=table;
        }
        internal void Start() { cursor=0; armed=false; }
        internal void Range(int until)
        {
            armed=false;
            int index=cursor;
            if(index>=edges.Length || edges[index].Order>=until) return;
            initial=index;
            for(;index<edges.Length && edges[index].Order<until;++index)
            {
                var target=edges[index].Target;
                var buffer=target.Buffer.ValueOrNull;
                // No cached buffer references. The device may have changed
                // assignment, capacity or contents in the prior callback.
                bool closed=buffer!=null && !target.IsDestroyed && buffer.Quantity.Value>=buffer.Capacity.Value;
                table[begin+index]=closed?until:0;
                if(closed) { ++full; armed=true; }
                ++sampled;
            }
            cursor=index;
        }
        private int BeforeHost(int words,int sender,int port,int product,int amount,int check)
        {
            if(armed)
            {
                // Invalidate before *any* external call, including a
                // power veto or a callback which changes another storage.
                Array.Clear(table,begin+initial,cursor-initial);
                armed=false;
                ++expires;
            }
            return self.lane.StorageHost(words,sender,port,product,amount,check);
        }
        internal string Report()=> $" fs_links={edges.Length} fs_sampled={sampled} fs_full={full} fs_expired={expires}";
    }
}

internal sealed class FluxStorage : IResidentLane,IDisposable
{
    private readonly FluxDevices driver;
    private readonly FluxDevices.StoragePlan? plan;
    internal FluxStorage(Roster list,ProductProto[] products,Func<int,int,int,int,int,IoPortData,bool,int> send,
        bool batchPower=false,bool agenda=false,bool devices=true,bool lifts=false,bool liftGates=false,bool storage=true)
    {
        driver=new FluxDevices(list,products,send,batchPower,agenda,devices,lifts,liftGates);
        try { if(storage) plan=new FluxDevices.StoragePlan(driver,list); }
        catch { driver.Dispose(); throw; }
    }
    public void Dispose() { driver.Dispose(); GC.KeepAlive(plan); }
    public bool Owns(int entityId)=>driver.Owns(entityId);
    public bool CouldReceive(int receiverId,int port)=>driver.CouldReceive(receiverId,port);
    public int Receive(int receiverId,int port,int productId,int offered,int productLimit,int category,int cap)=>
        driver.Receive(receiverId,port,productId,offered,productLimit,category,cap);
    internal int[] Refusals(Action<int[],IoPortData,int> register)=>driver.Refusals(register);
    internal void Begin(int now) { driver.Begin(now); plan?.Start(); }
    internal void Advance(int order) { plan?.Range(order); driver.Advance(order); }
    internal bool TryLift(Lift lift)=>driver.TryLift(lift);
    internal void Finish() { plan?.Range(int.MaxValue); driver.Finish(); }
    internal string Report()
    {
        string all=driver.Report();
        if(plan==null) return all+" fs_enabled=0";
        return all.Replace("fd_lift_tries","fs_combined_tries").Replace("fd_lift_denied","fs_combined_denied")+
            " fs_enabled=1"+plan.Report();
    }
}
