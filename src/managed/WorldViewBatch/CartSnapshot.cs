using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities.Static;
using Mafi.Core.Products;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Unity.Entities.Dynamic;
using Mafi.Unity.Vehicles;
using Item=System.Collections.Generic.KeyValuePair<Mafi.Core.Products.ProductSlimId,Mafi.Quantity>;

namespace CoISimProfiler;

// b640. Never hold the truck separately from its current attachment.
// The existing native ground callback, sync, swap, attachment selection,
// render and product buffer ownership all stay in their normal order.
internal static class CartSnapshot
{
    private static readonly Type body=typeof(DynamicGroundEntityMb);
    private static Type Mb(string name)=>body.Assembly.GetType("Mafi.Unity.Vehicles."+name+"Mb",true)!;
    private static readonly Type truck=Mb("Truck"),flat=Mb("FlatBedAttachment"),
        liquid=Mb("TankAttachment"),loose=Mb("DumpAttachment");
    private delegate bool Pair(AttachmentMb instance,Truck owner,ProductProto? product);
    private static Pair copyFlat=null!,copyTank=null!,copyLoose=null!;
    private static int available,mode,calls,empty,bed,tank,dump,unsafePair,driving,spawn;
    internal static void BeginWindow()=>calls=empty=bed=tank=dump=unsafePair=driving=spawn=0;
    internal static void Select(int flags)
    {
        if((uint)flags>1) throw new ArgumentOutOfRangeException(nameof(flags));
        mode=available&flags;
        BeginWindow();
    }
    internal static void Reset(){ available=0; Select(0); }
    internal static string Report()=>FormattableString.Invariant(
        $"ct_cap={available} ct_mode={mode} ct_try={calls} ct_none={empty} ct_bed={bed} ct_tank={tank} ct_dump={dump} ct_reject={unsafePair} ct_road={driving} ct_spawn={spawn}");

    // The two array slots belong to different threads. Copy their live
    // contents and reconstruct the value with its own spare array.
    private static bool Duplicate(Item[]? dst,Item[]? src,int count)
    {
        if(src==null || dst==null || ReferenceEquals(dst,src) ||
           (uint)count>(uint)src.Length || (uint)count>(uint)dst.Length) return false;
        for(int i=0;i<count;i++) dst[i]=src[i];
        return true;
    }
    private static bool Compatible(Quantity amount,ProductProto? item,ProductProto? product)=>
        amount.Value==0 || amount.Value>0 && item is not null && ReferenceEquals(item,product);

    private static Pair Bind(Type t)
    {
        var sync=AccessTools.DeclaredField(t,"m_sync");
        var prep=AccessTools.DeclaredField(t,"m_prep");
        var snapshot=sync.FieldType;
        if(snapshot!=prep.FieldType || !snapshot.IsValueType) throw new NotSupportedException(t.Name);
        var method=new DynamicMethod("Cart_"+t.Name,typeof(bool),
            new[]{typeof(AttachmentMb),typeof(Truck),typeof(ProductProto)},t,true);
        var il=method.GetILGenerator();
        var fail=il.DefineLabel();
        void Owner(){ il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass,t); }
        void Load(FieldInfo source,string name)
        {
            Owner();
            il.Emit(OpCodes.Ldflda,source);
            il.Emit(OpCodes.Ldfld,AccessTools.DeclaredField(snapshot,name));
        }
        Owner();
        il.Emit(OpCodes.Ldfld,AccessTools.DeclaredField(t,"m_truck"));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Bne_Un,fail);
        if(t==flat)
        {
            Load(sync,"Quantity");
            Load(sync,"Product");
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call,AccessTools.Method(typeof(CartSnapshot),nameof(Compatible)));
            il.Emit(OpCodes.Brfalse,fail);
        }
        if(t==loose)
        {
            Load(prep,"Products");
            Load(sync,"Products");
            Load(sync,"ProductsCount");
            il.Emit(OpCodes.Call,AccessTools.Method(typeof(CartSnapshot),nameof(Duplicate)));
            il.Emit(OpCodes.Brfalse,fail);
            Owner();
            Load(prep,"Products");
            foreach(string f in new[]{"ProductsCount","CargoProduct","CargoFullness","IsDumping","SpeedFactor"}) Load(sync,f);
            il.Emit(OpCodes.Newobj,AccessTools.Constructor(snapshot,
                new[]{typeof(Item[]),typeof(int),typeof(Option<ProductProto>),typeof(float),typeof(bool),typeof(float)}));
        }
        else
        {
            Owner();
            Owner();
            il.Emit(OpCodes.Ldfld,sync);
        }
        il.Emit(OpCodes.Stfld,prep);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fail);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return (Pair)method.CreateDelegate(typeof(Pair));
    }

    private static bool Hold(Truck owner,Option<AttachmentMb> attachment,int previous,
        ProductQuantity cargo,Quantity total,bool isEmpty,Option<ProductProto> product)
    {
        ++calls;
        // Reject the default snapshot even when a new vehicle has already
        // acquired its first ground pose. An initial sync can swap only the
        // pose before the first cargo batch.
        if((previous&1)==0 || !owner.IsSpawned || isEmpty!=(total.Value==0) ||
           total.Value<0 || !isEmpty && cargo.Product is null) { ++spawn; return false; }
        if((previous&2)!=0 || owner.GetType()!=typeof(Truck) ||
           owner.SurfaceProvider?.GetType()!=typeof(VehicleSurfaceProvider) ||
           owner.IsDrivingOnRoad || owner.IsInRoadHeightTransition)
        { ++driving; return false; }
        // On regular ground the original base method has already read
        // Position3f and materialized its lazy height cache. No unpaired
        // product rendering, projection, or road-cache read is elided.
        var a=attachment.ValueOrNull;
        if(a is null)
        {
            if(isEmpty && !product.HasValue && !owner.Prototype.AttachmentWhenEmpty.HasValue)
            { ++empty; return true; }
        }
        else
        {
            var t=a.GetType();
            if(t==flat && copyFlat(a,owner,cargo.Product)) { ++bed; return true; }
            if(t==liquid && copyTank(a,owner,cargo.Product)) { ++tank; return true; }
            if(t==loose && copyLoose(a,owner,cargo.Product)) { ++dump; return true; }
        }
        ++unsafePair;
        return false;
    }
    private static IEnumerable<CodeInstruction> Keep(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=52 || (c[1].operand as MethodInfo)?.DeclaringType!=body ||
           (c[4].operand as MethodInfo)?.Name!="GetCargoForVisuals" ||
           (c[50].operand as MethodInfo)?.Name!="SimUpdateEnd" || c[2].labels.Count!=0)
            throw new NotSupportedException("Truck pairing");
        var original=generator.DefineLabel();
        c[2].labels.Add(original);
        var code=new List<CodeInstruction>{
            CodeInstruction.LoadField(typeof(CartSnapshot),nameof(mode)),
            new CodeInstruction(OpCodes.Brfalse,original),
            new CodeInstruction(OpCodes.Call,AccessTools.PropertyGetter(typeof(DeferredDisplay),nameof(DeferredDisplay.FramesHeld))),
            new CodeInstruction(OpCodes.Brfalse,original),c[2].Clone(),c[3].Clone(),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.LoadField(truck,"m_attachment")
        };
        void Value(Type t,string name)
        {
            code.Add(new CodeInstruction(OpCodes.Ldarg_0));
            code.Add(CodeInstruction.LoadField(t,"m_sync",true));
            code.Add(CodeInstruction.LoadField(AccessTools.DeclaredField(t,"m_sync").FieldType,name));
        }
        Value(body,"m_flags");
        foreach(string field in new[]{"Cargo","TotalQuantity","IsEmpty","DefaultProduct"}) Value(truck,field);
        code.Add(CodeInstruction.Call(typeof(CartSnapshot),nameof(Hold)));
        code.Add(new CodeInstruction(OpCodes.Brfalse,original));
        code.Add(new CodeInstruction(OpCodes.Ldarg_0));
        code.Add(new CodeInstruction(OpCodes.Ldarg_0));
        code.Add(CodeInstruction.LoadField(truck,"m_sync"));
        code.Add(new CodeInstruction(OpCodes.Stfld,AccessTools.DeclaredField(truck,"m_prep")));
        code.Add(new CodeInstruction(OpCodes.Ret));
        c.InsertRange(2,code);
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(typeof(Truck).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           !CellOpt.Supported(body.Module.ModuleVersionId,typeof(Truck).Module.ModuleVersionId,typeof(Fix32).Module.ModuleVersionId)) return;
        bool Free(Type t,string name,int bytes=0)
        {
            var list=AccessTools.GetDeclaredMethods(t).Where(m=>m.Name==name).ToArray();
            return list.Length>0 && list.All(m=>(bytes==0 || m.GetMethodBody()?.GetILAsByteArray()?.Length==bytes) &&
                !(Harmony.GetPatchInfo(m)?.Owners.Count>0));
        }
        if(!Free(truck,"SimUpdateEnd",161) || !Free(truck,"SyncUpdate",409) ||
           !Free(flat,"SimUpdateEnd",282) || !Free(loose,"SimUpdateEnd",24) || !Free(liquid,"SimUpdateEnd",41) ||
           !Free(loose,"captureCargoSnapshot",233) || !Free(typeof(VehicleLightsController),"ShouldHaveLights",22) ||
           !Free(typeof(Truck),"GetCargoForVisuals") || !Free(typeof(Truck),"GetCargoBreakdownForVisuals") ||
           !Free(typeof(ProductBuffer),"GetMixedBreakdown") ||
           new[]{flat,loose,liquid}.Any(t=>!Free(t,"SyncUpdate",18))) return;
        var core=typeof(Truck).Assembly;
        foreach(var (type,names) in new (Type,string)[]{
            (typeof(Truck),"get_Cargo GetCargoBreakdown get_Capacity get_IsDumping"),
            (typeof(ProductBuffer),"get_Quantity get_Product get_ProductQuantity"),
            (core.GetType("Mafi.Core.Entities.Entity",true)!,"get_IsEnabled"),
            (core.GetType("Mafi.Core.Entities.Dynamic.PathFindingEntity",true)!,"get_CurrentJob get_Jobs"),
            (core.GetType("Mafi.Core.Vehicles.Jobs.CargoDeliveryJob",true)!,"GetAnimatingCargo GetAnimatingCargoBreakdown"),
            (core.GetType("Mafi.Core.Environment.WeatherManager",true)!,"get_SimSunIntensity"),
            (flat,"numProductsToRender")})
            foreach(string method in names.Split(' ')) if(!Free(type,method)) return;
        var ground=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(body,"SimUpdateEnd"));
        if(ground==null || ground.Transpilers.Count!=1 ||
           ground.Transpilers[0].PatchMethod.DeclaringType!=typeof(FrameCoalescing) ||
           ground.Prefixes.Count+ground.Postfixes.Count+ground.Finalizers.Count!=0) return;
        copyFlat=Bind(flat);
        copyLoose=Bind(loose);
        copyTank=Bind(liquid);
        h.Patch(AccessTools.DeclaredMethod(truck,"SimUpdateEnd"),
            transpiler:new HarmonyMethod(typeof(CartSnapshot),nameof(Keep)));
        available=1;
    }
}
