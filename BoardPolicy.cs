using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;
namespace ThinkBookFanCurve {
    // Only read policy selection here. A persistent change can make the EC
    // reload its table and cancel manual control; never write the registry.
    internal static class PlatformState {
        internal static string Read() {
            try {
                const string path=@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\LenovoProcessManagement\Performance\PowerSlider";
                int caps=Convert.ToInt32(Microsoft.Win32.Registry.GetValue(path,"ITS_FN_Capability",0));
                object p=Microsoft.Win32.Registry.GetValue(path,(caps&16)!=0?"ITS_CurrentSettingV":"ITS_CurrentSetting",null);
                object f=Microsoft.Win32.Registry.GetValue(path,"ITS_FanMode",null);
                if(p!=null && f!=null)return Convert.ToInt32(p)+"/"+Convert.ToInt32(f);
            } catch {}
            return null;
        }
    }
    internal sealed class PolicyChange {
        string stable,next;
        double since;
        internal bool Updated(string value,double now) {
            if(value==null || value==stable) {next=null;return false;}
            if(stable==null){stable=value;return false;}
            if(value!=next || now<since){next=value;since=now;return false;}
            if(now-since<1.5)return false;
            stable=value;next=null;return true;
        }
    }
    public sealed class Controller : IDisposable {
        public bool Active {get;private set;}
        public readonly IFanHardware Hardware;
        public readonly Guard Guard;
        public FanPlan Config {get;private set;}
        public FanMode Mode {get;private set;}
        public int[] LastTarget {get;private set;}
        public int[] Goal {get;private set;}
        public string Note="固件自动调速";
        public bool FirmwareCooling {get{return fallback.Released;}}
        internal Decision Selected {get;private set;}
        internal bool IsTransition {get{return Goal!=null && LastTarget!=null &&
            (Goal[0]!=LastTarget[0] || Goal[1]!=LastTarget[1]);}}
        readonly Func<double> seconds;
        readonly Func<DateTimeOffset> utcNow;
        readonly RpmDeviationMonitor deviation=new RpmDeviationMonitor();
        readonly ThermalFallback fallback=new ThermalFallback();
        Dispatch dispatch;
        PolicyChange platform;
        OptionalTransition[] ramps;
        double lastWrite1,lastWrite2,lastLog,changedAt,lastRepair;
        int repairs;
        bool pendingOwnerCheck;

        public Controller(Backend hw,Guard guard):this(hw,guard,null,()=>DateTimeOffset.UtcNow) {}
        internal Controller(IFanHardware hw,Guard guard,Func<double> clock,Func<DateTimeOffset> wall) {
            Hardware=hw;Guard=guard;utcNow=wall;
            var timer=Stopwatch.StartNew();
            seconds=clock??(()=>timer.Elapsed.TotalSeconds);
        }
        public void Enable(FanPlan config) {
            config.Validate();
            if(Active || Guard.Armed.WaitOne(0) || File.Exists(Files.Marker))
                throw new Exception("已在接管或有未恢复记录，请先恢复自动。");
            if(!Guard.Alive)throw new Exception("保护进程未运行。");
            Config=config.Copy();
            Mode=Schedule.Pick(utcNow(),Config);
            dispatch=new Dispatch(Config);
            fallback.Reset();ResetFeedback();
            Guard.Fault.Reset();Guard.Pulse.Set();
            Active=true;
            Note="等待有效读数后接管双扇";
            Files.Log("CONTROL_START mode="+Mode+" day="+Config.Day);
        }
        public void Configure(FanPlan edited) {
            edited.Validate();
            if(!Active)throw new InvalidOperationException("未接管");
            var newPlan=edited.Copy();
            var js=new JavaScriptSerializer();
            bool changed=Config.Offset!=newPlan.Offset || js.Serialize(Config.Groups)!=js.Serialize(newPlan.Groups);
            Config=newPlan;
            dispatch.Configure(Config,changed);
            ApplySchedule();
            Files.Log("CONTROL_EDIT mode="+Mode+" day="+Config.Day+" tablesChanged="+changed);
        }
        void ResetFeedback() {
            LastTarget=Goal=null;Selected=null;
            lastLog=lastWrite1=lastWrite2=lastRepair=double.NegativeInfinity;
            deviation.Reset();repairs=0;pendingOwnerCheck=false;platform=new PolicyChange();
            ramps=new[]{new OptionalTransition(),new OptionalTransition()};
        }
        public void Restore() {
            if(!Guard.Lock(5000))throw new Exception("硬件接口忙，恢复尚未完成。");
            try {
                Active=false;
                if(Guard.Armed.WaitOne(0) || File.Exists(Files.Marker))Hardware.Auto();
                Guard.Armed.Reset();Files.Clear();fallback.Reset();ResetFeedback();dispatch=null;
                Note="已交回系统，定时切换已停止";Files.Log("RELEASE explicit or power/sensor event");
            } finally {Guard.Gate.ReleaseMutex();}
        }
        public void ApplySchedule() {
            if(!Active)return;
            var newMode=Schedule.Pick(utcNow(),Config);
            if(newMode==Mode)return;
            var old=Mode;Mode=newMode;
            ramps=new[]{new OptionalTransition(),new OptionalTransition()};
            // Keep both the temperature histories and the nonzero manual latch.
            Files.Log("MODE_SWITCH from="+old+" to="+newMode+" day="+Config.Day+" no release");
        }
        public void Tick(Snapshot s) {
            if(!Active)return;
            if(!Guard.Alive || Guard.Fault.WaitOne(0))throw new Exception("保护进程异常或已触发自动恢复。");
            if(!Guard.Lock(1000))throw new Exception("硬件接口忙。");
            try {
                if(!Active)return;
                ApplySchedule();
                if(Guard.Fault.WaitOne(0))throw new Exception("保护进程已要求恢复自动。");
                Guard.Pulse.Set();
                double now=seconds();
                bool cooling=fallback.Released;
                if(fallback.Update(now,s)) {
                    if(!cooling) {
                        if(Guard.Armed.WaitOne(0) || File.Exists(Files.Marker))Hardware.Auto();
                        Guard.Armed.Reset();Files.Clear();ResetFeedback();dispatch.Reset();
                        Files.Log("THERMAL_AUTO CPU="+s.Cpu+" GPU="+s.Gpu+" low feedback");
                    }
                    Note="极端高温且转速不足，暂由固件调速；持续降温后重新接管。";
                    return;
                }
                if(cooling){dispatch.Reset();ResetFeedback();Files.Log("THERMAL_RESUME mode="+Mode);}
                Selected=dispatch.Visit(s,Mode,now);
                Goal=(int[])Selected.Target.Clone();
                bool initial=LastTarget==null;
                int seed1=initial?Math.Max(1500,Math.Min(4500,FanPlan.Round(s.Fan1))):LastTarget[0];
                int seed2=initial?Math.Max(1900,Math.Min(4800,FanPlan.Round(s.Fan2))):LastTarget[1];
                int[] target={ramps[0].Next(now,seed1,Goal[0],Selected.Transition),
                              ramps[1].Next(now,seed2,Goal[1],Selected.Transition)};
                if(target[0]<1500 || target[0]>4500 || target[1]<1900 || target[1]>4800 ||
                   target[0]%100!=0 || target[1]%100!=0)throw new InvalidDataException("无效目标，取消接管。");
                if(platform.Updated(s.PlatformMode,now))pendingOwnerCheck=true;
                bool correction=!initial && deviation.Observe(now,now-lastWrite1,now-lastWrite2,
                    LastTarget[0],LastTarget[1],s.Fan1,s.Fan2);
                // Only a confirmed mode reload or sustained low feedback permits
                // repeating a command. Never trim transient or protective overspeed.
                bool modeRepair=pendingOwnerCheck && now-lastRepair>=8;
                bool lowRepair=correction && now-lastRepair>=Math.Min(60,8*(1<<Math.Min(3,repairs)));
                bool force=modeRepair || lowRepair;
                bool change1=initial || target[0]!=LastTarget[0];
                bool change2=initial || target[1]!=LastTarget[1];
                bool first=change1 || modeRepair || (lowRepair && deviation.Fan1Due);
                bool second=change2 || modeRepair || (lowRepair && deviation.Fan2Due);
                if(first || second) {
                    if(!Guard.Armed.WaitOne(0)) {
                        Files.Mark();Guard.Pulse.Set();Guard.Armed.Set();
                    }
                    // Hold the common WMI gate for both targets. Zero is never
                    // a valid per-fan target; either zero releases both fans.
                    if(first){Hardware.Write(Backend.Fan1Id,target[0]);lastWrite1=seconds();}
                    if(second){Hardware.Write(Backend.Fan2Id,target[1]);lastWrite2=seconds();}
                    LastTarget=target;
                    deviation.Wrote(first,second);
                    changedAt=now;lastLog=double.NegativeInfinity;
                    if(force) {
                        lastRepair=now;repairs=Math.Min(4,repairs+1);
                        if(modeRepair)pendingOwnerCheck=false;
                    } else if(change1 && change2)repairs=0;
                    Files.Log((force?(modeRepair?"MODE_REASSERT ":"RPM_REASSERT "):"")+
                        "Target="+target[0]+"/"+target[1]+" CPU="+s.Cpu+" GPU="+s.Gpu+
                        " Goal="+Goal[0]+"/"+Goal[1]+" mode="+Mode+" slots="+Selected.Bank.Slots(0)+
                        " trigger="+(Selected.Trigger??"-")+" transition="+Selected.Transition);
                } else if(now-lastLog>=30) {
                    int d1=s.Fan1-target[0],d2=s.Fan2-target[1];
                    if(Math.Abs(d1)<300 && Math.Abs(d2)<300 && now-lastRepair>=30)repairs=0;
                    lastLog=now;
                    Files.Log("RPM_FEEDBACK Target="+target[0]+"/"+target[1]+" Actual="+s.Fan1+"/"+s.Fan2+
                        " Delta="+d1+"/"+d2+" Age="+(now-changedAt).ToString("F1")+
                        " CPU="+s.Cpu+" GPU="+s.Gpu+" mode="+Mode);
                }
                Note=Schedule.Label(Mode)+" · "+Selected.Describe()+
                    (IsTransition?" · 过渡至 "+Goal[0]+"/"+Goal[1]+" RPM":"")+
                    (force?" · 已重新确认接管":"");
                Guard.Pulse.Set();
            } finally {Guard.Gate.ReleaseMutex();}
        }
        public void Dispose(){if(Active || Guard.Armed.WaitOne(0))Restore();}
    }
    internal static class PlanSelfCheck {
        internal static void Verify() {
            var plan=FanPlan.New();plan.Validate();
            var zero=new DateTimeOffset(2000,1,2,0,0,0,TimeSpan.FromHours(8));
            if(Schedule.Pick(zero,plan)!=FanMode.Balance || Schedule.Pick(zero.AddHours(10),plan)!=FanMode.Factory)
                throw new Exception("Invalid time window");
            var d=new Dispatch(plan);
            var now=zero.DateTime;
            var raw=new Snapshot{Cpu=60,Gpu=50,Fan1=2200,Fan2=2200,At=now};
            var day=d.Visit(raw,FanMode.Factory,0);
            if(day.Target[0]!=1500 || day.Target[1]!=1900)throw new Exception("Zero RPM cannot be submitted");
            var night=d.Visit(raw,FanMode.Balance,1);
            if(night.Target[0]!=2200 || night.Target[1]!=2200)throw new Exception("Balance floor");
            var b=new BoardFrame();b.Values[3]=66;b.Age[3]=1;raw.Board=b;
            for(int i=2;i<13;i++){raw.At=now.AddSeconds(i);night=d.Visit(raw,FanMode.Balance,i);}
            if(night.Target[0]!=2800 || night.Target[1]!=3100)throw new Exception("CPU power levels");
            raw.Cpu=90;raw.Gpu=75;
            for(int i=13;i<60;i++){raw.At=now.AddSeconds(i);night=d.Visit(raw,FanMode.Balance,i);}
            if(night.Target[0]!=3400 || night.Target[1]!=3700)throw new Exception("OEM high target");
            plan.Day="custom";plan.Override=new CustomOptions {Gpu=74};
            d.Configure(plan,false);var custom=d.Visit(raw,FanMode.Custom,60);
            if(custom.Target[0]!=4500 || custom.Target[1]!=4800 || custom.Trigger==null)
                throw new Exception("Optional forced mode");
        }
    }
}
