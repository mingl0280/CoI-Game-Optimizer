using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Products;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Trucks;
using Registry=Mafi.Core.Vehicles.VehicleBuffersRegistry;

namespace CoISimProfiler;

// b640. Keep all priority groups, shuffle draws, availability checks,
// assignments and callbacks. Read the large TruckData records by reference
// in the two callback-free inner loops. No cache of a truck or a buffer.
internal static class BalanceSlice
{
    internal const int Filter=1,Nearest=2,TypeMatch=4;
    private static int available,flags,groups,scanned,choices,distances;
    private static readonly Type row=AccessTools.Inner(typeof(Registry),"TruckData");
    private static readonly Type list=typeof(Lyst<>).MakeGenericType(row);
    private static readonly Type nonMolten=AccessTools.Inner(typeof(ProductType),"NonMoltenSentinel");
    private const string byProduct="<balanceBuffers>g__balanceBuffersForProduct|106_4";
    internal static void BeginWindow()=>groups=scanned=choices=distances=0;
    internal static void Select(int requested)
    {
        if((uint)requested>7) throw new ArgumentOutOfRangeException(nameof(requested));
        flags=requested&available;
        BeginWindow();
    }
    internal static void Reset()
    {
        available=0;
        Select(0);
    }
    internal static string Report()=>FormattableString.Invariant(
        $"bs_cap={available} bs_flags={flags} bs_groups={groups} bs_scan={scanned} bs_choices={choices} bs_distance={distances}");

    private static bool Match(Type? a,Type? b)
    {
        // ProductType compares the special sentinels using Type.op_Equality.
        // The final concrete type test is IL ceq (reference equality).
        if(ReferenceEquals(a,b)) return true;
        if(a==null || b==null) return a==null && b==null;
        if(a==typeof(ProductType) || b==typeof(ProductType)) return true;
        if(a==nonMolten) return b==nonMolten || b!=typeof(MoltenProductProto);
        if(b==nonMolten) return a!=typeof(MoltenProductProto);
        return false;
    }
    private static bool Accept(Truck truck,Option<IEntityAssignedWithVehicles> assigned,ProductProto product)
    {
        var kind=truck.ProductType;
        if(kind.HasValue && !product.Type.Matches(kind.Value)) return false;
        if(!(assigned.ValueOrNull is Storage store)) return true;
        var held=store.StoredProduct;
        return held.HasValue && !(held.Value!=product);
    }
    private static Fix64 Distance(ref Tile2f a,Tile2f b)
    {
        long x=(long)a.X.RawValue-b.X.RawValue;
        long y=(long)a.Y.RawValue-b.Y.RawValue;
        if(x<int.MinValue || x>int.MaxValue || y<int.MinValue || y>int.MaxValue)
            return a.DistanceSqrTo(b);
        long d=unchecked(x*x+y*y);
        return d<0?a.DistanceSqrTo(b):Fix64.FromRaw(d);
    }
    private static void Count(int n,bool filter)
    {
        if(filter) { ++groups; scanned+=n; }
        else { ++choices; distances+=n; }
    }
    private static List<CodeInstruction> Gate(CodeInstruction first,int mask,ILGenerator g)
    {
        var original=g.DefineLabel();
        var f=CodeInstruction.LoadField(typeof(BalanceSlice),nameof(flags)).MoveLabelsFrom(first);
        first.labels.Add(original);
        return new List<CodeInstruction>{f,new CodeInstruction(OpCodes.Ldc_I4,mask),
            new CodeInstruction(OpCodes.And),new CodeInstruction(OpCodes.Brfalse,original)};
    }
    private static IEnumerable<CodeInstruction> Types(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=77 || c[75].opcode!=OpCodes.Ceq || (c[1].operand as FieldInfo)?.Name!="m_protoType")
            throw new NotSupportedException("Product types");
        var add=Gate(c[0],TypeMatch,generator);
        foreach(int i in new[]{0,1,5,6}) add.Add(c[i].Clone());
        add.Add(CodeInstruction.Call(typeof(BalanceSlice),nameof(Match)));
        add.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(0,add);
        return c;
    }

    private static IEnumerable<CodeInstruction> Products(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=630 || (c[12].operand as FieldInfo)?.Name!="m_trucksToBalanceCache" ||
           (c[27].operand as FieldInfo)?.Name!="Product" || (c[64].operand as FieldInfo)?.Name!="m_allTrucksPerProductCache" ||
           (c[66].operand as MethodInfo)?.Name!="Add" || (c[81].operand as MethodInfo)?.Name!="MoveNext" ||
           c[83].opcode!=OpCodes.Ldarg_0 || c[11].blocks.Count!=0)
            throw new NotSupportedException("Truck preprocessing");
        var data=generator.DeclareLocal(row.MakeArrayType());
        var n=generator.DeclareLocal(typeof(int));
        var i=generator.DeclareLocal(typeof(int));
        var v=generator.DeclareLocal(row.MakeByRefType());
        var loop=generator.DefineLabel();
        var next=generator.DefineLabel();
        var test=generator.DefineLabel();
        var finish=generator.DefineLabel();
        c[83].labels.Add(finish);
        var add=Gate(c[11],Filter,generator);
        add.AddRange(new[]{
            c[11].Clone(),c[12].Clone(),new CodeInstruction(OpCodes.Dup),
            CodeInstruction.LoadField(list,"m_items"),new CodeInstruction(OpCodes.Stloc,data),
            CodeInstruction.LoadField(list,"m_size"),new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Stloc,n),
            new CodeInstruction(OpCodes.Ldc_I4_1),CodeInstruction.Call(typeof(BalanceSlice),nameof(Count)),
            new CodeInstruction(OpCodes.Ldc_I4_0),new CodeInstruction(OpCodes.Stloc,i),new CodeInstruction(OpCodes.Br,test),
            new CodeInstruction(OpCodes.Ldloc,data).WithLabels(loop),new CodeInstruction(OpCodes.Ldloc,i),
            new CodeInstruction(OpCodes.Ldelema,row),new CodeInstruction(OpCodes.Stloc,v),
            new CodeInstruction(OpCodes.Ldloc,v),c[20].Clone(),new CodeInstruction(OpCodes.Ldloc,v),c[44].Clone(),
            c[26].Clone(),c[27].Clone(),CodeInstruction.Call(typeof(BalanceSlice),nameof(Accept)),
            new CodeInstruction(OpCodes.Brfalse,next),
            c[63].Clone(),c[64].Clone(),new CodeInstruction(OpCodes.Ldloc,v),new CodeInstruction(OpCodes.Ldobj,row),c[66].Clone()
        });
        for(int k=67;k<=79;k++)
            add.Add(k==68 || k==70 || k==75 ? new CodeInstruction(OpCodes.Ldloc,v):c[k].Clone());
        add.AddRange(new[]{
            new CodeInstruction(OpCodes.Ldloc,i).WithLabels(next),new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.Add),new CodeInstruction(OpCodes.Stloc,i),
            new CodeInstruction(OpCodes.Ldloc,i).WithLabels(test),new CodeInstruction(OpCodes.Ldloc,n),
            new CodeInstruction(OpCodes.Blt,loop),new CodeInstruction(OpCodes.Br,finish)
        });
        c.InsertRange(11,add);
        return c;
    }

    private static IEnumerable<CodeInstruction> Closest(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=81 || (c[15].operand as MethodInfo)?.Name!="get_Item" ||
           (c[44].operand as MethodInfo)?.Name!="DistanceSqrTo" || (c[77].operand as MethodInfo)?.Name!="get_Count" ||
           c[80].opcode!=OpCodes.Ret) throw new NotSupportedException("Closest truck");
        var data=generator.DeclareLocal(row.MakeArrayType());
        var n=generator.DeclareLocal(typeof(int));
        var v=generator.DeclareLocal(row.MakeByRefType());
        var add=Gate(c[4],Nearest,generator);
        add.AddRange(new[]{
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(list,"m_items"),new CodeInstruction(OpCodes.Stloc,data),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(list,"m_size"),new CodeInstruction(OpCodes.Dup),
            new CodeInstruction(OpCodes.Stloc,n),new CodeInstruction(OpCodes.Ldc_I4_0),CodeInstruction.Call(typeof(BalanceSlice),nameof(Count))
        });
        var labels=new Dictionary<Label,Label>();
        for(int k=5;k<c.Count;k++)
            foreach(var label in c[k].labels) labels.Add(label,generator.DefineLabel());
        for(int k=4;k<c.Count;k++)
        {
            CodeInstruction op=k switch
            {
                13 or 59=>new CodeInstruction(OpCodes.Ldloc,data),
                15 or 61=>new CodeInstruction(OpCodes.Ldelema,row),
                16=>new CodeInstruction(OpCodes.Stloc,v),
                21 or 24 or 33 or 42 or 54=>new CodeInstruction(OpCodes.Ldloc,v),
                35 or 44=>CodeInstruction.Call(typeof(BalanceSlice),nameof(Distance)),
                76=>new CodeInstruction(OpCodes.Ldloc,n),
                77=>new CodeInstruction(OpCodes.Nop),
                _=>c[k].Clone()
            };
            if(op.operand is Label target) op.operand=labels[target];
            if(k!=4) foreach(var label in c[k].labels) op.labels.Add(labels[label]);
            add.Add(op);
        }
        c.InsertRange(4,add);
        return c;
    }

    private static bool Native(Type t,string name,int size=0)
    {
        var m=AccessTools.DeclaredMethod(t,name);
        return m!=null && !(Harmony.GetPatchInfo(m)?.Owners.Count>0) &&
            (size==0 || m.GetMethodBody()?.GetILAsByteArray()?.Length==size);
    }
    internal static void Install(Harmony h) => InstallRegistry(h,true);
    internal static void InstallRegistry(Harmony h,bool globalTypes=false)
    {
        Reset();
        if(typeof(Registry).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Fix32).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        void Add(Type type,string name,string method,int bit)
        {
            h.Patch(AccessTools.DeclaredMethod(type,name),transpiler:new HarmonyMethod(typeof(BalanceSlice),method));
            available|=bit;
        }
        bool stock=Native(typeof(ProductType),"Matches",238);
        if(stock && globalTypes)
            Add(typeof(ProductType),"Matches",nameof(Types),TypeMatch);
        if(Native(typeof(Registry),byProduct,2127) && Native(typeof(Truck),"get_ProductType",12) &&
            Native(typeof(ProductProto),"get_Type",7) && Native(typeof(StorageBase),"get_StoredProduct",47) &&
            stock)
            Add(typeof(Registry),byProduct,nameof(Products),Filter);
        if(Native(typeof(Registry),"getClosestTruckIndex",225) && Native(typeof(Tile2f),"DistanceSqrTo",48))
            Add(typeof(Registry),"getClosestTruckIndex",nameof(Closest),Nearest);
    }
}
