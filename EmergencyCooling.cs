using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ThinkBookFanCurve {
    // This interface deliberately excludes NVML, the board reader and the UI.
    public interface ISafetyDevice : IDisposable {
        int Read(uint id);
        void Write(uint id,int rpm);
        void Auto();
    }

    // All clocks here are monotonic. Full speed is a request. A successful
    // method return is never counted as fan motion.
    internal sealed class EmergencyCooling {
        internal const int First=4500,Second=4800;
        internal const int TimeoutMs=3000;
        internal bool Active {get;private set;}
        internal bool Alarm {get;private set;}
        internal int Confirmations {get;private set;}
        internal bool Confirmed {get{return Confirmations>=2;}}
        double weakAt=double.NaN,weakLast=double.NaN;
        double last=double.NaN,cool=double.NaN,healthy=double.NaN,under=double.NaN,stopped=double.NaN;
        internal static bool Near(int rpm,int target){return rpm>=target-300 && rpm<=6500;}
        internal static bool Near(Snapshot s){return Near(s.Fan1,First) && Near(s.Fan2,Second);}
        static bool HotBoard(Snapshot s,ThermalInput input,int limit) {
            var b=s.Board;int i=(int)input;
            return b!=null && b.Age[i]>=0 && b.Age[i]<=3 && b.Values[i]>=limit &&
                BoardCache.Plausible(i,b.Values[i].Value);
        }
        internal static bool CriticalCpu(int value){return value>=95 && value<=110;}
        internal static bool CriticalGpu(int value){return value>=80 && value<=105;}
        internal static bool Hot(Snapshot s) {
            return CriticalCpu(s.Cpu) || CriticalGpu(s.Gpu) || HotBoard(s,ThermalInput.Processor,100) ||
                HotBoard(s,ThermalInput.Sktc,83) || HotBoard(s,ThermalInput.Nvidia,83);
        }
        internal void Reset() {
            Active=Alarm=false;Confirmations=0;
            last=cool=healthy=under=stopped=weakAt=weakLast=double.NaN;
        }
        internal void Interrupt() {
            Active=true;cool=healthy=double.NaN;Confirmations=0;
        }
        internal bool Update(double now,Snapshot s,bool assisting) {
            bool hot=Hot(s);
            // At elevated temperatures, two consecutive full samples of a
            // stalled rotor must bypass the normal acoustic repair backoff.
            if(!Active && !hot && !assisting) {
                bool weak=(s.Cpu>=85 || s.Gpu>=75) && (s.Fan1<1000 || s.Fan2<1000);
                if(!weak || now<weakLast || now-weakLast>2.5)weakAt=double.NaN;
                weakLast=now;
                if(!weak)return false;
                if(double.IsNaN(weakAt))weakAt=now;
                if(now-weakAt<0.7)return false;
            }
            if(!Active || now<last || now-last>2.5)Interrupt();
            last=now;
            if(Near(s)) {
                if(double.IsNaN(healthy) || now-healthy>=0.7) {
                    healthy=now;Confirmations=Math.Min(3,Confirmations+1);
                }
                under=stopped=double.NaN;
                if(Confirmed)Alarm=false;
            } else {
                Confirmations=0;healthy=double.NaN;
                if(double.IsNaN(under))under=now;
                if(s.Fan1>=1000 && s.Fan2>=1000)stopped=double.NaN;
                else if(double.IsNaN(stopped))stopped=now;
                if(now-under>=8 || now-stopped>=3)Alarm=true;
            }
            // Missing samples, an unconfirmed tach or a new excursion break
            // the entire cool streak. Never downgrade on a single cool sample.
            if(!assisting && !hot && Near(s) && s.Cpu<79 && s.Gpu<71) {
                if(double.IsNaN(cool))cool=now;
                if(now-cool>=30)Reset();
            } else cool=double.NaN;
            return Active;
        }
        internal static bool Due(double elapsed,int actual,int target) {
            if(Near(actual,target))return false;
            return elapsed>=(actual>=0 && actual<1000?1:3);
        }
        internal static bool Online() {
            try{return SystemInformation.PowerStatus.PowerLineStatus==PowerLineStatus.Online;}
            catch{return false;}
        }
    }

    // IO in one WMI call must not delay the other fan, the heartbeat timer,
    // the policy restore, or the stop signal. At most one outstanding read
    // and one outstanding nonzero write per fan, only during a rescue.
    internal sealed class SafetyChannel {
        sealed class Sample {
            internal readonly long At;
            internal readonly int Rpm;
            internal Sample(int value,long start){Rpm=value;At=start;}
        }
        readonly uint id;
        readonly int max;
        readonly Guard guard;
        readonly Func<ISafetyDevice> connect;
        readonly Func<bool> permitted;
        volatile Sample sample;
        volatile bool failed;
        long completed;
        Thread reader,writer;
        double readAt=double.NegativeInfinity,writeAt=double.NegativeInfinity;
        internal SafetyChannel(Guard g,uint fan,int rpm,Func<ISafetyDevice> open,Func<bool> allowed) {
            guard=g;id=fan;max=rpm;connect=open;permitted=allowed;
        }
        internal int Actual {
            get {
                var s=sample;
                if(s==null || s.At<=Interlocked.Read(ref completed) ||
                   Stopwatch.GetTimestamp()-s.At>2.5*Stopwatch.Frequency)return -1;
                return s.Rpm;
            }
        }
        internal bool Writing {get{return writer!=null && writer.IsAlive;}}
        internal bool Verified {get{return !Writing && EmergencyCooling.Near(Actual,max);}}
        static Thread Start(ThreadStart action,string name) {
            var t=new Thread(action){IsBackground=true,Name=name};t.Start();return t;
        }
        void Read() {
            long start=Stopwatch.GetTimestamp();
            try {
                using(var io=connect()) {
                    int rpm=io.Read(id);
                    sample=new Sample(rpm<0 || rpm>6500?-1:rpm,start);
                }
            }catch{sample=new Sample(-1,start);}
        }
        void Write() {
            try {
                using(var io=connect()) {
                    // Prefer serial execution. A hung lower-priority owner can
                    // hold the normal mutex indefinitely. Fault fences it out
                    // before this bounded, maximum-only exception to the gate.
                    bool locked=guard.Lock(150);
                    try {
                        if(!permitted())return;
                        try {io.Write(id,max);}
                        finally {Interlocked.Exchange(ref completed,Stopwatch.GetTimestamp());}
                        failed=false;
                        Files.Log("WATCHDOG_MAX fan="+(id==Backend.Fan1Id?1:2)+" request="+max+" gate="+locked);
                    } finally {if(locked)guard.Gate.ReleaseMutex();}
                }
            }catch(Exception e) {
                failed=true;Files.Log("WATCHDOG_IO fan="+(id==Backend.Fan1Id?1:2)+" error="+e.GetType().Name);
            }
        }
        internal void Tick(double now) {
            // A slow WMI invocation can consume the entire retry period.
            // Give feedback a chance to arrive after the call completes.
            double elapsed=now-writeAt;
            long done=Interlocked.Read(ref completed);
            if(done>0)elapsed=Math.Min(elapsed,(Stopwatch.GetTimestamp()-done)/(double)Stopwatch.Frequency);
            if(!Writing && (double.IsNegativeInfinity(writeAt) || (!Verified && (failed?
                elapsed>=1:EmergencyCooling.Due(elapsed,Actual,max))))) {
                writeAt=now;writer=Start(Write,"Emergency fan request");
            }
            if(!Writing && (reader==null || !reader.IsAlive) && now-readAt>=0.7) {
                readAt=now;reader=Start(Read,"Independent fan feedback");
            }
        }
    }

    internal sealed class SafetyWatch {
        readonly Guard g;
        readonly Func<ISafetyDevice> connect;
        readonly Func<bool> online,exited;
        readonly Action warn;
        readonly Stopwatch clock=Stopwatch.StartNew();
        SafetyChannel first,second;
        double since,lastLog,weak;
        bool warned,provisional,unexpected;
        double releasing=double.NaN;
        internal SafetyWatch(Guard guard,Func<ISafetyDevice> open,Func<bool> ac,Func<bool> gone,Action alert) {
            g=guard;connect=open;online=ac;exited=gone;warn=alert;
        }
        [DllImport("wtsapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool WTSSendMessageW(IntPtr local,int session,string title,int titleBytes,
            string message,int messageBytes,uint style,uint timeout,out uint result,bool wait);
        internal static void Warn() {
            // Local, asynchronous and independent of the main window. Never
            // wait for a button press in a thermal or power recovery path.
            const string title="Fan · 散热告警";
            const string message="无法确认双扇散热。请立即停止高负载任务。若风扇仍停转或机身过热，请正常关机并检查散热。";
            try {
                uint result;
                using(var me=Process.GetCurrentProcess())
                    if(WTSSendMessageW(IntPtr.Zero,me.SessionId,title,title.Length*2,
                        message,message.Length*2,0x30,120,out result,false))return;
            }catch{}
            var t=new Thread(()=> {
                try{MessageBox.Show(message,title,MessageBoxButtons.OK,MessageBoxIcon.Warning);}catch{}
            }){IsBackground=true,Name="Fan cooling warning"};
            t.Start();
        }
        void Alert() {
            if(warned)return;
            warned=true;Files.Log("WATCHDOG_ALERT cooling unconfirmed");
            if(warn!=null)warn();
        }
        bool Allowed() {
            return g.Armed.WaitOne(0) && g.Fault.WaitOne(0) && !g.Stop.WaitOne(0) &&
                !exited() && online() && !g.Stop.WaitOne(0);
        }
        bool Writing {get{return first!=null && (first.Writing || second.Writing);}}
        void Assist(double now) {
            if(first==null) {
                g.Fault.Set();
                since=weak=now;lastLog=double.NegativeInfinity;warned=false;
                first=new SafetyChannel(g,Backend.Fan1Id,EmergencyCooling.First,connect,Allowed);
                second=new SafetyChannel(g,Backend.Fan2Id,EmergencyCooling.Second,connect,Allowed);
                Files.Log("WATCHDOG_ASSIST ageMs="+g.AgeMs+" target=4500/4800");
            }
            first.Tick(now);second.Tick(now);
            bool verified=first.Verified && second.Verified;
            if(verified) {
                weak=now;g.PolicyBeat.Set();
                // Only new, complete and near-target main-loop samples can
                // acknowledge a rescue. A timer or a tach-only poll cannot.
                // The UI posts Resume while it still holds the mutex. Do
                // not consume that auto-reset signal until we own the gate.
                if(g.AgeMs<1500 && g.Lock(0)) {
                    try {
                        if(g.Resume.WaitOne(0) && Allowed() && first.Verified && second.Verified && g.AgeMs<1500) {
                            Files.Log("WATCHDOG_RETURN verified="+first.Actual+"/"+second.Actual);
                            first=second=null;g.Fault.Reset();return;
                        }
                    } finally {g.Gate.ReleaseMutex();}
                }
            } else {
                g.Resume.Reset();
                if(now-weak>=8 || (now-weak>=3 && (first.Actual==0 || second.Actual==0)))Alert();
            }
            if(now-lastLog>=(verified?5:1)) {
                lastLog=now;
                Files.Log("WATCHDOG_RPM actual="+first.Actual+"/"+second.Actual+
                    " verified="+verified+" elapsed="+(int)(now-since));
            }
        }
        // Only an unexpected exit needs post-release diagnostics. Respect
        // a manual stop and never restart manual control without its owner.
        sealed class Handoff {
            internal int Cpu=-1,Gpu=-1,A=-1,B=-1;
            static int Get(ISafetyDevice device,uint id,int min,int max) {
                try{int value=device.Read(id);return value>=min && value<=max?value:-1;}
                catch{return -1;}
            }
            internal bool Safe(Func<ISafetyDevice> open) {
                var thread=new Thread(()=>{
                    try {
                        using(var io=open()) {
                            A=Get(io,Backend.Fan1Id,0,6500);B=Get(io,Backend.Fan2Id,0,6500);
                            Cpu=Get(io,Backend.CpuId,10,110);Gpu=Get(io,0x05050000,10,125);
                        }
                    }catch{}
                }){IsBackground=true,Name="Read-only automatic cooling check"};
                thread.Start();
                if(!thread.Join(1300))return false;
                Files.Log("WATCHDOG_HANDOFF cpu="+Cpu+" sktc="+Gpu+" actual="+A+"/"+B);
                return (A>=1000 && B>=1000) || (Cpu>=10 && Cpu<85 && Gpu>=10 && Gpu<75 && Gpu!=35);
            }
        }
        bool VerifyHandoff() {
            if(!unexpected || !online())return true;
            for(int i=0;i<2;i++) {
                Thread.Sleep(i==0?450:850);
                if(!online() || new Handoff().Safe(connect))return true;
            }
            Alert();Files.Log("WATCHDOG_HANDOFF unconfirmed; recovery record retained");
            return false;
        }
        // Auto is reserved for genuine loss of the owner, explicit release,
        // sleep or DC/uncertain power. No emergency heartbeat sends zero.
        bool Release() {
            g.Stop.Set();
            if(!g.Armed.WaitOne(0))return true;
            if(double.IsNaN(releasing))releasing=clock.Elapsed.TotalSeconds;
            bool locked=g.Lock(300);
            try {
                if(!locked || Writing) {
                    double age=clock.Elapsed.TotalSeconds-releasing;
                    if(age>=4)Alert();
                    // A blocked setter may finish after an unplug. Request
                    // Auto once, then retain ownership metadata until the
                    // outstanding setter drains and Auto is sent again.
                    if(provisional || age<0.3)return false;
                }
                if(!g.Armed.WaitOne(0))return true;
                if(!Files.Owns(g.EventBase)) {
                    Files.Log("WATCHDOG_RELEASE skipped superseded session");return true;
                }
                using(var io=connect())io.Auto();
                // A late in-flight nonzero write must be followed by a final
                // release. Do not delete the recovery record before it drains.
                if(!locked || Writing){provisional=true;Files.Log("WATCHDOG_RELEASE pending in-flight write");return false;}
                Files.Log("WATCHDOG_RELEASE firmware request sent");
                if(VerifyHandoff() && Files.Owns(g.EventBase))Files.Clear();
                g.Armed.Reset();
                return true;
            } catch(Exception ex) {
                Files.Log("WATCHDOG_RELEASE failed "+ex.GetType().Name);Alert();return false;
            } finally {if(locked)g.Gate.ReleaseMutex();}
        }
        internal void Run(WaitHandle parentExited) {
            var waits=new WaitHandle[]{g.Stop,parentExited,g.Pulse,g.Wake};
            g.Ready.Set();
            while(true) {
                bool armed=g.Armed.WaitOne(0);
                if(g.Stop.WaitOne(0) || exited() || (armed && !online())) {
                    if(!g.Stop.WaitOne(0) && exited() && armed)unexpected=true;
                    if(Release())return;
                    Thread.Sleep(800);continue;
                }
                if(armed && (g.Fault.WaitOne(0) || g.AgeMs>=EmergencyCooling.TimeoutMs))
                    Assist(clock.Elapsed.TotalSeconds);
                int interval=armed?(first!=null?100:Math.Min(250,Math.Max(1,EmergencyCooling.TimeoutMs-g.AgeMs))):250;
                WaitHandle.WaitAny(waits,interval);
            }
        }
    }
}
