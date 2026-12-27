using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using HarmonyLib;
using Mafi.Core;
using Mafi.Core.Simulation;
using Mafi.Unity.Entities;
using Mafi.Unity.Particles;
using Anim=Mafi.Unity.Entities.EntitiesAnimationsUpdater;

namespace CoISimProfiler;

internal static partial class DeferredDisplay
{
    private static bool groupDisplay;
    private static bool useBasePanels;
    private static readonly Guid base640=new Guid("937064c5-cd18-4a6c-a614-ea9432417bbb");
    private static readonly Guid base633=new Guid("3c2d5627-33fb-4d34-9a6d-db916d94572a");
    private static readonly Guid core640=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b");
    private static readonly Guid core633=new Guid("0656a11c-33ee-4fd2-83d4-af90997a55fe");
    private static readonly Dictionary<Type,Panel> groups=new Dictionary<Type,Panel>();
    private static Panel? layout;
    private static Type composite=null!;
    private static readonly HashSet<Type> particles=new HashSet<Type>();
    private static AccessTools.FieldRef<object,Mafi.Collections.ImmutableCollections.ImmutableArray<IParticlesController>> children=null!;
    private delegate object[] ReadRows(object instance,out int count);

    private static ReadRows Read(Type owner,string name,string method="GetKeysBackingArray")
    {
        var f=AccessTools.Field(owner,name);
        var read=AccessTools.DeclaredMethod(f.FieldType,method);
        var dm=new DynamicMethod("CSL_DD_Objects",typeof(object[]),
            new[]{typeof(object),typeof(int).MakeByRefType()},owner,true);
        var il=dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,owner);
        il.Emit(OpCodes.Ldfld,f);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt,read);
        if(!read.ReturnType.IsArray)
        {
            var buffer=AccessTools.Field(read.ReturnType,"m_items");
            il.Emit(OpCodes.Ldfld,buffer);
            if(!typeof(object[]).IsAssignableFrom(buffer.FieldType)) throw new NotSupportedException(name);
        }
        else if(!typeof(object[]).IsAssignableFrom(read.ReturnType)) throw new NotSupportedException(name);
        il.Emit(OpCodes.Ret);
        return (ReadRows)dm.CreateDelegate(typeof(ReadRows));
    }

    private static bool Builtin(object value)=>value!=null && value.GetType().Assembly==typeof(SimLoopEvents).Assembly;
    // Optional after Select. Preserve a pending swap even if the
    // experiment changes conditions between simulation and sync.
    internal static void BasePanels(bool on)
    {
        if(useBasePanels==on) return;
        useBasePanels=on;
        foreach(var panel in groups.Values) panel.Reset(false);
    }
    internal static bool BaseEntity(object value)
    {
        if(!useBasePanels || value==null) return false;
        var t=value.GetType();
        var module=t.Module.ModuleVersionId;
        var core=typeof(SimLoopEvents).Module.ModuleVersionId;
        if(!((core==core640 && module==base640) || (core==core633 && module==base633))) return false;
        return t.FullName is "Mafi.Base.Prototypes.Trains.TrainStationFuel"
            or "Mafi.Base.Prototypes.Trains.TrainStationModule"
            or "Mafi.Base.Prototypes.Machines.OceanLiquidDump"
            or "Mafi.Base.Prototypes.Machines.OceanWaterPump"
            or "Mafi.Base.Prototypes.Machines.PowerGenerators.ElectricityGeneratorFromMechPower"
            or "Mafi.Base.Prototypes.Machines.PowerGenerators.ElectricityGeneratorFromProduct"
            or "Mafi.Base.Prototypes.Machines.PowerGenerators.FlyWheelEntity"
            or "Mafi.Base.Prototypes.Machines.PowerGenerators.MechPowerGeneratorFromProduct"
            or "Mafi.Base.Prototypes.Buildings.Statue";
    }
    private static bool SafeParticles(object controller)
    {
        if(controller==null) return false;
        Type type=controller.GetType();
        if(type!=composite) return particles.Contains(type);
        foreach(var child in children(controller))
            if(child==null || !particles.Contains(child.GetType())) return false;
        return true;
    }
    private static bool SafeAnimations(object row)
    {
        if(!(row is Anim.EntityAnimationsData data) || (!Builtin(data.Entity) && !BaseEntity(data.Entity))) return false;
        foreach(var item in data.Animations)
            if(!Builtin(item.AnimationState)) return false;
        return true;
    }
    private static bool SafeLayoutAnimation(object row)=>row is Anim.AnimationData a && Builtin(a.AnimationState);

    // A keyed list maintains the same entity order across both of its
    // snapshots. On held frames we touch neither array. Copying the active
    // array to the prep array would alias mutable animation and cargo data.
    private sealed class Panel
    {
        internal readonly string Name;
        internal volatile object? Pending;
        internal int Held,Rejected,Rechecks;
        internal string? Denied;
        internal readonly bool KeepSync;
        private readonly ReadRows keys;
        private readonly ReadRows? extra;
        private readonly Func<object,bool>? safe;
        private object? owner;
        private int version;
        private bool checkedList,valid;

        internal Panel(string name,ReadRows keys,ReadRows? extra=null,Func<object,bool>? safe=null,bool keepSync=false)
        {
            Name=name; this.keys=keys; this.extra=extra; this.safe=safe;
            KeepSync=keepSync;
        }
        internal void Reset(bool dropPending)
        {
            // The experiment can switch arms in the postfix of the game
            // step, before the main thread consumes that step's buffers.
            owner=null;
            if(dropPending) Pending=null;
            valid=checkedList=false;
            Denied=null;
        }
        private bool Allowed(object instance)
        {
            Denied=null;
            var list=keys(instance,out int count);
            for(int i=0;i<count;i++)
            {
                if(Builtin(list[i]) || ((Name=="anim" || Name=="particles") && BaseEntity(list[i]))) continue;
                Denied="key_"+(list[i]?.GetType().Name??"null");
                return false;
            }
            if(extra!=null)
            {
                var other=extra(instance,out int n);
                for(int i=0;i<n;i++) if(!safe!(other[i]))
                {
                    Denied="row_"+(other[i]?.GetType().Name??"null");
                    return false;
                }
            }
            return true;
        }
        internal bool Prepare(object instance)
        {
            if(!groupDisplay) { Pending=null; return true; }
            if(!ReferenceEquals(owner,instance) || generation!=version)
            {
                owner=instance; version=generation; checkedList=false;
                Pending=null;
                return true;
            }
            if(hold && groupDisplay && Volatile.Read(ref topology)==version)
            {
                if(!checkedList)
                {
                    ++Rechecks;
                    valid=Allowed(instance);
                    checkedList=true;
                }
                if(valid)
                {
                    ++Held;
                    if(!KeepSync) Pending=instance;
                    return false;
                }
                ++Rejected;
            }
            Pending=null;
            return true;
        }
    }

    private static void ClearPanels(bool dropPending)
    {
        groupDisplay=false;
        useBasePanels=false;
        foreach(var p in groups.Values) p.Reset(dropPending);
        layout?.Reset(dropPending);
    }
    private static void BeginPanels()
    {
        foreach(var p in groups.Values) p.Held=p.Rejected=p.Rechecks=0;
        if(layout!=null) layout.Held=layout.Rejected=layout.Rechecks=0;
    }
    private static string PanelReport()
    {
        var s=new StringBuilder(groupDisplay?" dd_visuals=1":" dd_visuals=0");
        s.Append(useBasePanels?" dd_base=1":" dd_base=0");
        int bad=0,checkedLists=0;
        void Add(Panel p)
        {
            s.Append(" dd_").Append(p.Name).Append('=').Append(p.Held);
            if(p.Denied!=null) s.Append(" dd_deny_").Append(p.Name).Append('=').Append(p.Denied);
            bad+=p.Rejected; checkedLists+=p.Rechecks;
        }
        foreach(var p in groups.Values) Add(p);
        if(layout!=null) Add(layout);
        return s.Append(" dd_reject=").Append(bad).Append(" dd_check=").Append(checkedLists).ToString();
    }

    private static bool PrepareGroup(IEntityMbUpdater updater)=>
        !groups.TryGetValue(updater.GetType(),out var panel) || panel.Prepare(updater);
    private static void SyncGroup(IEntityMbUpdater updater,GameTime time)
    {
        if(!groups.TryGetValue(updater.GetType(),out var panel) || !ReferenceEquals(panel.Pending,updater))
            updater.SyncUpdate(time);
    }
    private static bool PrepareLayout(object __instance)=>layout!.Prepare(__instance);
    private static bool SkipLayoutSwaps(object instance)=>ReferenceEquals(layout!.Pending,instance);

    private static IEnumerable<CodeInstruction> FilterGroups(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        var i=c.FindIndex(x=>x.operand is MethodInfo m &&
            ((m.DeclaringType==typeof(WorldView) && m.Name=="Group") ||
             (m.DeclaringType==typeof(IEntityMbUpdater) && m.Name=="SimEndUpdate")));
        if(i<0 || c[i+1].opcode!=OpCodes.Ldloca_S) throw new NotSupportedException("Updater loop");
        var yes=generator.DefineLabel();
        var next=generator.DefineLabel();
        c[i+1].labels.Add(next);
        var test=new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(c[i]);
        c[i].labels.Add(yes);
        c.InsertRange(i,new[]{ test,CodeInstruction.Call(typeof(DeferredDisplay),nameof(PrepareGroup)),
            new CodeInstruction(OpCodes.Brtrue,yes),new CodeInstruction(OpCodes.Pop),new CodeInstruction(OpCodes.Br,next)});
        return c;
    }
    private static IEnumerable<CodeInstruction> FilterSwaps(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        var i=c.FindIndex(x=>x.operand is MethodInfo m && m.DeclaringType==typeof(IEntityMbUpdater) && m.Name=="SyncUpdate");
        if(i!=44 || c.Count!=87) throw new NotSupportedException("Updater sync");
        c[i]=CodeInstruction.Call(typeof(DeferredDisplay),nameof(SyncGroup)).MoveLabelsFrom(c[i]);
        return c;
    }
    private static IEnumerable<CodeInstruction> LayoutSwaps(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var c=instructions.ToList();
        if(c.Count!=131 || c[17].opcode!=OpCodes.Ldarg_0 || (c[18].operand as FieldInfo)?.Name!="m_animationEntries" ||
            (c[21].operand as FieldInfo)?.Name!="m_emissionEntries" || (c[19].operand as MethodInfo)?.Name!="SwapPrepActive" ||
            (c[22].operand as MethodInfo)?.Name!="SwapPrepActive") throw new NotSupportedException("Layout swaps");
        var next=generator.DefineLabel();
        c[23].labels.Add(next);
        c.InsertRange(17,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[17]),
            CodeInstruction.Call(typeof(DeferredDisplay),nameof(SkipLayoutSwaps)),new CodeInstruction(OpCodes.Brtrue,next)});
        return c;
    }

    private static void InstallPanels(Harmony h)
    {
        groups.Clear(); particles.Clear();
        Type Unity(string name)=>typeof(Anim).Assembly.GetType("Mafi.Unity."+name,true)!;
        Type layoutType=Unity("Entities.Static.InstancedChunkBasedLayoutEntitiesRenderer");
        Type machines=Unity("Entities.Emissions.MachinesEmissionsUpdater");
        Type particleType=typeof(EntitiesParticlesUpdater);
        Type emit=typeof(EntitiesEmissionsUpdater);
        composite=Unity("Particles.CompositeParticlesController");
        children=AccessTools.FieldRefAccess<Mafi.Collections.ImmutableCollections.ImmutableArray<IParticlesController>>(composite,"m_controllers");
        foreach(string name in new[]{"Particles.MachineParticlesController","Particles.StackerParticlesController",
            "Particles.TrainStationModuleParticlesController","Particles.LooseStorageParticlesController","Entities.SimpleParticlesController"})
            particles.Add(Unity(name));
        groups.Add(typeof(Anim),new Panel("anim",Read(typeof(Anim),"m_animations"),
            Read(typeof(Anim),"m_animations","GetValuesBackingArray"),SafeAnimations));
        groups.Add(particleType,new Panel("particles",Read(particleType,"m_controllers"),
            Read(particleType,"m_controllers","GetBackingArray"),SafeParticles));
        groups.Add(emit,new Panel("emissions",Read(emit,"m_controllers")));
        // Intensity envelopes integrate each sync, even on held frames.
        groups.Add(machines,new Panel("machines",Read(machines,"m_controllers"),keepSync:true));
        foreach(string name in new[]{"Fluid","Loose","Unit"})
        {
            var type=Unity("Entities.Updaters."+name+"StoragesUpdater");
            groups.Add(type,new Panel(name.ToLowerInvariant(),Read(type,"m_storages")));
        }
        layout=new Panel("layout",Read(layoutType,"m_emissionEntries"),Read(layoutType,"m_animationEntries"),SafeLayoutAnimation);
        foreach(var type in groups.Keys.Concat(new[]{layoutType}))
        {
            var m=AccessTools.Method(type,type==layoutType?"simEndUpdate":"SimEndUpdate");
            if(m==null || Harmony.GetPatchInfo(m)?.Owners.Count>0 ||
               Harmony.GetPatchInfo(AccessTools.Method(type,"SyncUpdate"))?.Owners.Count>0)
                throw new NotSupportedException("Changed visual updater "+type.Name);
        }
        var self=typeof(DeferredDisplay);
        h.Patch(AccessTools.DeclaredMethod(E,"updateSimEnd"),
            transpiler:new HarmonyMethod(self,nameof(FilterGroups)){priority=Priority.Last});
        h.Patch(AccessTools.DeclaredMethod(E,"SyncUpdate"),transpiler:new HarmonyMethod(self,nameof(FilterSwaps)));
        h.Patch(AccessTools.DeclaredMethod(layoutType,"simEndUpdate"),prefix:new HarmonyMethod(self,nameof(PrepareLayout)));
        h.Patch(AccessTools.DeclaredMethod(layoutType,"SyncUpdate"),transpiler:new HarmonyMethod(self,nameof(LayoutSwaps)));
        foreach(string name in new[]{"AddEntityOnSync","RemoveEntityOnSync"})
            h.Patch(AccessTools.DeclaredMethod(layoutType,name),prefix:new HarmonyMethod(self,nameof(Changed)));
    }
}
