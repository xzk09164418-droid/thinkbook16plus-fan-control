using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;
using System.Collections.Generic;
using System.Globalization;
namespace ThinkBookFanCurve {
    // A tach-only read has no temperature fields and cannot advance the
    // curve, the averaging state, the primary sensor retry or the watchdog.
    internal sealed class TachReading {
        internal readonly int First,Second;
        internal readonly string Platform;
        internal TachReading(int first,int second,string platform) {
            if(first<0 || first>6500 || second<0 || second>6500)
                throw new InvalidDataException("转速复核值超出范围。");
            First=first;Second=second;Platform=platform;
        }
    }
    internal enum PollJob {Full,Tach,Skip}
    internal sealed class PollCadence {
        double full=double.NegativeInfinity,disabledUntil=double.NegativeInfinity;
        int generation=-1;
        bool sampled;
        internal void SkipTachFor(double now,double duration){disabledUntil=now+duration;}
        internal PollJob Select(double now,int token,bool active,bool allowTach) {
            // Share the existing worker. Keep primary dispatches one second
            // apart even if additional power notifications wake the UI.
            double age=now-full;
            if(!active || token!=generation || age<0 || age>=0.9) {
                generation=token;full=now;sampled=false;
                return PollJob.Full;
            }
            if(!allowTach || sampled || age<0.35 || age>0.7 || now<disabledUntil)return PollJob.Skip;
            sampled=true;return PollJob.Tach;
        }
    }
    // Only read policy selection here. A persistent change can make the EC
    // reload its table and cancel manual control; never write the registry.
    internal static class PlatformState {
        internal static string Read() {
            try {
                const string path=@"SYSTEM\CurrentControlSet\Services\LenovoProcessManagement\Performance\PowerSlider";
                using(var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path,false)) {
                    if(key==null)return null;
                    int caps=Convert.ToInt32(key.GetValue("ITS_FN_Capability",0));
                    object p=key.GetValue((caps&16)!=0?"ITS_CurrentSettingV":"ITS_CurrentSetting",null);
                    object f=key.GetValue("ITS_FanMode",null);
                    // The OEM slider can move within a single Windows power
                    // preference. These numeric observations are diagnostics only.
                    if(p!=null && f!=null)return Convert.ToInt32(p)+"/"+Convert.ToInt32(f)+"/"+
                        Convert.ToInt32(key.GetValue("ITS_AutomaticModeSetting",-1))+"/"+
                        Convert.ToInt32(key.GetValue("PowerSlider",-1))+"/"+
                        Convert.ToInt32(key.GetValue("ITS_SE_CurrentScenario",-1));
                }
            } catch {}
            return null;
        }
    }
    internal sealed class PolicyChange {
        string stable,next;
        double since;
        internal string Stable {get{return stable;}}
        internal bool Updated(string value,double now) {
            if(value==null || value==stable) {next=null;return false;}
            if(stable==null){stable=value;return false;}
            if(value!=next || now<since){next=value;since=now;return false;}
            if(now-since<1.5)return false;
            stable=value;next=null;return true;
        }
    }
    // Feedback belongs to the preceding command. Keep ordinary logging small
    // but preserve the short lead-in and recovery of any observed drop.
    internal sealed class FeedbackLog {
        readonly Queue<string> previous=new Queue<string>();
        double begin,last=double.NaN,traceUntil=double.NegativeInfinity;
        int n,min1,min2,max1,max2,zero1,zero2,tracking,extra;
        bool below;
        FanMode mode;
        static string Time(double value){return value.ToString("F2",CultureInfo.InvariantCulture);}
        internal void Flush() {
            if(n==0)return;
            Files.Log("RPM_WINDOW mode="+mode+" count="+n+" span="+Time(last-begin)+
                " min="+min1+"/"+min2+" max="+max1+"/"+max2+
                " zeros="+zero1+"/"+zero2+" within200="+tracking+" extra="+extra);
            n=zero1=zero2=tracking=extra=0;
        }
        internal void Observe(double now,Snapshot s,int[] prior,FanMode current,bool changed,bool repair) {
            Record(now,s.Fan1,s.Fan2,s.PlatformMode,prior,current,changed,repair,false);
        }
        internal void ObserveTach(double now,TachReading t,int[] prior,FanMode current,bool repair) {
            Record(now,t.First,t.Second,t.Platform,prior,current,false,repair,true);
        }
        void Record(double now,int a,int b,string platform,int[] prior,FanMode current,bool changed,bool repair,bool tach) {
            if(prior==null)return;
            if(now<last || now-last>6) {
                Flush();previous.Clear();below=false;traceUntil=double.NegativeInfinity;
            }
            if(n>0 && current!=mode)Flush();
            if(n==0){begin=now;mode=current;min1=max1=a;min2=max2=b;}
            last=now;n++;if(tach)extra++;
            min1=Math.Min(min1,a);max1=Math.Max(max1,a);
            min2=Math.Min(min2,b);max2=Math.Max(max2,b);
            if(a==0)zero1++;
            if(b==0)zero2++;
            if(Math.Abs(prior[0]-a)<=200 && Math.Abs(prior[1]-b)<=200)tracking++;
            string item=Time(now)+"@"+a+"/"+b+"~"+prior[0]+"/"+prior[1]+"@"+(platform??"-")+(tach?"t":"");
            bool low=a<1000 || b<1000;
            if(changed || repair || low!=below) {
                Files.Log("RPM_EVENT platformChanged="+changed+" retry="+repair+" below1000="+low+
                    " mode="+current+" history="+String.Join(",",previous.ToArray())+" current="+item);
                traceUntil=now+5;
            } else if(now<=traceUntil)Files.Log("RPM_TRACE "+item);
            below=low;
            previous.Enqueue(item);if(previous.Count>10)previous.Dequeue();
            if(now-begin>=29)Flush();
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
        double lastWrite1,lastWrite2,lastLog,changedAt;
        double lastFull=double.NegativeInfinity;
        FeedbackLog observations;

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
            Config=newPlan;lastFull=double.NegativeInfinity;
            dispatch.Configure(Config,changed);
            ApplySchedule();
            Files.Log("CONTROL_EDIT mode="+Mode+" day="+Config.Day+" tablesChanged="+changed);
        }
        void ResetFeedback() {
            LastTarget=Goal=null;Selected=null;
            lastFull=lastLog=lastWrite1=lastWrite2=double.NegativeInfinity;
            if(observations!=null)observations.Flush();
            observations=new FeedbackLog();
            deviation.Reset();platform=new PolicyChange();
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
        internal bool CanSampleTach {
            get {
                double age=seconds()-lastFull;
                return Active && !FirmwareCooling && LastTarget!=null && !IsTransition &&
                    age>=0 && age<0.9 && Schedule.Pick(utcNow(),Config)==Mode;
            }
        }
        internal void InspectTach(TachReading t) {
            if(!CanSampleTach || !Guard.Alive || !Guard.Lock(0))return;
            try {
                // Never acquire control or extend the heartbeat here.
                if(!CanSampleTach || Guard.Fault.WaitOne(0) || !Guard.Armed.WaitOne(0))return;
                double now=seconds();
                deviation.ObserveTach(now,now-lastWrite1,now-lastWrite2,LastTarget,t);
                bool first=t.First==0 && deviation.Fan1Due;
                bool second=t.Second==0 && deviation.Fan2Due;
                observations.ObserveTach(now,t,LastTarget,Mode,first || second);
                if(!first && !second)return;
                if(first){Hardware.Write(Backend.Fan1Id,LastTarget[0]);lastWrite1=seconds();}
                if(second){Hardware.Write(Backend.Fan2Id,LastTarget[1]);lastWrite2=seconds();}
                deviation.Wrote(now,first,second,first,second);
                changedAt=now;lastLog=double.NegativeInfinity;
                Files.Log("RPM_REASSERT Target="+LastTarget[0]+"/"+LastTarget[1]+" mode="+Mode+
                    " write="+(first?"1":"-")+"/"+(second?"2":"-")+
                    " reason="+(first?"zero":"-")+"/"+(second?"zero":"-")+
                    " before="+t.First+"/"+t.Second+" platform="+(t.Platform??"-")+" tachOnly=True");
                Note=Schedule.Label(Mode)+" · 已复核零回读并补发，等待转速恢复";
            } finally {Guard.Gate.ReleaseMutex();}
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
                // Repeated manual commands can reset the EC's compensated PWM.
                // Only log a platform change. A stable tach reading never
                // licenses another write to the same fan at the same target.
                string oldPlatform=platform.Stable;
                bool modeChanged=platform.Updated(s.PlatformMode,now);
                if(modeChanged)Files.Log("PLATFORM_CHANGE from="+oldPlatform+" to="+platform.Stable+
                    " mode="+Mode+" feedback="+s.Fan1+"/"+s.Fan2+" observe only");
                if(!initial)deviation.Observe(now,now-lastWrite1,now-lastWrite2,
                    LastTarget[0],LastTarget[1],s.Fan1,s.Fan2);
                bool change1=initial || target[0]!=LastTarget[0];
                bool change2=initial || target[1]!=LastTarget[1];
                bool repair1=!change1 && deviation.Fan1Due;
                bool repair2=!change2 && deviation.Fan2Due;
                bool first=change1 || repair1,second=change2 || repair2;
                bool force=repair1 || repair2;
                observations.Observe(now,s,LastTarget,Mode,modeChanged,force);
                if(first || second) {
                    if(!Guard.Armed.WaitOne(0)) {
                        Files.Mark();Guard.Pulse.Set();Guard.Armed.Set();
                    }
                    // Hold the common WMI gate for both targets. Zero is never
                    // a valid per-fan target; either zero releases both fans.
                    if(first){Hardware.Write(Backend.Fan1Id,target[0]);lastWrite1=seconds();}
                    if(second){Hardware.Write(Backend.Fan2Id,target[1]);lastWrite2=seconds();}
                    LastTarget=target;
                    string cause=(repair1?deviation.Reason1:"-")+"/"+(repair2?deviation.Reason2:"-");
                    deviation.Wrote(now,first,second,repair1,repair2);
                    changedAt=now;lastLog=double.NegativeInfinity;
                    Files.Log((force?"RPM_REASSERT ":"")+
                        "Target="+target[0]+"/"+target[1]+" CPU="+s.Cpu+" GPU="+s.Gpu+
                        " Goal="+Goal[0]+"/"+Goal[1]+" mode="+Mode+" slots="+Selected.Bank.Slots(0)+
                        " trigger="+(Selected.Trigger??"-")+" transition="+Selected.Transition+
                        " write="+(first?"1":"-")+"/"+(second?"2":"-")+" reason="+cause+
                        " before="+s.Fan1+"/"+s.Fan2+" platform="+(s.PlatformMode??"-"));
                } else if(now-lastLog>=30) {
                    int d1=s.Fan1-target[0],d2=s.Fan2-target[1];
                    lastLog=now;
                    Files.Log("RPM_FEEDBACK Target="+target[0]+"/"+target[1]+" Actual="+s.Fan1+"/"+s.Fan2+
                        " Delta="+d1+"/"+d2+" Age="+(now-changedAt).ToString("F1")+
                        " CPU="+s.Cpu+" GPU="+s.Gpu+" mode="+Mode);
                }
                lastFull=s.Cpu>=95 || s.Gpu>=80?double.NegativeInfinity:now;
                Note=Schedule.Label(Mode)+" · "+Selected.Describe()+
                    (IsTransition?" · 过渡至 "+Goal[0]+"/"+Goal[1]+" RPM":"")+
                    (force?" · 已补发"+(repair1 && repair2?"双扇":repair1?"扇 1":"扇 2")+"指令，等待回读":
                    s.Fan1==0 || s.Fan2==0?" · 转速回读为零，正在复核":"");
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
