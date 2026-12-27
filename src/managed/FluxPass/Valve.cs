using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Mafi;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Animations;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Factory.Lifts;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Ports.Io;

namespace CoISimProfiler;

internal sealed partial class FluxInline
{
    internal static unsafe partial class Turn
    {
        internal static class Valve
        {
            internal const int Marker=-0x6419,Extra=22,Stride=11,Count=8;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int CheckExtra(int extra,int stride,int count);
            internal static bool Supported;
            private static int mode;
            private static readonly long[] sum=new long[Count];
            internal static void Install()
            {
                Reset();
                if(!Pinned.Supported || (allowed&12)!=12 || Percent.Hundred.RawValue!=100000) return;
                if(ResidentLibrary.Bind<CheckExtra>("tp_valve")(Extra,Stride,Count)!=Marker)
                    throw new NotSupportedException("Dock extension ABI");
                if(!Clean(typeof(Storage),"get_IoDisabled") || !Clean(typeof(LogisticsBuffer),"get_CleaningMode") ||
                   !Clean(typeof(Lift),"get_MaxBufferSize") || !Clean(typeof(LoopAnimationState),"Step") ||
                   !Clean(typeof(AnimationStatesProvider),"Step") ||
                   !new[]{"TryConsume","CanConsume","updateNotification","get_PowerCharged","get_PowerRequired",
                       "set_PowerCharged","set_DidConsumeLastTick","get_IsEnabled","get_IsSurplusConsumer"}
                       .All(n=>Clean(typeof(ElectricityConsumer),n))) return;
                Supported=Payment.Duration>0 && Payment.Meter!=null;
            }
            internal static void Reset() { Supported=false; Select(0); }
            internal static void Select(int enabled) { mode=Supported?enabled:0; Array.Clear(sum,0,Count); }
            internal static void Start(int* v) { v[0]=mode; for(int i=1;i<Count;i++) v[i]=0; }
            internal static void End(int* v) { for(int i=1;i<Count;i++) sum[i]+=v[i]; }
            internal static string Report()=>$"vl_cap={(Supported?1:0)} vl_mode={mode} vl_lifts={sum[1]} vl_stores={sum[2]} vl_pay={sum[3]} vl_loop={sum[4]} vl_multi={sum[5]} vl_ports={sum[6]} vl_receipt={sum[7]}";
        }
        private static class Payment
        {
            // Storage.CreateNewBuffer returns this exact private subtype on
            // b640. Its only product override is OnQuantityChanged. Never
            // change quantity here. Successful handoffs still invoke it.
            internal static readonly Type? StockType=typeof(Storage).GetNestedType("StorageBuffer",
                BindingFlags.Public|BindingFlags.NonPublic);
            private static string NullableName(Type t)=>typeof(Percent?).GetFields(BindingFlags.NonPublic|BindingFlags.Instance)
                .Single(f=>f.FieldType==t).Name;
            internal static readonly int Duration=((Duration)AccessTools.Field(typeof(Storage),"CONSUME_POWER_FOR").GetValue(null)!).Ticks;
            internal static readonly Read<ElectricityConsumer> Meter=Compile<ElectricityConsumer>(
                "3:i:<PowerCharged>k__BackingField/Value","4:i:<PowerRequired>k__BackingField/Value",
                "5:b:<IsSurplusConsumer>k__BackingField","6:u:m_notEnoughPowerNotif/<NotificationId>k__BackingField/Value",
                "7:i:m_ticksWithoutPower","8:b:<DidConsumeLastTick>k__BackingField","9:i:m_consumedInBucket");
            internal static readonly Read<Lift> Elevator=Compile<Lift>("1:r:m_electricityConsumer",
                "10:b:m_isMissingPower","11:i:m_animationSpeed/RawValue");
            internal static readonly Read<AnimationStatesProvider> Animate=Compile<AnimationStatesProvider>(
                "12:i:m_utilization/"+NullableName(typeof(Percent))+"/RawValue","13:b:m_utilization/"+NullableName(typeof(bool)),
                "14:i:m_progress/"+NullableName(typeof(Percent))+"/RawValue","15:b:m_progress/"+NullableName(typeof(bool)));
            internal static readonly Read<LoopAnimationState> Loop=Compile<LoopAnimationState>("16:i:m_baseSpeed/RawValue","17:i:m_speedMult");
            internal static readonly Read<LogisticsBuffer> CleanMode=Compile<LogisticsBuffer>("14:b:<CleaningMode>k__BackingField");
            internal static readonly AccessTools.FieldRef<Storage,Option<IElectricityConsumer>> StorePower=Field<Storage,Option<IElectricityConsumer>>("m_electricityConsumer");
            internal static readonly AccessTools.FieldRef<Lift,IElectricityConsumer> LiftPower=Field<Lift,IElectricityConsumer>("m_electricityConsumer");
            internal static readonly Read<Entity> Receiver=Compile<Entity>("5:b:<IsEnabled>k__BackingField","6:b:<IsDestroyed>k__BackingField");
            internal static readonly Read<IoPortData[]>[] Ports=Enumerable.Range(0,8).Select(i=>CompileAt<IoPortData[]>(i,
                "0:r:ConnectedTo/Value","2:j:ConnectedPortToken/PortIndex","7:c:Name","9:r:AllowedProductType/m_protoType")).ToArray();
        }
        private sealed partial class Table
        {
            internal int* ValveMeter;
            private bool ExtendDock(IEntityWithSimUpdate device,IntPtr* p)
            {
                var q=p+Slots;
                q[0]=(IntPtr)ValveMeter;
                IElectricityConsumer? load;
                if(device is Lift lift)
                {
                    load=Payment.LiftPower(lift);
                    Payment.Elevator(lift,q);
                    var anim=lift.AnimationStatesProvider;
                    Payment.Animate(anim,q);
                    if(p[14]!=IntPtr.Zero)
                    {
                        var a=(IAnimationStateImpl[])A.StatesData.GetValue(A.States(anim))!;
                        Payment.Loop((LoopAnimationState)a[0],q);
                    }
                }
                else
                {
                    var storage=(Storage)device;
                    load=Payment.StorePower(storage).ValueOrNull;
                    q[1]=p[5]; q[10]=p[6]; q[11]=(IntPtr)Payment.Duration;
                    if(p[26]==IntPtr.Zero && storage.Buffer.ValueOrNull is LogisticsBuffer actual &&
                       actual.GetType()==Payment.StockType && actual.GetType().BaseType==typeof(LogisticsBuffer))
                    {
                        Pin(actual);
                        A.Stock(actual,p);
                        p[25]=*(IntPtr*)p[9];
                        q[18]=(IntPtr)1;
                    }
                    if(p[26]!=IntPtr.Zero && storage.Buffer.ValueOrNull is LogisticsBuffer buffer)
                    {
                        var product=buffer.Product;
                        var ports=(IoPortData[])A.PortsData.GetValue(A.Connections(storage))!;
                        if(ports.Length>0 && ports.Length<=8 && product!=null && Plain(product))
                        {
                            var data=Block<IntPtr>(Valve.Stride*ports.Length);
                            bool valid=true;
                            for(int j=0;j<ports.Length;++j)
                            {
                                var line=data+j*Valve.Stride;
                                ref var port=ref ports[j];
                                if(!port.IsValid || !product.Type.Matches(port.AllowedProductType) ||
                                   !(port.ConnectedTo.ValueOrNull is Entity target) ||
                                   target is Transport b && (b.Prototype==null || !b.Prototype.PortsShape.AllowedProductType.Matches(product.Type)))
                                { valid=false; break; }
                                Payment.Ports[j](ports,line);
                                if(!Link(port,line)) { valid=false; break; }
                                Payment.Receiver(target,line);
                                line[8]=(IntPtr)port.Name; line[10]=*(IntPtr*)line[9];
                            }
                            if(valid)
                            {
                                Pin(product);
                                q[12]=(IntPtr)data;
                                q[13]=*(IntPtr*)p[29];
                                Payment.CleanMode(buffer,q);
                            }
                        }
                    }
                }
                if(load is ElectricityConsumer meter && load.GetType()==typeof(ElectricityConsumer))
                {
                    Pin(meter);
                    q[2]=*(IntPtr*)q[1];
                    Payment.Meter(meter,q);
                }
                return true;
            }
        }
    }
}
