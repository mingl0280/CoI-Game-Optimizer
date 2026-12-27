using System;

namespace CoISimProfiler;

// Private API compatibility for the ATD assemblies inspected on b640.
// Patch sites still validate the actual signature, IL and other Harmony owners.
internal static class AtdBuild
{
    private static readonly Guid V156=new Guid("032f0ec2-74dd-4bb6-a4c3-44436c01c4a6");
    private static readonly Guid V157=new Guid("183a95ce-bb97-4ecc-9694-16fe21e87227");
    private static readonly Guid V158=new Guid("6ee6ce95-9c50-44d3-a022-b0acd756b03c");
    internal static bool Known(Guid id)=>id==V156 || id==V157 || id==V158;
    internal static int TowerToken(Guid id)=>id==V158 ? 0x060001f8 :
        id==V156 || id==V157 ? 0x060001f0 : throw new NotSupportedException("Unknown ATD tower");
    internal static int InputToken(Guid id)=>id==V158 ? 0x0600062d :
        id==V156 || id==V157 ? 0x06000625 : throw new NotSupportedException("Unknown ATD input");
    internal static int SorterToken(Guid id)=>id==V158 ? 0x0600141a : id==V157 ? 0x0600140f :
        id==V156 ? 0x0600140d : throw new NotSupportedException("Unknown ATD sorter");
}
