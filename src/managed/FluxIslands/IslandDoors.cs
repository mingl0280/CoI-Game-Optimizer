using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Ports.Io;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Inlet=Mafi.Core.Factory.Machines.Machine.MachineInputBuffer;

namespace CoISimProfiler;

internal static partial class Flux
{
    internal static partial class Islands
    {
        internal const int Doors=32,LiftDoors=64;

        // The only reusable fact is inequality of two immutable prototype
        // identities. Neither an inventory answer nor a slot number survives
        // the call. Even a direct buffer replacement is seen at the cursor.
        internal struct Prefix
        {
            internal ProductProto? First,Second;
        }
        private static long queries,reused,denied,checks,retries;
        private static void ResetDoors()=>queries=reused=denied=checks=retries=0;
        private static string DoorReport()=>
            $"isl_inlet={queries} isl_prefix={reused} isl_refused={denied} isl_lift={checks} isl_retry={retries}";
        private static void InstallDoors(Harmony h)
        {
            h.Patch(Clean(AccessTools.DeclaredMethod(typeof(Islands),nameof(Full))),
                transpiler:new HarmonyMethod(typeof(Islands),nameof(DoorFields)));
        }
        private static IEnumerable<CodeInstruction> DoorFields(IEnumerable<CodeInstruction> instructions)
        {
            FieldInfo? field=null;
            int n=0;
            foreach(var op in instructions)
            {
                if(op.opcode==OpCodes.Ldsfld && op.operand is FieldInfo f && f.DeclaringType==typeof(Flux) &&
                   (f.Name==nameof(Inlets) || f.Name==nameof(RegisteredInlet)))
                {
                    Require(field==null,"nested machine gate binding");
                    field=f;
                    op.opcode=OpCodes.Nop; op.operand=null;
                }
                else if(op.opcode==OpCodes.Callvirt && op.operand is MethodInfo m && m.Name=="Invoke" && m.ReturnType.IsByRef)
                {
                    Require(field!=null && m.DeclaringType==field.FieldType,"machine gate mapping");
                    var actual=field!.Name==nameof(Inlets)?AccessTools.Field(typeof(Machine),"m_inputBuffers"):
                        AccessTools.Field(typeof(Inlet),"m_isRegisteredToLogistics");
                    Require(!actual.IsStatic && m.ReturnType==actual.FieldType.MakeByRefType(),"machine gate ABI");
                    op.opcode=OpCodes.Ldflda; op.operand=actual;
                    field=null;
                    ++n;
                }
                yield return op;
            }
            Require(field==null && n==2,"machine gate references");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool Full(Machine m,ProductProto product,ref Prefix seen)
        {
            ++queries;
            if(m.IsDestroyed || !m.IsEnabled) return false;
            ref var list=ref Inlets(m);
            var rows=list.GetBackingArray();
            int n=list.Count;
            if(n<=0 || rows==null || (uint)n>(uint)rows.Length) return false;
            for(int k=0;k<n;++k)
            {
                var buffer=rows[k];
                if(buffer==null) return false;
                var actual=buffer.Product;
                if(ReferenceEquals(actual,product))
                {
                    if(buffer.IsDestroyed || RegisteredInlet(buffer)) return false;
                    int min=buffer.MinCapacity.Value;
                    if(min!=0 && (min<0 || buffer.Capacity.Value<0 || buffer.Quantity.Value<buffer.Capacity.Value))
                        return false;
                    ++denied;
                    return true;
                }
                if(actual is null) return false;
                if((k==0 && ReferenceEquals(seen.First,actual)) || (k==1 && ReferenceEquals(seen.Second,actual)))
                {
                    ++reused;
                    continue;
                }
                // A duplicate ID follows stock to preserve the warning and
                // first-match lookup even when the references differ.
                if(((Proto)actual).Id.Equals(((Proto)product).Id)) return false;
                if(k==0) seen.First=actual;
                else if(k==1) seen.Second=actual;
            }
            return false;
        }

        internal static bool Blocks(MixedPile batch,IoPortData port)
        {
            if(!(port.ConnectedTo.ValueOrNull is Machine m) || m.GetType()!=typeof(Machine) ||
               batch.HasMembers || !batch.Quantity.IsPositive || !port.IsConnected) return false;
            ++checks;
            var product=batch.Product;
            if(product is null || product is MixedMemberProductProto || product.IsPhantom || product.IsRadioactive ||
               product.MixedMember.HasValue || product.MixedCategory.HasValue ||
               !ReferenceEquals(product.PlaceholderOrSelf,product) || !product.Type.Matches(port.AllowedProductType))
                return false;
            Prefix empty=default;
            if(!Full(m,product,ref empty)) return false;
            ++retries;
            return true;
        }
    }
}
