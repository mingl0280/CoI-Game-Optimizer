using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Mafi.Core.Entities;
using Row=Mafi.Core.Buildings.Shipyard.Shipyard;
using Rows=Mafi.Collections.LystMutableDuringIter<Mafi.Core.Entities.IEntity>;

namespace CoISimProfiler;

// Cheat++ materializes this exact list before both callbacks. Preserve the
// entire list, the original order, reentrant enumeration and every action
// after ToList. Generic lazy requests and other consumers remain untouched.
internal static class YardPage
{
    private static readonly AccessTools.FieldRef<EntitiesManager,Rows> linear=
        AccessTools.FieldRefAccess<EntitiesManager,Rows>("m_entitiesLinear");
    private static readonly AccessTools.FieldRef<Rows,IEntity[]> data=
        AccessTools.FieldRefAccess<Rows,IEntity[]>("m_items");
    private static int available,enabled,thread,reads,applies,scanned,found,stock;

    internal static void Begin()
    {
        thread=Environment.CurrentManagedThreadId;
        reads=applies=scanned=found=stock=0;
    }
    internal static void Select(bool value){enabled=value?available:0;Begin();}
    internal static void Reset(){available=enabled=thread=reads=applies=scanned=found=stock=0;}
    internal static string Report()=>
        $"yard_cap={available} yard_mode={enabled} yard_read={reads} yard_apply={applies} yard_scan={scanned} yard_rows={found} yard_stock={stock}";

    internal static List<Row> Query(IEntitiesManager source,bool apply)
    {
        if(enabled!=0 && Environment.CurrentManagedThreadId==thread && source is EntitiesManager world &&
           source.GetType()==typeof(EntitiesManager))
        {
            var rows=linear(world);
            if(rows!=null && rows.GetType()==typeof(Rows))
            {
                int n=rows.Count;
                var a=data(rows);
                if(a!=null && (uint)n<=(uint)a.Length)
                {
                    if(apply) ++applies; else ++reads;
                    var snapshot=new List<Row>();
                    // Keep the original nested-enumerator enter/exit, even
                    // though MoveNext and Current reduce to array indexing.
                    using(rows.GetEnumerator())
                        for(int i=0;i<n;++i)
                            if(a[i] is Row yard)snapshot.Add(yard);
                    scanned+=n;
                    found+=snapshot.Count;
                    return snapshot;
                }
            }
            ++stock;
        }
        return source.GetAllEntitiesOfType<Row>().ToList();
    }

    private static bool Match(List<CodeInstruction> c,int index)=>
        c[index].opcode==OpCodes.Callvirt && c[index].operand is MethodInfo m &&
        m.DeclaringType==typeof(IEntitiesManager) && m.Name=="GetAllEntitiesOfType" &&
        m.GetParameters().Length==0 && m.ReturnType==typeof(IEnumerable<Row>) &&
        index+1<c.Count && c[index+1].opcode==OpCodes.Call && c[index+1].operand is MethodInfo collect &&
        collect.DeclaringType==typeof(Enumerable) && collect.Name=="ToList" && collect.ReturnType==typeof(List<Row>) &&
        c[index+1].labels.Count==0;

    private static IEnumerable<CodeInstruction> Merge(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        var c=instructions.ToList();
        if(c.Count<5 || !Match(c,2))throw new NotSupportedException("Unrecognized shipyard list request");
        bool write=__originalMethod.MetadataToken==0x06000112;
        c[2]=new CodeInstruction(write?OpCodes.Ldc_I4_1:OpCodes.Ldc_I4_0).MoveLabelsFrom(c[2]).MoveBlocksFrom(c[2]);
        c[3]=CodeInstruction.Call(typeof(YardPage),nameof(Query)).MoveBlocksFrom(c[3]);
        return c;
    }
    internal static void Install(Harmony h)
    {
        Reset();
        if(!ModCompatibility.Active("cheat-plus-plus"))return;
        if(typeof(EntitiesManager).Module.ModuleVersionId!=new Guid("f6c8371a-ec2b-4427-952d-fc892eae1e3b") ||
           typeof(Rows).Module.ModuleVersionId!=new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b")) return;
        var modules=AppDomain.CurrentDomain.GetAssemblies().Where(a=>!a.IsDynamic && a.GetName().Name=="Cheat++").ToArray();
        if(modules.Length!=1 || modules[0].ManifestModule.ModuleVersionId!=new Guid("61cc063a-05ea-4fc1-800a-fa915aaa0f42"))return;
        bool Clean(MethodBase m)=>(Harmony.GetPatchInfo(m)?.Owners.Count??0)==0;
        var source=(MethodInfo)typeof(EntitiesManager).Module.ResolveMethod(0x06008ede)!;
        if(source.Name!="GetAllEntitiesOfType" || !Clean(source.MakeGenericMethod(typeof(Row))) ||
           !Clean(AccessTools.DeclaredMethod(typeof(Rows),"GetEnumerator")) ||
           !Clean(AccessTools.PropertyGetter(typeof(Rows),"Count")))return;
        var targets=new List<MethodBase>();
        foreach(var (id,name,bytes) in new[]{(0x06000112,"ApplyShipyardCapacity",217),
                                           (0x06000153,"<GetShipyardCapacity>b__286_0",172)})
        {
            var target=modules[0].ManifestModule.ResolveMethod(id)!;
            if(target.DeclaringType?.FullName!="CheatPP.CheatPPManager" || target.Name!=name ||
               target.GetMethodBody()?.GetILAsByteArray()?.Length!=bytes || !Clean(target))return;
            var body=PatchProcessor.GetOriginalInstructions(target);
            if(body.Count<5 || !Match(body,2))return;
            targets.Add(target);
        }
        foreach(var target in targets)
            h.Patch(target,transpiler:new HarmonyMethod(typeof(YardPage),nameof(Merge)));
        available=1;
    }
}
