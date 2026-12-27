using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mafi;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Animations;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Factory.Zippers;
using Mafi.Core.Ports.Io;
using Mafi.Core.Simulation;
using Inputs=Mafi.Collections.Set<Mafi.Core.Entities.Static.IEntityAssignedAsInput>;
using Outputs=Mafi.Collections.Set<Mafi.Core.Entities.Static.IEntityAssignedAsOutput>;
using Animations=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Entities.Animations.IAnimationStateImpl>;
using Ports=Mafi.Collections.ImmutableCollections.ImmutableArray<Mafi.Core.Ports.Io.IoPortData>;
using Ring=Mafi.Collections.Queueue<Mafi.Core.Factory.Zippers.ZipBuffProduct>;

namespace CoISimProfiler;
internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        private static bool SafeLift()=>typeof(Ring).Module.ModuleVersionId==new Guid("a4be5082-9eed-4128-bbc6-9c972a78470b") &&
            Clean(typeof(Lift),"tryReleaseFirstProduct") && Clean(typeof(AnimationStatesProvider),"Pause") &&
            Clean(typeof(SimLoopEvents),"get_CurrentStep") && Clean(typeof(Ring),"incVersion") &&
            Clean(typeof(MixedPile),"get_IsEmpty") && Percent.Zero.RawValue==0;
        private static bool SafeStorage()=>Clean(typeof(Storage),"SimUpdateInternal") && Clean(typeof(Storage),"SendOutputs") &&
            Clean(typeof(StorageBase),"SendAllOutputsIfCan") && Clean(typeof(Storage),"SendAllOutputsIfCan") &&
            Clean(typeof(Storage),"updateRoutesNotifications") && Clean(typeof(ProductBuffer),"AdvanceMixedMemberRotation") &&
            Clean(typeof(ProductBuffer),"get_Quantity") && Clean(typeof(Inputs),"get_Count") && Clean(typeof(Outputs),"get_Count");

        private static class ArrayAt<T>
        {
            internal static readonly Func<T[],int,IntPtr> At=Address();
            private static Func<T[],int,IntPtr> Address()
            {
                var dm=new DynamicMethod("PassSlots",typeof(IntPtr),new[]{typeof(T[]),typeof(int)},typeof(Turn),true);
                var il=dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldelema,typeof(T));
                il.Emit(OpCodes.Conv_I); il.Emit(OpCodes.Ret);
                return (Func<T[],int,IntPtr>)dm.CreateDelegate(typeof(Func<T[],int,IntPtr>));
            }
        }

        // Each field is rooted in its own pinned object. Value type fields
        // may be traversed in managed IL. Reference fields are equality
        // tokens only; native code never dereferences their contents.
        private delegate void Read<T>(T item,IntPtr* data);
        private static Read<T> Compile<T>(params string[] fields)=>CompileAt<T>(0,fields);
        private static Read<T> CompileAt<T>(int index,params string[] fields)
            =>CompileAs<T>(typeof(T),index,fields);
        private static Read<T> CompileAs<T>(Type actual,int index,params string[] fields)
        {
            var dm=new DynamicMethod("PassFields_"+typeof(T).Name,typeof(void),new[]{typeof(T),typeof(IntPtr*)},typeof(Turn),true);
            var il=dm.GetILGenerator();
            foreach(string descriptor in fields)
            {
                var parts=descriptor.Split(':');
                int slot=int.Parse(parts[0]);
                if((uint)slot>=Slots) throw new NotSupportedException(descriptor);
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4,slot*IntPtr.Size); il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_0);
                Type t=typeof(T);
                if(t!=actual)
                {
                    if(!t.IsAssignableFrom(actual) || actual.IsValueType) throw new NotSupportedException(actual.Name);
                    t=actual;
                    il.Emit(OpCodes.Castclass,t);
                }
                if(t.IsArray)
                {
                    t=t.GetElementType()!;
                    il.Emit(OpCodes.Ldc_I4,index); il.Emit(OpCodes.Ldelema,t);
                }
                var path=parts[2].Split('/');
                for(int i=0;i<path.Length;++i)
                {
                    var field=AccessTools.Field(t,path[i]);
                    if(field==null || field.IsStatic || i+1<path.Length && !field.FieldType.IsValueType)
                        throw new NotSupportedException(descriptor);
                    il.Emit(OpCodes.Ldflda,field);
                    t=field.FieldType;
                }
                if(t.IsEnum) t=Enum.GetUnderlyingType(t);
                bool valid=parts[1] switch {
                    "q"=>t==typeof(long),
                    "s"=>t==typeof(ushort),
                    "b"=>t==typeof(bool),"j"=>t==typeof(byte),"c"=>t==typeof(char),
                    "i"=>t==typeof(int),"u"=>t==typeof(uint),"r"=>!t.IsValueType,_=>false };
                if(!valid) throw new NotSupportedException(descriptor+" -> "+t);
                il.Emit(OpCodes.Conv_I); il.Emit(OpCodes.Stind_I);
            }
            il.Emit(OpCodes.Ret);
            return (Read<T>)dm.CreateDelegate(typeof(Read<T>));
        }
        private static class A
        {
            private const string destroyed="0:b:<IsDestroyed>k__BackingField",enabled="1:b:<IsEnabled>k__BackingField",phase="2:i:m_constructionState";
            private static readonly string nullable=typeof(IoPortData?).GetFields(BindingFlags.NonPublic|BindingFlags.Instance)
                .Single(f=>f.FieldType==typeof(IoPortData)).Name;
            private static readonly string present=typeof(IoPortData?).GetFields(BindingFlags.NonPublic|BindingFlags.Instance)
                .Single(f=>f.FieldType==typeof(bool)).Name;
            internal static readonly Read<Lift> Elevator=Compile<Lift>(destroyed,enabled,phase,
                "3:i:<QuantityInOutputBuffer>k__BackingField/Value","4:i:m_consumePowerFor/Ticks","5:u:m_pendingInput/m_packed",
                "6:i:<MaxBufferSize>k__BackingField/Value","7:r:<AnimationStatesProvider>k__BackingField","15:r:m_outputBuffer","18:r:m_simLoopEvents",
                "20:b:m_outputPort/"+present,"21:r:m_outputPort/"+nullable+"/ConnectedTo/Value",
                "23:j:m_outputPort/"+nullable+"/ConnectedPortToken/PortIndex");
            internal static readonly Read<AnimationStatesProvider> Animation=Compile<AnimationStatesProvider>("9:b:m_isPaused","10:r:m_animationStatesImpl/m_items");
            internal static readonly Read<LoopAnimationState> Speed=Compile<LoopAnimationState>("14:i:m_speed/RawValue");
            internal static readonly Read<Ring> Count=Compile<Ring>("17:i:m_count");
            internal static readonly Read<Storage> Store=Compile<Storage>(destroyed,enabled,phase,
                "3:i:m_receivedFromPortsLastUpdate/Value","4:i:m_consumePowerFor/Ticks","5:r:m_electricityConsumer/Value",
                "6:b:m_failedToConsumePower","7:b:m_canWorkOnLowPower","8:r:m_storageBehindPorts/Value","9:r:<Buffer>k__BackingField/Value",
                "10:r:ConnectedOutputPorts/m_items","11:i:m_lastUsedPortIndex","12:b:<AlertWhenAboveEnabled>k__BackingField",
                "13:b:<AlertWhenBelowEnabled>k__BackingField","14:i:<CheatMode>k__BackingField",
                "15:u:m_supplyToLowNotif/<NotificationId>k__BackingField/Value","16:u:m_supplyToHighNotif/<NotificationId>k__BackingField/Value",
                "17:u:m_invalidImportRouteNotif/<NotificationId>k__BackingField/Value","18:u:m_invalidExportRouteNotif/<NotificationId>k__BackingField/Value",
                "19:r:m_assignedInputEntities","20:r:m_assignedOutputEntities","39:i:<TransportFromPercent>k__BackingField/RawValue");
            internal static readonly Read<Inputs> In=Compile<Inputs>("23:i:m_count");
            internal static readonly Read<Outputs> Out=Compile<Outputs>("24:i:m_count");
            internal static readonly Read<ProductBuffer> Stock=Compile<ProductBuffer>(
                "26:i:<Quantity>k__BackingField/Value","28:i:m_memberRotation","29:r:<Product>k__BackingField");
            internal static readonly Read<IoPortData[]> Outlet=Compile<IoPortData[]>("32:r:ConnectedTo/Value","34:j:ConnectedPortToken/PortIndex",
                "40:c:Name","42:r:AllowedProductType/m_protoType");
            internal static readonly Read<Entity> Receiver=Compile<Entity>("37:b:<IsEnabled>k__BackingField","38:b:<IsDestroyed>k__BackingField");
            internal static readonly AccessTools.FieldRef<Storage,Inputs> Sources=Field<Storage,Inputs>("m_assignedInputEntities");
            internal static readonly AccessTools.FieldRef<Storage,Outputs> Sinks=Field<Storage,Outputs>("m_assignedOutputEntities");
            internal static readonly AccessTools.FieldRef<Storage,Ports> Connections=Field<Storage,Ports>("ConnectedOutputPorts");
            internal static readonly AccessTools.FieldRef<Lift,Ring> Buffer=Field<Lift,Ring>("m_outputBuffer");
            internal static readonly AccessTools.FieldRef<Lift,IoPortData?> Port=Field<Lift,IoPortData?>("m_outputPort");
            internal static readonly AccessTools.FieldRef<Lift,ISimLoopEvents> Clock=Field<Lift,ISimLoopEvents>("m_simLoopEvents");
            internal static readonly AccessTools.FieldRef<AnimationStatesProvider,Animations> States=Field<AnimationStatesProvider,Animations>("m_animationStatesImpl");
            internal static readonly FieldInfo StatesData=AccessTools.Field(typeof(Animations),"m_items");
            internal static readonly FieldInfo PortsData=AccessTools.Field(typeof(Ports),"m_items");
        }
        private sealed partial class Table
        {
            private bool Link(IoPortData port,IntPtr* p)
            {
                var latch=Lane.latched;
                var peer=port.ConnectedTo.ValueOrNull;
                if(latch==null || !(peer is Transport || peer is MiniZipper)) return false;
                int i=Lane.Find(peer.Id.Value);
                if(i<0 || !ReferenceEquals(peer,(object?)Lane.belts[i]??Lane.hubs[i])) return false;
                Pin(peer);
                p[1]=*(IntPtr*)p[0]; p[3]=(IntPtr)port.ConnectedPortToken.PortIndex;
                fixed(ushort* ptr=latch) p[4]=(IntPtr)(ptr+i);
                return true;
            }
            private bool Attach(Lift lift,IntPtr* p)
            {
                var anim=lift.AnimationStatesProvider;
                if(anim==null || anim.GetType()!=typeof(AnimationStatesProvider)) return false;
                var list=(IAnimationStateImpl[]?)A.StatesData.GetValue(A.States(anim));
                if(list==null || list.Length>1) return false;
                bool loop=false;
                if(list.Length!=0)
                {
                    if(list[0]==null) return false;
                    var type=list[0].GetType();
                    loop=type==typeof(LoopAnimationState);
                    if(!loop && type!=typeof(SimpleAnimationState) && type!=typeof(RepeatAnimationState) &&
                       type!=typeof(AnimationWithPauseState)) return false;
                    if(!Clean(type,"Pause")) return false;
                }
                Pin(lift); Pin(anim); Pin(list);
                A.Elevator(lift,p); A.Animation(anim,p);
                p[8]=*(IntPtr*)p[7]; p[11]=*(IntPtr*)p[10];
                if(list.Length!=0)
                {
                    Pin(list[0]);
                    p[12]=ArrayAt<IAnimationStateImpl>.At(list,0);
                    p[13]=*(IntPtr*)p[12];
                    if(loop) A.Speed((LoopAnimationState)list[0],p);
                }
                var queue=A.Buffer(lift);
                var clock=A.Clock(lift);
                if(queue!=null && clock?.GetType()==typeof(SimLoopEvents) && A.Port(lift) is IoPortData port && Link(port,p+21))
                {
                    Pin(queue); Pin(clock);
                    A.Count(queue,p);
                    p[16]=*(IntPtr*)p[15]; p[19]=*(IntPtr*)p[18];
                }
                else p[15]=IntPtr.Zero;
                return true;
            }
            private bool Attach(Storage store,IntPtr* p)
            {
                var sources=A.Sources(store);
                var sinks=A.Sinks(store);
                if(sources==null || sinks==null) return false;
                var ports=(IoPortData[]?)A.PortsData.GetValue(A.Connections(store));
                if(ports==null) return false;
                Pin(store); Pin(sources); Pin(sinks); Pin(ports);
                A.Store(store,p); A.In(sources,p); A.Out(sinks,p);
                p[21]=*(IntPtr*)p[19]; p[22]=*(IntPtr*)p[20];
                p[27]=(IntPtr)ports.Length; p[31]=*(IntPtr*)p[10];
                var buffer=store.Buffer.ValueOrNull;
                if(buffer==null || buffer.GetType()!=typeof(LogisticsBuffer)) return true;
                Pin(buffer);
                A.Stock(buffer,p); p[25]=*(IntPtr*)p[9];
                var product=buffer.Product;
                if(ports.Length==1 && product!=null && Plain(product) && product.Type.Matches(ports[0].AllowedProductType) &&
                   ports[0].ConnectedTo.ValueOrNull is Entity target &&
                   (!(target is Transport b) || b.Prototype!=null && b.Prototype.PortsShape.AllowedProductType.Matches(product.Type)))
                {
                    A.Outlet(ports,p);
                    if(Link(ports[0],p+32))
                    {
                        Pin(product);
                        p[30]=*(IntPtr*)p[29];
                        p[41]=(IntPtr)ports[0].Name; p[43]=*(IntPtr*)p[42];
                        A.Receiver(target,p);
                    }
                }
                return true;
            }
        }
    }
}
