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
    // A warm handoff can arrive before the first board sample. Avoid an
    // artificially low initial command followed by an immediate upward step.
    internal sealed class StartupReadiness {
        double since=double.NaN;
        int tries,lifecycle;
        internal bool Wait(double now,int token,Snapshot s) {
            bool missing=s.Board==null || (!s.Board.Values[1].HasValue &&
                !s.Board.Values[2].HasValue && !s.Board.Values[3].HasValue);
            if(!missing || s.Fan1<1500 || s.Fan2<1900 || s.Cpu>=75 || s.Gpu>=65) {
                since=double.NaN;return false;
            }
            if(double.IsNaN(since) || token!=lifecycle || now<since) {
                lifecycle=token;since=now;tries=0;
            }
            return now-since<0.95 && ++tries<=2;
        }
    }
    internal enum PollJob {Full,Tach,Skip}
    internal sealed class PollCadence {
        double full=double.NegativeInfinity,disabledUntil=double.NegativeInfinity;
        int generation=-1;
        bool sampled;
        // A one-second review is bounded and cannot displace a full poll.
        double lastTach=double.NegativeInfinity,reviewStart=double.NegativeInfinity;
        int remaining;
        internal bool RequestReview(double now) {
            if(now<disabledUntil || now-reviewStart<3)return false;
            reviewStart=now;remaining=7;return true;
        }
        internal bool Reviewing(double now) {
            return remaining>0 && now>=reviewStart && now-reviewStart<1.1 && now>=disabledUntil;
        }
        internal void CancelReview(){remaining=0;}
        internal PollJob Review(double now,int token,bool active,bool allowTach) {
            // Reserve the end of the cycle for the next regular thermal poll.
            if(!Reviewing(now) || !active || !allowTach || token!=generation ||
               now-full<0.04 || now-full>0.82 || now-lastTach<0.10)return PollJob.Skip;
            lastTach=now;remaining--;
            return PollJob.Tach;
        }
        internal void SkipTachFor(double now,double duration){disabledUntil=now+duration;}
        internal PollJob Select(double now,int token,bool active,bool allowTach) {
            // Share the existing worker. Keep primary dispatches one second
            // apart even if additional power notifications wake the UI.
            double age=now-full;
            if(!active || token!=generation || age<0 || age>=0.9) {
                if(!active || token!=generation || age<0)CancelReview();
                generation=token;full=now;sampled=false;
                return PollJob.Full;
            }
            if(!allowTach || sampled || age<0.35 || age>0.7 || now<disabledUntil)return PollJob.Skip;
            if(now-lastTach<0.1)return PollJob.Skip;
            lastTach=now;sampled=true;return PollJob.Tach;
        }
    }
    // Only read policy selection here. A persistent change can make the EC
    // reload its table and cancel manual control; never write the registry.
    internal static class PlatformState {
        internal const string KeyPath=@"SYSTEM\CurrentControlSet\Services\LenovoProcessManagement\Performance\PowerSlider";
        internal static int FanTable(string value) {
            if(String.IsNullOrEmpty(value))return 0;
            int first=value.IndexOf('/');
            if(first<=0)return 0;
            int end=value.IndexOf('/',first+1);
            if(end<0)end=value.Length;
            int n;
            return int.TryParse(value.Substring(first+1,end-first-1),NumberStyles.None,
                CultureInfo.InvariantCulture,out n) && n>=1 && n<=6?n:0;
        }
        internal static string Read() {
            try {
                using(var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(KeyPath,false)) {
                    if(key==null)return null;
                    int caps=Convert.ToInt32(key.GetValue("ITS_FN_Capability",0));
                    object p=key.GetValue((caps&16)!=0?"ITS_CurrentSettingV":"ITS_CurrentSetting",null);
                    object f=key.GetValue("ITS_FanMode",null);
                    // The OEM slider can move within a single Windows power
                    // preference. It is distinct from the fan table.
                    if(p!=null && f!=null)return Convert.ToInt32(p)+"/"+Convert.ToInt32(f)+"/"+
                        Convert.ToInt32(key.GetValue("ITS_AutomaticModeSetting",-1))+"/"+
                        Convert.ToInt32(key.GetValue("PowerSlider",-1))+"/"+
                        Convert.ToInt32(key.GetValue("ITS_SE_CurrentScenario",-1));
                }
            } catch {}
            return null;
        }
    }
    // Use the OEM key as a wake-up signal only. A notification can never
    // write hardware, renew the watchdog or authorize acquiring ownership.
    internal sealed class FanTableWatch : IDisposable {
        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        static extern int RegNotifyChangeKeyValue(Microsoft.Win32.SafeHandles.SafeRegistryHandle key,
            bool subtree,uint filter,Microsoft.Win32.SafeHandles.SafeWaitHandle signal,bool asyncNotify);
        readonly ManualResetEvent halt=new ManualResetEvent(false);
        readonly Thread thread;
        readonly Action changed;
        internal volatile bool Ready;
        internal FanTableWatch(Action notify) {
            changed=notify;
            thread=new Thread(Listen){IsBackground=true,Name="Fan table notifications"};
            thread.Start();
        }
        void Listen() {
            try {
                using(var signal=new AutoResetEvent(false))
                using(var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(PlatformState.KeyPath,false)) {
                    if(key==null)return;
                    var wait=new WaitHandle[]{halt,signal};
                    int previous=0;
                    while(!halt.WaitOne(0)) {
                        // REG_NOTIFY_CHANGE_LAST_SET, one outstanding request.
                        if(RegNotifyChangeKeyValue(key.Handle,false,4,signal.SafeWaitHandle,true)!=0)return;
                        int table=Convert.ToInt32(key.GetValue("ITS_FanMode",0));
                        Ready=true;
                        if(previous>0 && table>0 && previous!=table)changed();
                        previous=table;
                        if(WaitHandle.WaitAny(wait)!=1)return;
                    }
                }
            } catch(Exception) {
                // Normal sampling works even if notifications are unavailable.
            } finally {Ready=false;}
        }
        public void Dispose() {
            halt.Set();
            if(thread.Join(500))halt.Dispose();
        }
    }
    // Only a known table handoff coinciding with a new, sustained paired
    // zero can shorten confirmation. A platform label alone proves nothing.
    internal sealed class FanTableEvidence {
        int table;
        bool healthy;
        double seen,expires,paired;
        internal void Reset() {table=0;healthy=false;expires=double.NegativeInfinity;paired=double.NaN;}
        internal bool Observe(double now,string value,int a,int b) {
            int next=PlatformState.FanTable(value);
            if(next==0 || now<seen || now-seen>1.5)Reset();
            if(next!=table) {
                bool handoff=(table>=2 && table<=4 && next>=2 && next<=4);
                expires=handoff && healthy?now+1.25:double.NegativeInfinity;
                paired=double.NaN;
            }
            table=next;seen=now;
            healthy=a>=1000 && b>=1000;
            if(next==0 || now>expires || a!=0 || b!=0) {paired=double.NaN;return false;}
            if(double.IsNaN(paired))paired=now;
            return now-paired>=0.12;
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
        internal void FollowRestart(double now){traceUntil=Math.Max(traceUntil,now+44);}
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
                traceUntil=Math.Max(traceUntil,now+5);
            } else if(now<=traceUntil)Files.Log("RPM_TRACE "+item);
            below=low;
            previous.Enqueue(item);if(previous.Count>10)previous.Dequeue();
            if(now-begin>=29)Flush();
        }
    }
    // A real zero needs torque now. Ramp subsequent nonzero commands in
    // complete temperature ticks only. Never lower a moving fan to start a ramp.
    internal sealed class RestartRamp {
        readonly int minimum;
        double began,last;
        int first,goal,issued;
        internal bool Active {get;private set;}
        internal RestartRamp(int floor){minimum=floor;}
        internal void Cancel(){Active=false;}
        internal int Begin(double now,int requested,int measured) {
            began=last=now;goal=requested;
            first=issued=Math.Min(goal,Math.Max(minimum,FanPlan.Round(measured)));
            Active=issued<goal;return issued;
        }
        internal int Step(double now,int request,int actual,bool allowed) {
            if(!Active)return request;
            if(!allowed || now<last || now-last>4 ||
               (now-began>=3 && actual<1000)) {
                Cancel();return request;
            }
            // A board channel can arrive after the first CPU/GPU reading.
            // Retarget the existing ramp without jumping or starting over.
            goal=request;
            if(goal<=issued){Cancel();return goal;}
            last=now;
            int staged=first+100*(int)Math.Floor((now-began+0.04)/2.0);
            issued=Math.Min(goal,Math.Min(issued+100,staged));
            if(issued==goal)Cancel();
            return issued;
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
        public bool Emergency {get{return safety.Active;}}
        internal bool CoolingAlarm {get{return safety.Alarm;}}
        internal Decision Selected {get;private set;}
        internal bool IsTransition {get{return Goal!=null && LastTarget!=null &&
            (Goal[0]!=LastTarget[0] || Goal[1]!=LastTarget[1]);}}
        readonly Func<double> seconds;
        readonly Func<DateTimeOffset> utcNow;
        readonly ModeLink link;
        readonly RpmDeviationMonitor deviation=new RpmDeviationMonitor();
        readonly FanTableEvidence table=new FanTableEvidence();
        readonly RestartRamp restart1=new RestartRamp(1500),restart2=new RestartRamp(1900);
        internal bool Restarting {get{return restart1.Active || restart2.Active;}}
        bool allowRestart;
        void CancelRestart(){restart1.Cancel();restart2.Cancel();allowRestart=false;}
        bool SafeToRamp(Snapshot s) {
            if(Selected.Trigger!=null || Selected.Transition!=0 || s.Cpu>=75 || s.Gpu>=65 ||
                Goal[0]>3200 || Goal[1]>3200 || (Mode==FanMode.Custom &&
                Config.Override!=null && Config.Override.Seconds.HasValue))return false;
            var a=Selected.Inputs;
            return !(a[1]>=68 || a[2]>=70 || a[3]>=50 || a[4]>=55);
        }
        readonly EmergencyCooling safety=new EmergencyCooling();
        Dispatch dispatch;
        PolicyChange platform;
        OptionalTransition[] ramps;
        double lastWrite1,lastWrite2,lastLog,changedAt;
        double lastFull=double.NegativeInfinity;
        FeedbackLog observations;

        public Controller(Backend hw,Guard guard):this(hw,guard,null,()=>DateTimeOffset.UtcNow) {}
        internal Controller(IFanHardware hw,Guard guard,Func<double> clock,Func<DateTimeOffset> wall) {
            Hardware=hw;Guard=guard;utcNow=wall;
            link=new ModeLink(hw is Backend?Path.Combine(Path.GetDirectoryName(Files.Plan),"mode-selection.txt"):null);
            var timer=Stopwatch.StartNew();
            seconds=clock??(()=>timer.Elapsed.TotalSeconds);
        }
        bool userStart;
        public void Enable(FanPlan config,bool manual=false,bool hotRestart=false) {
            config.Validate();
            if(Active || Guard.Armed.WaitOne(0) || (!hotRestart && File.Exists(Files.Marker)))
                throw new Exception("已在接管或有未恢复记录，请先恢复自动。");
            if(Hardware is Backend && Guard.Stop.WaitOne(0))Guard.StopReleased();
            if(Hardware is Backend && !Guard.Alive)Guard.Start();
            if(!Guard.Alive)throw new Exception("保护进程未运行。");
            Config=config.Copy();userStart=manual;
            Mode=link.Initial(utcNow(),Config);
            dispatch=new Dispatch(Config);
            safety.Reset();ResetFeedback();
            Guard.Fault.Reset();Guard.Resume.Reset();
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
            Config=newPlan;lastFull=double.NegativeInfinity;table.Reset();CancelRestart();
            dispatch.Configure(Config,changed);
            ApplySchedule(null,true);
            Files.Log("CONTROL_EDIT mode="+Mode+" day="+Config.Day+" tablesChanged="+changed);
        }
        void ResetFeedback() {
            LastTarget=Goal=null;Selected=null;
            lastFull=lastLog=lastWrite1=lastWrite2=double.NegativeInfinity;
            if(observations!=null)observations.Flush();
            observations=new FeedbackLog();
            deviation.Reset();platform=new PolicyChange();table.Reset();CancelRestart();
            ramps=new[]{new OptionalTransition(),new OptionalTransition()};
        }
        public void Restore() {
            Active=false;
            // The independent process drains emergency writes and sends
            // Auto first. This also works if a UI sensor call owns Backend.sync.
            if(Hardware is Backend) {
                if(Guard.Alive)Guard.StopReleased();
                else PowerWatch.Recover();
            }
            if(!Guard.Lock(1500))throw new Exception("硬件接口忙，恢复尚未完成。");
            try {
                if(Guard.Armed.WaitOne(0) || File.Exists(Files.Marker))Hardware.Auto();
                Files.Clear();Guard.Armed.Reset();safety.Reset();ResetFeedback();dispatch=null;
                Note="已请求系统自动调速，定时切换已停止";Files.Log("RELEASE explicit or power event");
            } finally {Guard.Gate.ReleaseMutex();}
        }
        void Arm() {
            if(Guard.Armed.WaitOne(0))return;
            if(Guard.Stop.WaitOne(0) || !Guard.Alive)throw new IOException("看护未就绪。");
            Files.Mark(Guard.EventBase);
            Guard.Progress(false);Guard.Armed.Set();Guard.Wake.Set();
        }
        internal void ClaimRecovery() {
            if(!Active || !File.Exists(Files.Marker))return;
            if(!Guard.Lock(1500))throw new IOException("等待上次接管完成还原。");
            try {
                if(!File.Exists(Files.Marker))return;
                Arm();
                Files.Log("RECOVERY_CLAIM awaiting fresh temperatures with watchdog armed");
            } finally {Guard.Gate.ReleaseMutex();}
        }
        bool CanWrite() {
            return Active && Guard.Alive && !Guard.Fault.WaitOne(0) && !Guard.Stop.WaitOne(0) &&
                (!(Hardware is Backend) || EmergencyCooling.Online());
        }
        void Send(uint id,int rpm) {
            if(!CanWrite())throw new IOException("调速权限已交给看护或系统。");
            Hardware.Write(id,rpm);
            if(!CanWrite())throw new IOException("调速期间看护或电源状态已变化。");
        }
        internal void Protect() {
            if(!Active || Guard.Stop.WaitOne(0))return;
            if(Hardware is Backend && !EmergencyCooling.Online())return;
            safety.Interrupt();CancelRestart();Selected=null;
            LastTarget=Goal=new[]{EmergencyCooling.First,EmergencyCooling.Second};
            Note="读数或控制超时，看护请求满速，等待双扇回读。";
            if(!Guard.Alive && Hardware is Backend) {
                try {Guard.Start();}
                catch {
                    // A previous session may already have a manual latch.
                    // Never obtain new control without a watchdog.
                    if(!Guard.Alive && Guard.Armed.WaitOne(0) && Guard.Lock(0)) {
                        try {
                            if(!Guard.Stop.WaitOne(0) && EmergencyCooling.Online()) {
                                try{Hardware.Write(Backend.Fan1Id,EmergencyCooling.First);}catch{}
                                if(EmergencyCooling.Online())try{Hardware.Write(Backend.Fan2Id,EmergencyCooling.Second);}catch{}
                            }
                        }finally{Guard.Gate.ReleaseMutex();}
                    }
                    throw;
                }
            }
            if(!Guard.Armed.WaitOne(0)) {
                if(!Guard.Lock(1500))throw new IOException("等待上次接管完成还原。");
                try{Arm();}finally{Guard.Gate.ReleaseMutex();}
            }
            Guard.RequestBackup();
        }
        bool RequestMax(uint id,int rpm,ref double written) {
            try {Send(id,rpm);written=seconds();return true;}
            catch(Exception ex) {
                Files.Log("EMERGENCY_WRITE_ERROR fan="+(id==Backend.Fan1Id?1:2)+" error="+ex.GetType().Name);
                return false;
            }
        }
        void EmergencyTick(double now,Snapshot s,bool entering,bool assisting) {
            if(entering) {ResetFeedback();dispatch.Reset();}
            CancelRestart();Selected=null;lastFull=double.NegativeInfinity;
            LastTarget=Goal=new[]{EmergencyCooling.First,EmergencyCooling.Second};
            Arm();
            bool one=false,two=false,ok=true;
            if(!assisting && !Guard.Fault.WaitOne(0)) {
                one=entering || EmergencyCooling.Due(now-lastWrite1,s.Fan1,Goal[0]);
                two=entering || EmergencyCooling.Due(now-lastWrite2,s.Fan2,Goal[1]);
                // Try both even if the first write throws. Never enter Auto.
                if(one)ok&=RequestMax(Backend.Fan1Id,Goal[0],ref lastWrite1);
                if(two)ok&=RequestMax(Backend.Fan2Id,Goal[1],ref lastWrite2);
                if(!ok || safety.Alarm)Guard.RequestBackup();
                else if(CanWrite())Guard.Progress(true);
            } else if(assisting && safety.Confirmations>=3 && !Guard.Stop.WaitOne(0)) {
                // Watchdog must independently confirm both fans before
                // returning control. Emergency cooling remains latched.
                Guard.Progress(false);Guard.Resume.Set();Guard.Wake.Set();
            }
            bool backup=Guard.Fault.WaitOne(0);
            bool confirmed=safety.Confirmed && ok;
            Note=(backup?"看护保护":"高温保护")+" · 目标 4500 / 4800 RPM · "+
                (safety.Alarm?"散热未确认，请停止高负载，仍停转或过热请关机检查":
                confirmed?"双扇已达保护转速，持续降温后恢复曲线":"等待双扇达到保护转速");
            if(entering || one || two || now-lastLog>=(confirmed?5:1)) {
                lastLog=now;
                Files.Log("EMERGENCY_MAX CPU="+s.Cpu+" GPU="+s.Gpu+" mode="+Mode+
                    " target=4500/4800 actual="+s.Fan1+"/"+s.Fan2+" verified="+confirmed+
                    " write="+(one?"1":"-")+"/"+(two?"2":"-")+" guard="+backup+" alarm="+safety.Alarm);
            }
        }
        void ApplySchedule(Snapshot sample,bool user) {
            if(!Active)return;
            var newMode=link.Choose(utcNow(),Config,sample,user);
            if(newMode==Mode)return;
            var old=Mode;Mode=newMode;table.Reset();
            if(!Schedule.Padded(old) || !Schedule.Padded(newMode))CancelRestart();
            ramps=new[]{new OptionalTransition(),new OptionalTransition()};
            // Keep both the temperature histories and the nonzero manual latch.
            Files.Log("MODE_SWITCH from="+old+" to="+newMode+" day="+Config.Day+
                " reason="+(link.Reason??"clock")+" no release");
        }
        internal bool CanSampleTach {
            get {
                double age=seconds()-lastFull;
                return Active && !Emergency && LastTarget!=null && (!IsTransition || Restarting) &&
                    age>=0 && age<0.9 && (Config.Version==2?!link.DayChanged(utcNow()):Schedule.Pick(utcNow(),Config)==Mode);
            }
        }
        internal void InspectTach(TachReading t) {
            if(!CanSampleTach || !Guard.Alive || !Guard.Lock(0))return;
            try {
                // Never acquire control or extend the heartbeat here.
                if(!CanSampleTach || Guard.Fault.WaitOne(0) || !Guard.Armed.WaitOne(0))return;
                double now=seconds();
                if(Restarting) {
                    // Measure the acoustic transition without advancing it.
                    observations.ObserveTach(now,t,LastTarget,Mode,false);return;
                }
                bool handoff=table.Observe(now,t.Platform,t.First,t.Second);
                deviation.ObserveTach(now,now-lastWrite1,now-lastWrite2,LastTarget,t,handoff);
                bool first=t.First==0 && deviation.Fan1Due;
                bool second=t.Second==0 && deviation.Fan2Due;
                observations.ObserveTach(now,t,LastTarget,Mode,first || second);
                if(!first && !second)return;
                var next=(int[])LastTarget.Clone();
                if(allowRestart && first)next[0]=restart1.Begin(now,Goal[0],0);
                if(allowRestart && second)next[1]=restart2.Begin(now,Goal[1],0);
                if(first){Send(Backend.Fan1Id,next[0]);lastWrite1=seconds();}
                if(second){Send(Backend.Fan2Id,next[1]);lastWrite2=seconds();}
                LastTarget=next;
                if(Restarting)observations.FollowRestart(now);
                deviation.Wrote(now,first,second,first,second);
                table.Reset();
                changedAt=now;lastLog=double.NegativeInfinity;
                Files.Log("RPM_REASSERT Target="+LastTarget[0]+"/"+LastTarget[1]+" mode="+Mode+
                    " Goal="+Goal[0]+"/"+Goal[1]+" restart="+Restarting+
                    " write="+(first?"1":"-")+"/"+(second?"2":"-")+
                    " reason="+(first?"zero":"-")+"/"+(second?"zero":"-")+
                    " before="+t.First+"/"+t.Second+" platform="+(t.Platform??"-")+" tachOnly=True tableHandoff="+handoff);
                Note=Schedule.Label(Mode)+(Restarting?" · 从最低非零指令逐步恢复":" · 已复核零回读并补发，等待转速恢复");
            } finally {Guard.Gate.ReleaseMutex();}
        }
        public void Tick(Snapshot s) {
            if(!Active)return;
            if(!Guard.Alive || Guard.Stop.WaitOne(0))throw new Exception("看护进程不可用或正在恢复。");
            if(!Guard.Lock(1000))throw new Exception("硬件接口忙。");
            try {
                if(!Active)return;
                double now=seconds();
                bool wasHot=safety.Active,assisting=Guard.Fault.WaitOne(0);
                if(safety.Update(now,s,assisting)) {
                    EmergencyTick(now,s,!wasHot,assisting);
                    return;
                }
                if(wasHot){dispatch.Reset();ResetFeedback();Files.Log("EMERGENCY_CLEAR mode="+Mode);}
                ApplySchedule(s,userStart);userStart=false;
                if(!CanWrite())throw new IOException("正在核实接管状态。");
                Selected=dispatch.Visit(s,Mode,now);
                Goal=(int[])Selected.Target.Clone();
                bool initial=LastTarget==null;
                int seed1=initial?Math.Max(1500,Math.Min(4500,FanPlan.Round(s.Fan1))):LastTarget[0];
                int seed2=initial?Math.Max(1900,Math.Min(4800,FanPlan.Round(s.Fan2))):LastTarget[1];
                int[] target={ramps[0].Next(now,seed1,Goal[0],Selected.Transition),
                              ramps[1].Next(now,seed2,Goal[1],Selected.Transition)};
                allowRestart=SafeToRamp(s);
                target[0]=restart1.Step(now,target[0],s.Fan1,allowRestart);
                target[1]=restart2.Step(now,target[1],s.Fan2,allowRestart);
                if(target[0]<1500 || target[0]>4500 || target[1]<1900 || target[1]>4800 ||
                   target[0]%100!=0 || target[1]%100!=0)throw new InvalidDataException("无效目标，取消接管。");
                // Repeated manual commands can reset the EC's compensated PWM.
                // Only log a platform change. A stable tach reading never
                // licenses another write to the same fan at the same target.
                string oldPlatform=platform.Stable;
                bool modeChanged=platform.Updated(s.PlatformMode,now);
                if(modeChanged)Files.Log("PLATFORM_CHANGE from="+oldPlatform+" to="+platform.Stable+
                    " mode="+Mode+" feedback="+s.Fan1+"/"+s.Fan2+" observe only");
                bool handoff=false;
                if(initial || IsTransition || s.Cpu>=95 || s.Gpu>=80)table.Reset();
                else handoff=table.Observe(now,s.PlatformMode,s.Fan1,s.Fan2);
                if(!initial)deviation.Observe(now,now-lastWrite1,now-lastWrite2,
                    LastTarget[0],LastTarget[1],s.Fan1,s.Fan2,handoff);
                bool change1=initial || target[0]!=LastTarget[0];
                bool change2=initial || target[1]!=LastTarget[1];
                bool repair1=!change1 && deviation.Fan1Due;
                bool repair2=!change2 && deviation.Fan2Due;
                bool first=change1 || repair1,second=change2 || repair2;
                bool force=repair1 || repair2;
                observations.Observe(now,s,LastTarget,Mode,modeChanged,force);
                if(allowRestart) {
                    if((initial && s.Fan1<Goal[0]) || (repair1 && s.Fan1==0 && !restart1.Active))
                        target[0]=restart1.Begin(now,Goal[0],s.Fan1);
                    if((initial && s.Fan2<Goal[1]) || (repair2 && s.Fan2==0 && !restart2.Active))
                        target[1]=restart2.Begin(now,Goal[1],s.Fan2);
                    if((initial || force) && Restarting)observations.FollowRestart(now);
                }
                if(first || second) {
                    Arm();
                    // Hold the common WMI gate for both targets. Zero is never
                    // a valid per-fan target; either zero releases both fans.
                    if(first){Send(Backend.Fan1Id,target[0]);lastWrite1=seconds();}
                    if(second){Send(Backend.Fan2Id,target[1]);lastWrite2=seconds();}
                    LastTarget=target;
                    string cause=(repair1?deviation.Reason1:"-")+"/"+(repair2?deviation.Reason2:"-");
                    deviation.Wrote(now,first,second,repair1,repair2);
                    table.Reset();
                    changedAt=now;lastLog=double.NegativeInfinity;
                    Files.Log((force?"RPM_REASSERT ":"")+
                        "Target="+target[0]+"/"+target[1]+" CPU="+s.Cpu+" GPU="+s.Gpu+
                        " Goal="+Goal[0]+"/"+Goal[1]+" mode="+Mode+" slots="+Selected.Bank.Slots(0)+
                        " trigger="+(Selected.Trigger??"-")+" transition="+Selected.Transition+
                        " write="+(first?"1":"-")+"/"+(second?"2":"-")+" reason="+cause+
                        " before="+s.Fan1+"/"+s.Fan2+" platform="+(s.PlatformMode??"-")+
                        (force?" tableHandoff="+handoff:"")+(Restarting?" restart=True":""));
                } else if(now-lastLog>=30) {
                    int d1=s.Fan1-target[0],d2=s.Fan2-target[1];
                    lastLog=now;
                    Files.Log("RPM_FEEDBACK Target="+target[0]+"/"+target[1]+" Actual="+s.Fan1+"/"+s.Fan2+
                        " Delta="+d1+"/"+d2+" Age="+(now-changedAt).ToString("F1")+
                        " CPU="+s.Cpu+" GPU="+s.Gpu+" mode="+Mode);
                }
                lastFull=s.Cpu>=95 || s.Gpu>=80?double.NegativeInfinity:now;
                Note=Schedule.Label(Mode)+" · "+Selected.Describe()+
                    (IsTransition?(Restarting?" · 平滑恢复至 ":" · 过渡至 ")+Goal[0]+"/"+Goal[1]+" RPM":"")+
                    (force?" · 已补发"+(repair1 && repair2?"双扇":repair1?"扇 1":"扇 2")+"指令，等待回读":
                    s.Fan1==0 || s.Fan2==0?" · 转速回读为零，正在复核":"");
                if(CanWrite())Guard.Progress(true);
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
