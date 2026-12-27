using System;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
using Mafi.Core.Terrain;

// Only the audited, side-effect-free global enable switch can coexist with
// skipping material fixed points. Every non-fixed point still calls the
// patched Disrupt in place. Never accept an owner name or version alone.
internal static class FleetPatchGuard
{
    private static bool Binding(Guid id,out int method,out int flag,out string hash)
    {
        if(id==new Guid("371d9d15-976c-4794-8822-5fc95eadadac"))
        {
            method=0x06000172; flag=0x040000b9;
            hash="fb4b581d94a69320819a0976b3243e1c4e36ea4bc936dd65b55c85cd4247448c";
            return true;
        }
        method=0x0600016f; flag=0x040000b8;
        hash="b660e8f1addc2d20ddd86bcd057f6ba4be0ab9a9c27cfb81db54c729148e4e75";
        return id==new Guid("61cc063a-05ea-4fc1-800a-fa915aaa0f42");
    }
    private static bool SameBody(byte[]? body,string hash)
    {
        if(body==null || body.Length!=11)return false;
        using var sha=SHA256.Create();
        return string.Equals(BitConverter.ToString(sha.ComputeHash(body)).Replace("-",""),hash,
            StringComparison.OrdinalIgnoreCase);
    }
    internal static bool PermitsDisrupt(MethodInfo method)
    {
        if(method.DeclaringType!=typeof(TerrainManager) || method.Name!="Disrupt")return false;
        return OnlyFillSwitch(method);
    }
    // A top layer that maps to itself is unchanged with either result
    // of this read-only switch. Non-fixed points always reenter the game.
    internal static bool PermitsFixedTop(MethodInfo method)=>
        method.DeclaringType==typeof(TerrainManager) && method.Name=="DisruptTopLayer" && OnlyFillSwitch(method);
    private static bool OnlyFillSwitch(MethodInfo method)
    {
        var patches=Harmony.GetPatchInfo(method);
        if(patches==null || patches.Owners.Count==0)return true;
        if(patches.Prefixes.Count!=1 || patches.Postfixes.Count!=0 ||
           patches.InnerPrefixes.Count!=0 || patches.InnerPostfixes.Count!=0 ||
           patches.Transpilers.Count!=0 || patches.Finalizers.Count!=0)return false;
        if(!CoISimProfiler.ModCompatibility.Active("cheat-plus-plus"))return false;
        var prefix=patches.Prefixes[0].PatchMethod;
        if(prefix==null || !Binding(prefix.Module.ModuleVersionId,out int token,out int fieldToken,out string hash) ||
           prefix.Name!="DisruptExactlyPrefix" ||
           prefix.DeclaringType?.FullName!="CheatPP.CheatPPPatches" || prefix.MetadataToken!=token ||
           !prefix.IsStatic || prefix.ReturnType!=typeof(bool) || prefix.GetParameters().Length!=0 ||
           Harmony.GetPatchInfo(prefix)?.Owners.Count>0 || !SameBody(prefix.GetMethodBody()?.GetILAsByteArray(),hash))
            return false;
        var field=prefix.Module.ResolveField(fieldToken);
        return field?.DeclaringType?.FullName=="CheatPP.CheatPPManager" && field.Name=="SandboxFillActive" &&
               field.IsStatic && field.FieldType==typeof(bool);
    }

}
