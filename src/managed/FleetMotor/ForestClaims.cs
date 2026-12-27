using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Threading;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Buildings.Forestry;
using Mafi.Core.Entities;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Trees;
using Trees=Mafi.Collections.Dict<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeData>;
using Pair=System.Collections.Generic.KeyValuePair<Mafi.Core.Terrain.Trees.TreeId,Mafi.Core.Terrain.Trees.TreeData>;
using Tower=Mafi.Core.Buildings.Forestry.ForestryTower;

namespace CoISimProfiler;

// AFD 0.6.2 has two loops over every tree in the world. Each requires
// membership of this tower, directly or through IsTreeReadyForHarvest.
// Keep its exact world order, scoring, job callbacks and claim ledger.
internal static class ForestClaims
{
    private static readonly Type Self=typeof(ForestClaims);
    private static readonly Guid Known=new Guid("8c2c8a25-e587-4e12-8cf5-2a764dde3c06");
    private static int mode,cap,owner,errors;
    private static long scans,built,hits,checks,world,kept,stock,changed,futureLoops,filterLoops;
    private const int FutureToken=0x06000135,FilterToken=0x0600012b;
    private static readonly long[] calls=new long[2],ticks=new long[2];
    private static readonly AccessTools.StructFieldRef<Trees.Enumerator,int> Position=
        AccessTools.StructFieldRefAccess<Trees.Enumerator,int>("m_index");
    private static readonly AccessTools.FieldRef<Trees,int> Version=AccessTools.FieldRefAccess<Trees,int>("m_version");
    private static readonly AccessTools.FieldRef<Trees,int> End=AccessTools.FieldRefAccess<Trees,int>("m_count");
    private static readonly AccessTools.FieldRef<Set<TreeId>,int> LocalVersion=
        AccessTools.FieldRefAccess<Set<TreeId>,int>("m_version");
    private static readonly Func<Trees,TreeId,int> Find=(Func<Trees,TreeId,int>)
        AccessTools.DeclaredMethod(typeof(Trees),"findEntry").CreateDelegate(typeof(Func<Trees,TreeId,int>));
    private sealed class Page
    {
        internal readonly Trees All;
        internal readonly Set<TreeId> Local;
        internal readonly int Revision,Generation;
        internal readonly int[] Slots;
        internal readonly int Size;
        internal Page(Trees all,Set<TreeId> local)
        {
            All=all;Local=local;Revision=Version(all);Generation=LocalVersion(local);
            Slots=new int[local.Count];
            foreach(var id in local)
            {
                int slot=Find(all,id);
                if(slot>=0)Slots[Size++]=slot; // absent keys were removed from the global map
            }
            Array.Sort(Slots,0,Size);
        }
        internal bool Matches(Trees all,Set<TreeId> local)=>
            ReferenceEquals(All,all)&&ReferenceEquals(Local,local)&&Version(all)==Revision&&LocalVersion(local)==Generation;
        internal bool Check()
        {
            ++checks;
            int i=0;
            var cursor=All.GetEnumerator();
            try
            {
                while(cursor.MoveNext())
                {
                    var row=cursor.Current;
                    if(!row.Key.Equals(row.Value.Id))return false;
                    if(!Local.Contains(row.Key))continue;
                    if(i>=Size||Slots[i++]!=Position(ref cursor)-1)return false;
                }
            }
            finally{cursor.Dispose();}
            return i==Size;
        }
        internal IEnumerator<Pair> Read()
        {
            // The original enumerator still checks version and reads the
            // current value at each slot. No TreeData survives a query.
            var cursor=All.GetEnumerator();
            try
            {
                for(int i=0;i<=Size;++i)
                {
                    if(LocalVersion(Local)!=Generation)
                    {
                        // A membership change in a callback resumes the
                        // complete iteration after the last yielded row.
                        ++changed;
                        while(cursor.MoveNext())yield return cursor.Current;
                        yield break;
                    }
                    bool final=i==Size;
                    int slot=final?End(All):Slots[i];
                    Position(ref cursor)=slot;
                    if(!cursor.MoveNext())yield break;
                    if(final||Position(ref cursor)!=slot+1)
                        throw new InvalidOperationException("Unexpected tree slot");
                    yield return cursor.Current;
                }
            }
            finally{cursor.Dispose();}
        }
    }
    private static Page? cache;
    private static IEnumerator<Pair> Open(ITreesManager source,Tower tower,int bit)
    {
        var all=source.Trees;
        if(bit==1)++futureLoops;else ++filterLoops;
        if((mode&bit)==0||errors!=0||source.GetType()!=typeof(TreesManager))return all.GetEnumerator();
        return Cursor(all,tower);
    }
    private static IEnumerator<Pair> Cursor(IReadOnlyDictionary<TreeId,TreeData> input,Tower tower)
    {
        int current=Thread.CurrentThread.ManagedThreadId;
        if(owner==0)Interlocked.CompareExchange(ref owner,current,0);
        if(current!=owner||tower==null||tower.GetType()!=typeof(Tower)||input.GetType()!=typeof(Trees)||
            !(tower.Trees is Set<TreeId> subset)||subset.GetType()!=typeof(Set<TreeId>)||subset.Count*2L>input.Count)
        {++stock;return input.GetEnumerator();}
        ++scans;
        var all=(Trees)input;
        var page=cache;
        if(page==null||!page.Matches(all,subset))
        {
            page=new Page(all,subset);
            ++built;
            if(!page.Matches(all,subset)){++changed;return input.GetEnumerator();}
            cache=page;
        }
        else ++hits;
        if((scans&63)==1&&!page.Check())
        {++errors;cache=null;return input.GetEnumerator();}
        world+=all.Count;kept+=page.Size;
        return page.Read();
    }

    private static IEnumerable<CodeInstruction> Loop(IEnumerable<CodeInstruction> instructions,MethodBase original)
    {
        var src=instructions.ToList();
        // Removing the timer and the transpiler can rebuild this method
        // after Reset has already released the active world's references.
        bool first=original.MetadataToken==FutureToken;
        int site=first?28:23;
        if(original.Module.ModuleVersionId!=Known||(!first&&original.MetadataToken!=FilterToken)||src.Count!=(first?248:118)||
           !src[site-1].Calls(AccessTools.DeclaredMethod(typeof(ITreesManager),"get_Trees"))||
           !src[site].Calls(AccessTools.DeclaredMethod(typeof(IEnumerable<Pair>),"GetEnumerator"))||
           src[site].labels.Count!=0||src[site].blocks.Count!=0||src[site-1].labels.Count!=0||src[site-1].blocks.Count!=0)
            throw new NotSupportedException("AFD tree iteration changed");
        src[site-1]=new CodeInstruction(first?OpCodes.Ldarg_1:OpCodes.Ldarg_0);
        src[site]=new CodeInstruction(first?OpCodes.Ldc_I4_1:OpCodes.Ldc_I4_2);
        src.Insert(site+1,CodeInstruction.Call(Self,nameof(Open)));
        return src;
    }

    private static bool Match(MethodInfo? method,int token,string hash)
    {
        if(method==null||method.MetadataToken!=token||Harmony.GetPatchInfo(method)?.Owners.Count>0)return false;
        byte[]? bytes=method.GetMethodBody()?.GetILAsByteArray();
        if(bytes==null)return false;
        using var sha=SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","")==hash;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(!ModCompatibility.Active("AutoForestryDesignations"))return;
        if(typeof(TreesManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b")||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))return;
        var modules=AppDomain.CurrentDomain.GetAssemblies().Where(a=>!a.IsDynamic&&a.GetName().Name=="AutoForestryDesignations").ToArray();
        if(modules.Length!=1||modules[0].ManifestModule.ModuleVersionId!=Known)return;
        var t=modules[0].GetType("AutoForestryDesignations.AutoForestryDesignation");
        if(t==null)return;
        bool Clean(Type type,params string[] names)
        {
            foreach(string n in names)
            {
                var methods=AccessTools.GetDeclaredMethods(type).Where(x=>x.Name==n).ToArray();
                if(methods.Length==0||methods.Any(x=>Harmony.GetPatchInfo(x)?.Owners.Count>0))return false;
            }
            return true;
        }
        if(!Clean(typeof(Tower),"get_Trees","get_Area","IsTreeReadyForHarvest")||
           !Clean(typeof(TreesManager),"get_Trees")||!Clean(typeof(Entity),"get_IsEnabled")||
           !Clean(typeof(Set<TreeId>),"Contains","GetEnumerator","get_Count")||
           !Clean(typeof(Trees),"findEntry","GetEnumerator")||!Clean(typeof(Trees.Enumerator),"MoveNext","get_Current")||
           !Clean(typeof(TreeData),"get_IsValid","get_HarvestedProductId","get_Position2f")||
           !Clean(typeof(PolygonTerrainArea2i),"Contains"))return;
        var future=AccessTools.DeclaredMethod(t,"FindAndClaimFutureHarvest");
        var filter=AccessTools.DeclaredMethod(t,"FilterGloballyClaimedHarvestPostfix");
        // A loaded DLL alone does not imply an active mod in this world.
        var existing=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(Tower),"FindClosestTreeForHarvestFor"));
        if(existing==null||existing.Postfixes.Count!=1||existing.Postfixes[0].PatchMethod!=filter||
           existing.Prefixes.Count!=0||existing.Transpilers.Count!=0||existing.Finalizers.Count!=0||
           existing.InnerPrefixes.Count!=0||existing.InnerPostfixes.Count!=0)return;
        void Hook(MethodInfo m,int bit)
        {
            h.Patch(m,transpiler:new HarmonyMethod(Self,nameof(Loop)));
            cap|=bit;
        }
        if(Match(future,0x06000135,"A62AFC505B74A5BFED320DD434A109F9FB0A1771864ABDF806B7730690CA47D8"))
            Hook(future!,1);
        if(Match(filter,0x0600012b,"E1F55DC001827BB23CBEC73569FBE68DA9812955556DC481BC7794F2BEF50EBF"))
            Hook(filter!,2);
    }
    internal static void Select(int requested)
    {
        if((uint)requested>3)throw new ArgumentOutOfRangeException(nameof(requested));
        mode=requested&cap;
        scans=built=hits=world=kept=checks=stock=changed=futureLoops=filterLoops=0;
        Array.Clear(calls,0,calls.Length);Array.Clear(ticks,0,ticks.Length);
    }
    internal static void Reset()
    {
        cap=owner=errors=0;cache=null;Select(0);
    }
    internal static string Report()
    {
        string Timing(string name,int i)=>FormattableString.Invariant($" af_{name}_n={calls[i]} af_{name}_ms={ticks[i]*1000.0/Stopwatch.Frequency:F5}");
        return $"af_mode={mode} af_cap={cap} af_scans={scans} af_rebuild={built} af_hits={hits} af_map={world} af_kept={kept} "+
            $"af_check={checks} af_diff={errors} af_off={stock} af_change={changed} af_future_loops={futureLoops} af_filter_loops={filterLoops}"+
            Timing("future",0)+Timing("filter",1);
    }
}
