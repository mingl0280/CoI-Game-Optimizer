using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using CoISimProfiler;
using Mafi;
using Mafi.Core.Products;
using Mafi.Core.Terrain;

// Fold the inactive and active surface paths into one ordered command
// stream, classified against the terrain as of the actual vehicle slot.
internal sealed unsafe partial class FleetBridge
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RidgeAbi(int cell,int command);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RidgeBuild(TileMaterialLayers* origin,int width,int radius,TerrainMaterialSlimId* map,
        Percent* rate,int size,int depth,ThicknessTilesF* ring,Furrow* dst,int all);
    private sealed class Ridge
    {
        internal readonly RidgeBuild Compile;
        internal int Mode,Calls,Quiet,Nop,Changes,Patch,Stock,Stale,Checks,Diff;
        internal Ridge(Func<string,IntPtr> resolve)
        {
            var check=(RidgeAbi)Marshal.GetDelegateForFunctionPointer(resolve("fm_ridge_check"),typeof(RidgeAbi));
            Furrow f=default;TileMaterialLayers a=default;
            if(check(sizeof(TileMaterialLayers),sizeof(Furrow))!=64003 ||
               sizeof(Furrow)!=28 || (byte*)&f.First!=(byte*)&f || (byte*)&f.Second-(byte*)&f!=4 ||
               (byte*)&f.NextTop-(byte*)&f!=8||(byte*)&f.NextBelow-(byte*)&f!=12||
               (byte*)&f.Count-(byte*)&f!=16||(byte*)&f.Offset-(byte*)&f!=20||
               (byte*)&f.Code-(byte*)&f!=24||(byte*)&f.Radius-(byte*)&f!=25||
               (byte*)&f.Dx-(byte*)&f!=26||(byte*)&f.Dy-(byte*)&f!=27||
               (byte*)&a.Second-(byte*)&a!=8||(byte*)&a.Third-(byte*)&a!=12||(byte*)&a.Fourth-(byte*)&a!=16||
               sizeof(ThicknessTilesF)!=4||sizeof(TerrainMaterialSlimId)!=1||sizeof(Percent)!=4||100.Percent().RawValue!=100000||
               (int)Furrow.Operation.Stock!=0||(int)Furrow.Operation.Inert!=1||(int)Furrow.Operation.GrowTop!=2||
               (int)Furrow.Operation.GrowSecond!=3||(int)Furrow.Operation.Insert!=4||(int)Furrow.Operation.DryBelow!=5)
                throw new NotSupportedException("Ridge layout");
            Compile=(RidgeBuild)Marshal.GetDelegateForFunctionPointer(resolve("fm_ridge"),typeof(RidgeBuild));
        }
        internal bool Apply(Duplex owner,TerrainManager terrain,Tile2iAndIndex tile,TileMaterialLayers[] cells,
            Percent[] rates,TerrainMaterialSlimId[] ids,ThicknessTilesF[] d)
        {
            if(owner.Mode!=0||owner.Mismatch!=0||Diff!=0||d==null||d.Length<2||d.Length>3||cells==null||
                rates==null||ids==null||ids.Length==0||rates.Length<ids.Length)return false;
            int width=terrain.TerrainWidth,r=d.Length-1,root=tile.IndexRaw;
            if(width<=2*r||width>65535||tile.X<r||tile.X+r>=width||tile.Y<r||tile.Y+r>65535||
                root!=unchecked(tile.Y*width+tile.X)||root<r*(width+1)||root>cells.Length-1-r*(width+1))return false;
            for(int i=0;i<d.Length;i++)if((uint)(d[i].Value.RawValue-1)>=99999)return false;
            int length=(r*2+1)*(r*2+1);
            int n;
            ++Calls;
            bool verify=Mode==1||(Calls&63)==0;
            Furrow* commands=stackalloc Furrow[25];
            fixed(TileMaterialLayers* origin=&cells[root])
            fixed(Percent* rate=rates)
            fixed(ThicknessTilesF* amounts=d)
            fixed(TerrainMaterialSlimId* types=ids)
                n=Compile(origin,width,r,types,rate,ids.Length,TerrainManager.MAX_DISRUPTION_DEPTH.Value.RawValue,amounts,commands,verify?1:0);
            if((uint)n>(uint)length||verify&&n!=length)throw new InvalidOperationException("Ridge command count");
            Nop+=length-n;
            if(n==0){++Quiet;return true;}
            // The only pre-existing terrain prefix allowed by Duplex reads
            // one enable flag. Consult it at the position of each change.
            // Original disruption owns all overflows and conversion edges.
            for(int i=0;i<n;i++)
            {
                ref var entry=ref commands[i];
                var target=new Tile2iAndIndex((ushort)(tile.X+entry.Dx),(ushort)(tile.Y+entry.Dy),root+entry.Offset);
                ref var cell=ref cells[target.IndexRaw];
                var action=entry.Code;
                if(action!=Furrow.Operation.Stock&&!entry.Valid(ref cell)){++Stale;action=Furrow.Operation.Stock;}
                if(action==Furrow.Operation.Stock||Diff!=0)
                {
                    ++Stock;terrain.Disrupt(target,d[entry.Radius]);continue;
                }
                bool dry=action==Furrow.Operation.Inert||action==Furrow.Operation.DryBelow;
                if(dry)++Nop;
                else if(owner.Allowed!=null&&!owner.Allowed()){++Patch;continue;}
                else ++Changes;
                if(verify)
                {
                    ++Checks;
                    var expected=cell;
                    if(!dry)entry.Apply(ref expected);
                    terrain.Disrupt(target,d[entry.Radius]);
                    if(!Duplex.LayerEqual(ref cell,ref expected))++Diff;
                }
                else if(!dry)
                {
                    entry.Apply(ref cell);
                    owner.Mark(terrain,target);
                }
            }
            return true;
        }
    }
    private Ridge? ridge;
    internal static void InstallRidge(Harmony h,Func<string,IntPtr> resolve)
    {
        var b=timeline??throw new InvalidOperationException("Install fleet first");
        if(b.runner!=0||b.ridge!=null||b.duplex==null||motorPins?.Mark==null||
            !FleetPatchGuard.PermitsDisrupt(RouteMethod(typeof(TerrainManager),"Disrupt")))
            throw new NotSupportedException("Ridge requires Duplex and Motor tracks");
        var permit=Harmony.GetPatchInfo(RouteMethod(typeof(TerrainManager),"Disrupt"))?.Prefixes.SingleOrDefault()?.PatchMethod;
        if(permit!=b.duplex.Allowed?.Method)throw new NotSupportedException("Changed terrain switch");
        var methods=AccessTools.GetDeclaredMethods(typeof(Percent)).Where(x=>x.Name=="Apply").ToArray();
        if(methods.Length<3||methods.Any(x=>Harmony.GetPatchInfo(x)?.Owners.Count>0))
            throw new NotSupportedException("Changed percent scaling");
        CheckHold(typeof(ThicknessTilesF),"ScaledBy");
        b.ridge=new Ridge(resolve);
        h.Patch(RouteMethod(typeof(WaveMotion),"Stamp"),
            prefix:new HarmonyMethod(RouteB,nameof(RidgeStamp)){priority=Priority.First+100});
    }
    private static bool RidgeStamp(TerrainManager terrain,Tile2iAndIndex tile,TileMaterialLayers[] cells,
        Percent[] amount,TerrainMaterialSlimId[] map,ThicknessTilesF[] d,ref bool __result)
    {
        var b=active;var a=b?.ridge;
        if(a==null||a.Mode==0||motorPins?.Mode!=4||motorPins.Fails!=0||
           !a.Apply(b!.duplex!,terrain,tile,cells,amount,map,d))return true;
        __result=true;return false;
    }
    internal static void SelectRidge(int mode)
    {
        var b=timeline;var d=b?.ridge;
        if(b==null||d==null||Volatile.Read(ref b.runner)!=0||(uint)mode>2)
            throw new InvalidOperationException("Select Ridge between passes");
        d.Mode=mode;d.Calls=d.Quiet=d.Nop=d.Changes=d.Patch=d.Stock=d.Stale=d.Checks=0;
    }
    internal static string RidgeReport()
    {
        var r=timeline?.ridge;
        return r==null?"ridge_mode=0":$"ridge_mode={r.Mode} ridge_n={r.Calls} ridge_quiet={r.Quiet} ridge_nop={r.Nop} ridge_apply={r.Changes} "+
            $"ridge_patch={r.Patch} ridge_stock={r.Stock} ridge_old={r.Stale} ridge_check={r.Checks} ridge_diff={r.Diff}";
    }
}
