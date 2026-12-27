using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Entities.Static;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Mafi.Core.Vehicles;
using Members=Mafi.Collections.Set<Mafi.Core.Terrain.Designation.TerrainDesignation>;
using Unreachable=Mafi.Collections.IReadOnlySet<Mafi.Core.Terrain.Designation.IDesignation>;
using SourceList=Mafi.Collections.Lyst<Mafi.Core.Vehicles.RegisteredOutputBuffer>;
using Outputs=Mafi.Collections.Set<Mafi.Core.Entities.Static.IEntityAssignedAsOutput>;

namespace CoISimProfiler;

// Dig and Ratio operate on the game's mining designations. Pending and
// Sources additionally require an active, compatible ATD in this world.
// Only roster identity and immutable type membership survive a request. Always
// read the live fulfillment bitmap, route, quantity, reservation and product.
internal static class MineDispatch
{
    internal const int Pending=1,Sources=2,Dig=4,Ratio=8;
    private static readonly Type Self=typeof(MineDispatch);
    private static Type indexType=null!;
    private static MethodInfo find=null!;
    private static FieldInfo outputs=null!;
    private static Func<object,ProductProto,SourceList?> lookup=null!;
    private static bool atdInstalled;
    private static readonly AccessTools.FieldRef<Members,int> Version=AccessTools.FieldRefAccess<Members,int>("m_version");
    private static readonly AccessTools.FieldRef<Outputs,int> OutputsVersion=AccessTools.FieldRefAccess<Outputs,int>("m_version");
    private static readonly Dictionary<Members,Entry> Towers=new Dictionary<Members,Entry>();
    private static int mode,owner,builds,hits,pending,selected,scans,reads,materialHits,checks,sourceReads,ratioReads,cells;
    private static Outputs? lastOutputs;
    private static int lastOutputVersion;
    private static bool lastMaterial;
    internal static int Mismatches {get;private set;}
    private sealed class Entry
    {
        internal int Version;
        internal TerrainDesignation[] All=Array.Empty<TerrainDesignation>();
        internal TerrainDesignation[]? Mining;
        internal TerrainDesignationProto? Mine,Level;
    }
    private static MethodInfo Method(Type t,string name)=>AccessTools.DeclaredMethod(t,name)??throw new MissingMethodException(t.Name,name);
    private static FieldInfo Field(Type t,string name)=>AccessTools.Field(t,name)??throw new MissingFieldException(t.Name,name);
    private static bool Active(int flag)=>(mode&flag)!=0 && Mismatches==0 &&
        System.Threading.Thread.CurrentThread.ManagedThreadId==owner;
    private static void Clear(){Towers.Clear();lastOutputs=null;}
    internal static void Select(int flags)
    {
        if((flags&~15)!=0)throw new ArgumentOutOfRangeException(nameof(flags));
        Clear();mode=atdInstalled?flags:flags&(Dig|Ratio);
        BeginWindow();
    }
    internal static void BeginWindow()
    {
        owner=System.Threading.Thread.CurrentThread.ManagedThreadId;
        builds=hits=pending=selected=scans=reads=materialHits=checks=sourceReads=ratioReads=cells=0;
    }
    internal static void ResetAtd()
    {
        atdInstalled=false;
        mode&=Dig|Ratio;
        indexType=null!;
        find=null!;outputs=null!;lookup=null!;
        Clear();
    }
    internal static void Reset(){ResetAtd();Select(0);Mismatches=0;}
    internal static string Report()=>
        $"md_mode={mode} md_build={builds} md_hit={hits} md_pending={pending} md_tests={selected} md_dig={scans} md_dig_read={reads} "+
        $"md_sources={sourceReads} md_routes={materialHits} md_ratio={ratioReads} md_cells={cells} md_checks={checks} md_mismatch={Mismatches}";
    internal static void Install(Harmony h)
    {
        if(typeof(MineTower).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b"))
            throw new NotSupportedException("Unsupported game mine build");
        Reset();
        Patch(h,typeof(TerrainMiningManager),"TryFindClosestReadyToMine",nameof(AddCollect),365);
        Patch(h,typeof(TerrainDesignation),"RatioOfNonFulfilledTilesWithoutProduct",nameof(AddRatio),187);
    }
    private static void Patch(Harmony h,Type t,string method,string name,int bytes)
    {
        var target=Method(t,method);
        var info=Harmony.GetPatchInfo(target);
        if(target.GetMethodBody()?.GetILAsByteArray()?.Length!=bytes || (info!=null &&
           (info.Transpilers.Count!=0 || info.Prefixes.Any(p=>p.PatchMethod.DeclaringType!=typeof(JobProbe)) ||
            info.Postfixes.Count>0 || info.Finalizers.Any(p=>p.PatchMethod.DeclaringType!=typeof(JobProbe)))))
            throw new NotSupportedException("Changed mine method "+method);
        h.Patch(target,transpiler:new HarmonyMethod(Self,name));
    }
    internal static void InstallAtd(Harmony h)
    {
        var atd=ModCompatibility.Atd;
        if(atd==null)return;
        if(!AtdBuild.Known(atd.ManifestModule.ModuleVersionId))
            throw new NotSupportedException("Unsupported ATD mine build");
        var host=atd.GetType("AutoTerrainDesignations.AutoDepthDesignation",true)!;
        indexType=Field(typeof(VehicleBuffersRegistry),"m_registeredBuffersPerProduct").FieldType;
        var entry=indexType.GetGenericArguments()[1];
        find=Method(indexType,"TryGetValue");
        outputs=Field(entry,"OutputBuffers");
        if(outputs.FieldType!=typeof(SourceList) || find.GetParameters().Length!=2 ||
           find.GetParameters()[0].ParameterType!=typeof(ProductProto) || find.GetParameters()[1].ParameterType!=entry.MakeByRefType())
            throw new NotSupportedException("Changed buffer index");
        var read=new DynamicMethod("ReadSourceList",typeof(SourceList),new[]{typeof(object),typeof(ProductProto)},true);
        var il=read.GetILGenerator();
        var local=il.DeclareLocal(entry);
        var no=il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Castclass,indexType);il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca,local);il.Emit(OpCodes.Callvirt,find);il.Emit(OpCodes.Brfalse,no);
        il.Emit(entry.IsValueType?OpCodes.Ldloca:OpCodes.Ldloc,local);
        il.Emit(OpCodes.Ldfld,outputs);il.Emit(OpCodes.Ret);
        il.MarkLabel(no);il.Emit(OpCodes.Ldnull);il.Emit(OpCodes.Ret);
        lookup=(Func<object,ProductProto,SourceList?>)read.CreateDelegate(typeof(Func<object,ProductProto,SourceList?>));
        Patch(h,host,"HasPendingExcavationJobs",nameof(AddPending),133);
        Patch(h,host,"GetIdleDumpingSources",nameof(AddLookup),65);
        Patch(h,host,"CanSourceSupplyIdleDumping",nameof(AddRoute),165);
        atdInstalled=true;
    }

    private static Entry? Roster(MineTower tower)
    {
        if(!(tower.ManagedDesignations is Members set) || set.GetType()!=typeof(Members))return null;
        int stamp=Version(set);
        if(!Towers.TryGetValue(set,out var entry))Towers[set]=entry=new Entry();
        else if(stamp==entry.Version && entry.All.Length==set.Count)
        {
            ++hits;
            if((hits&255)!=1)return entry;
            ++checks;
            int pos=0;
            foreach(var d in set)if(!ReferenceEquals(d,entry.All[pos++])){++Mismatches;return null;}
            return entry;
        }
        ++builds;
        var all=new TerrainDesignation[set.Count];
        int i=0;
        foreach(var d in set)all[i++]=d;
        if(stamp!=Version(set) || i!=all.Length)return null;
        entry.All=all;entry.Version=stamp;
        entry.Mining=null;
        return entry;
    }
    private static bool TryPending(MineTower tower,TerrainDesignationProto mine,TerrainDesignationProto level,out bool result)
    {
        result=false;
        if(!Active(Pending))return false;
        var entry=Roster(tower);
        if(entry==null)return false;
        if(entry.Mining==null || !ReferenceEquals(mine,entry.Mine) || !ReferenceEquals(level,entry.Level))
        {
            var ranked=new List<TerrainDesignation>();
            foreach(var d in entry.All)
            {
                var id=d.Prototype.Id;
                if(id==mine.Id || id==level.Id)ranked.Add(d);
            }
            entry.Mine=mine;entry.Level=level;entry.Mining=ranked.ToArray();
        }
        foreach(var d in entry.Mining)
        {
            ++selected;
            if(d.IsMiningNotFulfilled){result=true;break;}
        }
        if((++pending&255)==1)
        {
            ++checks;
            bool expected=false;
            foreach(var d in tower.ManagedDesignations)
            {
                var id=d.Prototype.Id;
                if((id==mine.Id || id==level.Id) && d.IsMiningNotFulfilled){expected=true;break;}
            }
            if(expected!=result){++Mismatches;return false;}
        }
        return true;
    }
    private static bool TryLookup(object? index,MethodInfo? method,FieldInfo? field,ProductProto product,out SourceList? list)
    {
        list=null;
        if(!Active(Sources) || index==null || index.GetType()!=indexType || !Equals(find,method) || !Equals(outputs,field))return false;
        list=lookup(index,product);
        if((++sourceReads&255)==1)
        {
            ++checks;
            object?[] args={product,null};
            var expected=find.Invoke(index,args) is true?outputs.GetValue(args[1]) as SourceList:null;
            if(!ReferenceEquals(expected,list)){++Mismatches;return false;}
        }
        return true;
    }
    private static bool HasMaterial(IEnumerable<IEntityAssignedAsOutput> assigned,Func<IEntityAssignedAsOutput,bool> test)
    {
        if(!Active(Sources) || !(assigned is Outputs set) || set.GetType()!=typeof(Outputs))return assigned.Any(test);
        int version=OutputsVersion(set);
        if(ReferenceEquals(lastOutputs,set) && lastOutputVersion==version)
        {
            if((++materialHits&1023)==1)
            {
                ++checks;
                bool current=assigned.Any(test);
                if(lastMaterial!=current){++Mismatches;return current;}
            }
            return lastMaterial;
        }
        bool result=assigned.Any(test);
        lastOutputVersion=version;lastOutputs=set;lastMaterial=result;
        return result;
    }
    private static bool TryCollect(MineTower tower,bool amphibious,RelTile1i limit,bool overflow,bool check,
        Unreachable unreachable,Lyst<TerrainDesignation> cache)
    {
        if(!Active(Dig))return false;
        var entry=Roster(tower);
        if(entry==null)return false;
        ++scans;
        var all=entry.All;
        reads+=all.Length;
        foreach(var d in all)
            if(d.IsReadyToBeMined(amphibious,limit) && d.CanBeAssigned(overflow) &&
                (!check || !unreachable.Contains(d)))cache.Add(d);
        return true;
    }
    private static bool TryRatio(TerrainManager terrain,TerrainDesignation d,LooseProductProto product,out Percent result)
    {
        result=default;
        if(!Active(Ratio))return false;
        int width=terrain.TerrainWidth;
        var at=d.OriginTileCoord;
        if(at.X<0 || at.Y<0 || at.X>width-5 || at.Y>terrain.TerrainHeight-5)return false;
        int start=at.Y*width+at.X;
        uint done=d.TilesFulfilledBitmap;
        int total=0,missing=0;
        for(int y=0;y<5;++y,start+=width)
        {
            for(int x=0;x<5;++x,done>>=1)
            {
                if((done&1)!=0)continue;
                ++total;
                if(terrain.GetFirstLayer(new Tile2iIndex(start+x)).Material.MinedProduct!=product)++missing;
            }
        }
        result=total==0?Percent.Zero:Percent.FromRatio(missing,total,false);
        ++ratioReads;cells+=total;
        return true;
    }

    private static CodeInstruction Op(OpCode op,object? arg=null)=>new CodeInstruction(op,arg);
    private static CodeInstruction Call(string name)=>Op(OpCodes.Call,Method(Self,name));
    private static CodeInstruction Load(MethodBase original,string name)=>Op(OpCodes.Ldsfld,Field(original.DeclaringType!,name));
    private static IEnumerable<CodeInstruction> AddPending(IEnumerable<CodeInstruction> instructions,ILGenerator generator,MethodBase original)
    {
        var code=instructions.ToList();
        if(code.Count!=51 || code[10].opcode!=OpCodes.Ldarg_0 || (code[11].operand as MethodInfo)?.Name!="get_ManagedDesignations")
            throw new NotSupportedException("ATD pending loop");
        var slow=generator.DefineLabel();
        var result=generator.DeclareLocal(typeof(bool));
        var first=Op(OpCodes.Ldarg_0).MoveLabelsFrom(code[10]);
        code[10].labels.Add(slow);
        code.InsertRange(10,new[]{first,Load(original,"s_miningProto"),Load(original,"s_levelingProto"),Op(OpCodes.Ldloca,result),
            Call(nameof(TryPending)),Op(OpCodes.Brfalse,slow),Op(OpCodes.Ldloc,result),Op(OpCodes.Ret)});
        return code;
    }
    private static IEnumerable<CodeInstruction> AddLookup(IEnumerable<CodeInstruction> instructions,ILGenerator generator,MethodBase original)
    {
        var code=instructions.ToList();
        var slow=generator.DefineLabel();code[0].labels.Add(slow);
        var result=generator.DeclareLocal(typeof(SourceList));
        code.InsertRange(0,new[]{Load(original,"s_idleDumpingOutputIndex"),Load(original,"s_idleDumpingFindProductBuffers"),
            Load(original,"s_idleDumpingOutputBuffers"),Op(OpCodes.Ldarg_0),Op(OpCodes.Ldloca,result),
            Call(nameof(TryLookup)),Op(OpCodes.Brfalse,slow),Op(OpCodes.Ldloc,result),Op(OpCodes.Ret)});
        return code;
    }
    private static IEnumerable<CodeInstruction> AddRoute(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();
        var any=code.Single(x=>x.operand is MethodInfo m && m.DeclaringType==typeof(Enumerable) && m.Name=="Any" &&
            m.GetGenericArguments().Single()==typeof(IEntityAssignedAsOutput));
        any.operand=Method(Self,nameof(HasMaterial));
        return code;
    }
    private static IEnumerable<CodeInstruction> AddCollect(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();
        if(code.Count!=123 || code[30].opcode!=OpCodes.Ldarg_1 || code[66].opcode!=OpCodes.Ldarg_0 ||
           !(code[28].operand is FieldInfo f) || f.Name!="m_designationsCache" ||
           !code[66].labels.Contains((Label)code[60].operand))throw new NotSupportedException("Mining candidate loop");
        code.InsertRange(30,new[]{Op(OpCodes.Ldarg_1).MoveLabelsFrom(code[30]),Op(OpCodes.Ldloc_2),Op(OpCodes.Ldloc_3),
            code[44].Clone(),Op(OpCodes.Ldloc_1),Op(OpCodes.Ldloc_0),Op(OpCodes.Ldarg_0),code[28].Clone(),
            Call(nameof(TryCollect)),Op(OpCodes.Brtrue,code[60].operand)});
        return code;
    }
    private static IEnumerable<CodeInstruction> AddRatio(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var code=instructions.ToList();
        if(code.Count!=77 || (code[3].operand as MethodInfo)?.Name!="get_TerrainManager")throw new NotSupportedException("Preference loop");
        var slow=generator.DefineLabel();code[4].labels.Add(slow);
        var result=generator.DeclareLocal(typeof(Percent));
        code.InsertRange(4,new[]{Op(OpCodes.Dup),Op(OpCodes.Ldarg_0),Op(OpCodes.Ldarg_1),Op(OpCodes.Ldloca,result),
            Call(nameof(TryRatio)),Op(OpCodes.Brfalse,slow),Op(OpCodes.Pop),Op(OpCodes.Ldloc,result),Op(OpCodes.Ret)});
        return code;
    }
}
