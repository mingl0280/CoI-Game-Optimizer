using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CoISimProfiler;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding;
using Mafi.Core.PathFinding.Goals;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Core.Vehicles.Jobs;
using Mafi.Core.Vehicles.Trucks;
using Mafi.Numerics;
using Mask=Mafi.Numerics.UInt128;
using Grid=Mafi.Core.PathFinding.ClearancePathabilityProvider;
using Chunk=Mafi.Core.PathFinding.ClearancePathabilityProvider.DataChunk;
using Dock=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Entities.Dynamic.Vehicle>;
using Line=Mafi.Core.Vehicles.Jobs.VehicleQueueJob<Mafi.Core.Vehicles.Trucks.Truck>;

internal sealed unsafe partial class FleetBridge
{
    [StructLayout(LayoutKind.Sequential)] private struct PinNode { internal IntPtr Id,Fields; }
    [StructLayout(LayoutKind.Sequential)] private struct PinCard { internal IntPtr Truck,Motor,Wheel,Model; }
    [StructLayout(LayoutKind.Sequential)] private struct PinGrid
    {
        internal IntPtr* Data;
        internal Mask* Rows;
        internal PinNode* Pins;
        internal sbyte* Lines;
        internal IntPtr World;
        internal int Size,Width;
        internal Tile2i Min,Max;
        internal fixed int Offsets[48];
    }
    [StructLayout(LayoutKind.Sequential)] private struct MotorTrial
    {
        internal PinCard Car;
        internal CurrentFleet.Tune* Tune;
        internal CurrentFleet.Packet* Packet;
        internal Finish* Rows;
        internal Tile2i Start,A,B,C,Before,Probe;
        internal Mask Foot;
        internal ulong Single;
        internal int Targets,Check,Tolerance,Apply,Need;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MotorAbi(int map,int car,int pin,int trial,int tune,int packet,int row,int tile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MotorStep(PinGrid* g,MotorTrial* q);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MotorMark(TileMaterialLayers* layer,int width,int r,TerrainMaterialSlimId* map,Percent* rate,int count,int depth);

    // Pin only stable roots. A native call does not follow managed refs.
    // Slots attached to removed objects remain valid until the end of this
    // window. Once the budget is full new references follow managed code.
    private sealed class MotorPins:IDisposable
    {
        internal int Mode,Valid,Attempts,Applied,Pop,Check,Miss,Binds,Stale,Refusal,Fails;
        internal int Stamps,Dry,Verified;
        internal readonly MotorStep Step;
        internal readonly MotorMark? Mark;
        internal readonly GCHandle[] Handles=new GCHandle[131072];
        internal readonly struct View
        {
            internal readonly Truck Vehicle;
            internal readonly SmoothDriver Motor,Wheel;
            internal readonly DrivingData Model;
            internal readonly PinCard Card;
            internal View(Truck vehicle,SmoothDriver motor,SmoothDriver wheel,DrivingData model,PinCard card)
            {Vehicle=vehicle;Motor=motor;Wheel=wheel;Model=model;Card=card;}
        }
        internal readonly View[] Slots;
        private readonly PinGrid[] holder=new PinGrid[1];
        internal PinGrid* Board;
        internal Grid? World;
        private Option<Chunk>[]? chunks;
        private Mask[]? masks;
        internal bool IsCurrent(Grid grid)=>ReferenceEquals(World,grid) &&
            ReferenceEquals(chunks,Data(grid)) && ReferenceEquals(masks,GridRows(grid));
        private int layouts;
        private static readonly AccessTools.FieldRef<Grid,Mask[]> GridRows=Field<Grid,Mask[]>("m_chunkPfData");
        private delegate void Project<T>(T source,IntPtr* output);
        private static Project<T> Compile<T>(params string[] keys)
        {
            var dm=new DynamicMethod("FleetMotor_"+typeof(T).Name,typeof(void),new[]{typeof(T),typeof(IntPtr*)},RouteB,true);
            var il=dm.GetILGenerator();
            for(int i=0;i<keys.Length;i++)
            {
                var pieces=keys[i].Split(':');
                var f=RouteField(typeof(T),pieces[1]);
                if(f.IsStatic || f.FieldType.Name!=pieces[0])throw new NotSupportedException("Unexpected "+f);
                il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldc_I4,i*IntPtr.Size);il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldflda,f);il.Emit(OpCodes.Conv_I);il.Emit(OpCodes.Stind_I);
            }
            il.Emit(OpCodes.Ret);
            return (Project<T>)dm.CreateDelegate(typeof(Project<T>));
        }
        private static readonly Project<Chunk> Node=Compile<Chunk>("UInt64:m_pathabilityDirty","UInt64:m_steepnessDirty",
            "UInt64:m_heightClearanceDirty","Boolean:m_simOwesRecomputeCharge","Boolean:m_isAdoptedBySim",
            "Boolean:<AllNeighborsEnsured>k__BackingField","Boolean:m_simEnsuredAllNeighbors","Chunk8Index:ChunkIndex",
            "Option`1:PlusXNeighbor","Option`1:PlusYNeighbor","Option`1:PlusXyNeighbor",
            "ClearancePathabilityProvider:Parent","Tile2iAndIndex:OriginTileAndIndex");
        private static readonly Project<Truck> TruckFields=Compile<Truck>("Tile2f:m_groundPosition","Tile2f:DrivingTarget",
            "AngleDegrees1f:<Direction>k__BackingField","RelTile1f:m_speedLimitPerTick","Boolean:<TargetIsTerminal>k__BackingField",
            "Fix64:<LifetimeDistanceTraveled>k__BackingField","Boolean:m_isHeightComputed",
            "Tile2i:<LastValidPosition>k__BackingField","Tile2i:<PreLastValidPosition>k__BackingField");
        private static readonly Project<SmoothDriver> Drive=Compile<SmoothDriver>("Fix32:<Speed>k__BackingField",
            "Fix32:m_maxForwardsSpeed","Fix32:m_maxBackwardsSpeed","Fix32:m_maxBraking","Fix32:m_maxAcceleration",
            "Fix32:m_brakingConservativeness","Fix32:<LastStepSpeed>k__BackingField");
        private static readonly Project<DrivingData> Model=Compile<DrivingData>("Boolean:CanTurnInPlace",
            "AngleDegrees1f:MaxSteeringAngle","AngleDegrees1f:MaxSteeringSpeed","RelTile1f:MaxForwardsSpeed",
            "RelTile1f:Braking","Fix32:BrakingConservativness","RelTile1f:NonSteeringAxleOffset","RelTile1f:SteeringAxleOffset",
            "Percent:SteeringSpeedMult");
        private static readonly Func<Option<Chunk>[],IntPtr> ArrayStart=CompileArrayStart();
        private static Func<Option<Chunk>[],IntPtr> CompileArrayStart()
        {
            var dm=new DynamicMethod("FmGrid",typeof(IntPtr),new[]{typeof(Option<Chunk>[])},RouteB,true);
            var il=dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldc_I4_0);il.Emit(OpCodes.Ldelema,typeof(Option<Chunk>));
            il.Emit(OpCodes.Ldflda,RouteField(typeof(Option<Chunk>),"Value"));il.Emit(OpCodes.Conv_I);il.Emit(OpCodes.Ret);
            return (Func<Option<Chunk>[],IntPtr>)dm.CreateDelegate(typeof(Func<Option<Chunk>[],IntPtr>));
        }
        private void Pin(object value){Handles[Valid++]=GCHandle.Alloc(value,GCHandleType.Pinned);}
        private void Delta(int index,long offset,int group)
        {
            if((layouts&group)!=0 && offset!=Board->Offsets[index])throw new NotSupportedException("FM field layout");
            Board->Offsets[index]=checked((int)offset);
        }
        private IntPtr ProjectRoot<T>(T value,Project<T> read,int start,int length,int group)
        {
            Pin(value!);
            IntPtr* ptr=stackalloc IntPtr[14];
            read(value,ptr);
            for(int i=0;i<length;i++)
            {
                int index=group==2 && i>=7?41+i-7:start+i;
                Delta(index,(long)ptr[i]-(long)ptr[0],group);
            }
            if(group==1)
            {
                var p=(Chunk)(object)value!;
                if(!ReferenceEquals(p.Parent,World))throw new NotSupportedException("FM chunk owner");
                if((layouts&1)==0)Board->World=*(IntPtr*)ptr[11];
                var pos=p.OriginTileAndIndex;
                if(*(ushort*)ptr[12]!=pos.X || *((ushort*)ptr[12]+1)!=pos.Y)throw new NotSupportedException("FM origin");
                Delta(13,(long)ptr[12]-(long)ptr[0]+2,1);
            }
            layouts|=group;
            return ptr[0];
        }
        internal MotorPins(int capacity,Func<string,IntPtr> resolve,int mode)
        {
            Slots=new View[capacity];Mode=mode;
            T Proc<T>(string name) where T:class=>(T)(object)Marshal.GetDelegateForFunctionPointer(resolve(name),typeof(T));
            var abi=Proc<MotorAbi>("fm_check");
            if(abi(sizeof(PinGrid),sizeof(PinCard),sizeof(PinNode),sizeof(MotorTrial),
                 sizeof(CurrentFleet.Tune),sizeof(CurrentFleet.Packet),sizeof(Finish),sizeof(TileMaterialLayers))!=64011)
                throw new NotSupportedException($"FM native ABI {sizeof(PinGrid)} {sizeof(PinCard)} {sizeof(PinNode)} {sizeof(MotorTrial)} {sizeof(CurrentFleet.Tune)} {sizeof(CurrentFleet.Packet)} {sizeof(Finish)} {sizeof(TileMaterialLayers)}");
            Step=Proc<MotorStep>("fm_step");
            if(mode>=3)Mark=Proc<MotorMark>("fm_stamp");
            if(typeof(MotorPins).GetFields(BindingFlags.Static|BindingFlags.NonPublic).Any(f=>f.GetValue(null)==null))
                throw new NotSupportedException("FM readers");
            VerifyLayout();
        }
        private static void VerifyLayout()
        {
            CurrentFleet.Packet p=default;CurrentFleet.Tune t=default;Finish r=default;
            Mask m=new Mask(31,49);
            TileMaterialLayers l=default;
            if(sizeof(Mask)!=16 || ((ulong*)&m)[0]!=31 || ((ulong*)&m)[1]!=49 ||
               sizeof(Fix32)!=4 || sizeof(Fix64)!=8 || sizeof(Percent)!=4 || sizeof(TerrainMaterialSlimId)!=1 ||
               sizeof(Tile2f)!=8 || sizeof(Tile2i)!=8 || sizeof(RelTile1f)!=4 || sizeof(AngleDegrees1f)!=4 ||
               sizeof(Chunk8Index)!=4 || sizeof(Tile2iAndIndex)!=8 || sizeof(TileMaterialLayers)!=24 ||
               (byte*)&l.First-(byte*)&l!=4 || (byte*)&l.Count!=(byte*)&l ||
               (byte*)&p.Start!=(byte*)&p || (byte*)&p.Goal-(byte*)&p!=8 || (byte*)&p.Heading-(byte*)&p!=28 ||
               (byte*)&p.Speed-(byte*)&p!=32 || (byte*)&p.Wheel-(byte*)&p!=36 || (byte*)&p.Limit-(byte*)&p!=40 ||
               (byte*)&p.Terminal-(byte*)&p!=44 || (byte*)&t.SteerStep-(byte*)&t!=32 || (byte*)&t.Angle-(byte*)&t!=48 ||
               (byte*)&r.Before-(byte*)&r!=8 || (byte*)&r.Gap-(byte*)&r!=28 || (byte*)&r.Valid-(byte*)&r!=32 ||
               (byte*)&r.Crossed-(byte*)&r!=33 || Fix32.One.ToFix64().RawValue!=1048576)
                throw new NotSupportedException("FM value layout");
            var tile=new Tile2i(12,34);
            if(((int*)&tile)[0]!=12 || ((int*)&tile)[1]!=34)throw new NotSupportedException("FM tile");
            var sample=new Option<Chunk>[2];
            var dm=new DynamicMethod("FmCellSize",typeof(int),new[]{typeof(Option<Chunk>[])},RouteB,true);
            var il=dm.GetILGenerator();
            il.Emit(OpCodes.Sizeof,typeof(Option<Chunk>));il.Emit(OpCodes.Ret);
            if(((Func<Option<Chunk>[],int>)dm.CreateDelegate(typeof(Func<Option<Chunk>[],int>)))(sample)!=IntPtr.Size)
                throw new NotSupportedException("FM cell stride");
        }
        private static readonly sbyte[] Lines=GenerateLines();
        private static sbyte[] GenerateLines()
        {
            var lines=new sbyte[65*65*66];
            int at=0;
            for(int y=-32;y<=32;++y)for(int x=-32;x<=32;++x)
            {
                int n=at;
                foreach(var p in new LineRasterizer(default,new Vector2i(x,y),false))
                {
                    if(p.X<Math.Min(0,x)||p.X>Math.Max(0,x)||p.Y<Math.Min(0,y)||p.Y>Math.Max(0,y))
                        throw new NotSupportedException("FM raster");
                    lines[n++]=(sbyte)p.X;lines[n++]=(sbyte)p.Y;
                }
                if(n!=at+2+2*Math.Max(Math.Abs(x),Math.Abs(y)))throw new NotSupportedException("FM raster length");
                at+=66;
            }
            return lines;
        }
        internal bool BindMap(Grid grid)
        {
            var c=Data(grid);var rows=GridRows(grid);var t=grid.TerrainManager;
            int w=t.Chunk8PerWidth;
            if(c==null || rows==null || w<=0 || w>8192 || c.Length==0 || c.Length>rows.Length/12 ||
               t.MinOnLimits.X<0 || t.MinOnLimits.Y<0 || t.MaxOnLimitsExcl.X>w*8 || t.MaxOnLimitsExcl.Y>65536)
                return false;
            var nodes=new PinNode[c.Length];
            Pin(holder);Pin(grid);Pin(c);Pin(rows);Pin(nodes);Pin(Lines);
            fixed(PinGrid* b=holder)Board=b;
            fixed(PinNode* p=nodes)Board->Pins=p;
            fixed(Mask* p=rows)Board->Rows=p;
            fixed(sbyte* p=Lines)Board->Lines=p;
            Board->Data=(IntPtr*)ArrayStart(c);
            Board->Size=c.Length;Board->Width=w;
            chunks=c;masks=rows;World=grid;
            return true;
        }
        internal bool BindChunk(int id)
        {
            if((uint)id>=(uint)Board->Size || Valid>=Handles.Length)return false;
            var p=chunks![id].ValueOrNull;
            if(p==null || p.ChunkIndex.Value!=id || !ReferenceEquals(p.Parent,World))return false;
            var address=ProjectRoot(p,Node,0,13,1);
            Board->Pins[id]=new PinNode{Id=Board->Data[id],Fields=address};
            ++Binds;
            return true;
        }
        internal bool BindCar(int index,Truck t,SmoothDriver a,SmoothDriver b,DrivingData m)
        {
            if(Valid>Handles.Length-4)return false;
            var car=new PinCard{
                Truck=ProjectRoot(t,TruckFields,16,9,2),
                Motor=ProjectRoot(a,Drive,24,7,4),Wheel=ProjectRoot(b,Drive,24,7,4),
                Model=ProjectRoot(m,Model,32,9,8)
            };
            Slots[index]=new View(t,a,b,m,car);
            ++Stale;
            return true;
        }
        public void Dispose()
        {
            while(Valid>0){var handle=Handles[--Valid];if(handle.IsAllocated)handle.Free();}
            World=null;chunks=null;masks=null;Board=null;
        }
    }
}
