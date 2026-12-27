using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.PathFinding;
using Mafi.Core.Vehicles.Trucks;

// Reuse committed numeric state in the worker arrays. A slot is recycled
// only after publication and consumption. The engine never assumes that
// ground, goals, obstacles, job decisions, path validity or tuning stayed
// unchanged. The normal validation and fallback still run at the live slot.
internal sealed partial class FleetBridge
{
    private struct Consumed
    {
        internal int Epoch,Source,Id;
    }
    private Consumed[]? ledger;
    private int saved,reuse,shift,cold;
    internal static string LedgerReport()
    {
        var b=timeline;
        return b?.ledger==null?"ledger_save=0":$"ledger_save={b.saved} ledger_reuse={b.reuse} ledger_move={b.shift} ledger_cold={b.cold}";
    }
    internal static void InstallLedger(Harmony h)
    {
        var b=timeline??throw new InvalidOperationException("Install Timeline before Ledger");
        if(b.runner!=0 || b.ledger!=null || b.readPhase!=null || (b.stride!=null && (b.stride.Mode&StRows)!=0))
            throw new InvalidOperationException("Ledger needs ordered gather without packed or strip rows");
        b.ledger=new Consumed[b.trucks.Length];
        void Patch(string method,string plan)=>h.Patch(AccessTools.DeclaredMethod(typeof(FleetBridge),method),
            transpiler:new HarmonyMethod(typeof(FleetBridge),plan){priority=Priority.Last});
        Patch(nameof(Gather),nameof(ReuseRows));
        Patch(nameof(Commit),nameof(SealRows));
    }
    private static IEnumerable<CodeInstruction> SealRows(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int i=c.FindLastIndex(x=>x.opcode==OpCodes.Ret);
        if(i<1 || c[i-1].opcode!=OpCodes.Ldc_I4_1 || c[i].labels.Count!=0)
            throw new NotSupportedException("Ledger commit site");
        c.InsertRange(i-1,new[]{new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c[i-1]),
            new CodeInstruction(OpCodes.Ldarg_1),new CodeInstruction(OpCodes.Ldarg_2),
            CodeInstruction.Call(typeof(FleetBridge),nameof(Seal))});
        return c;
    }
    private static IEnumerable<CodeInstruction> ReuseRows(IEnumerable<CodeInstruction> instructions)
    {
        var c=instructions.ToList();
        int i=c.FindIndex(op=>op.opcode==OpCodes.Stelem_I4);
        int spawned=c.FindIndex(op=>op.operand is MethodInfo m && m.Name=="get_IsSpawned");
        if(i<4 || c[i-1].opcode!=OpCodes.Ldc_I4_M1 || c[i-2].opcode!=OpCodes.Ldloc_1 ||
            c[1].opcode!=OpCodes.Stloc_0 || spawned<=i ||
            (c[spawned+1].opcode!=OpCodes.Brfalse && c[spawned+1].opcode!=OpCodes.Brfalse_S))
            throw new NotSupportedException("Ledger gather layout");
        c.InsertRange(i+1,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldloc_1),
            CodeInstruction.LoadLocal(0,true),CodeInstruction.Call(typeof(FleetBridge),nameof(Reuse)),
            new CodeInstruction(OpCodes.Brtrue,c[spawned+1].operand)});
        return c;
    }
    private void Seal(Truck truck,int slot)
    {
        int rank=used-1;
        if(rank<0 || !ReferenceEquals(truck,observed![rank]))return;
        var part=Segment(truck);
        if(!part.HasValue)return;
        var path=part.Value.PathRawReversed;
        ref var packet=ref kernel.Inputs[slot];
        ref var action=ref kernel.Outputs[slot];
        // The controller committed this pose. Read its final heading after
        // the old-tile callback and refresh only the path operands needed
        // for the following numeric solve. Keep model and tuning in place.
        packet.Start=truck.Position2f;
        packet.Heading=truck.Direction;
        packet.Speed=Motor(truck).Speed;
        packet.Wheel=action.Wheel;
        packet.Goal=action.Goal;
        packet.Terminal=action.Terminal;
        packet.Limit=action.Limit;
        packet.Remaining=path.Count;
        if(packet.Remaining>0)packet.RawNext=path.Last;
        ledger![rank]=new Consumed{Epoch=Frames+2,Source=slot,Id=truck.Id.Value};
        ++saved;
    }
    private bool Reuse(int rank,ref int countNow)
    {
        ref var row=ref ledger![rank];
        int source=row.Source;
        if(row.Epoch!=Frames+1 || source<countNow)
        {
            ++cold;return false;
        }
        // Only locations [0,countNow) have been overwritten. Source is
        // untouched even if vehicles were inserted, removed or reordered.
        if(source!=countNow)
        {
            kernel.Inputs[countNow]=kernel.Inputs[source];
            kernel.Fleet[countNow]=kernel.Fleet[source];
            models[countNow]=models[source];
            ++shift;
        }
        index![row.Id&(index.Length-1)]=rank;
        slots[rank]=countNow++;
        ++reuse;
        return true;
    }
}
