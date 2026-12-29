using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Forms;
using ThinkBookFanCurve;

// No live sensors, power-plan changes or hardware writes. The child shares
// only a random test namespace with the simulated control process.
internal static class SafetyTests {
    const string Prefix=@"Local\FanSafetyTests.";
    static void Check(bool condition,string message) {
        if(!condition)throw new InvalidOperationException("Safety regression: "+message);
    }
    sealed class Sim : IFanHardware,ISafetyDevice {
        public int A,B,Releases;
        public bool FailOne;
        internal Func<bool> Stalled;
        internal Action<uint> OnWrite;
        internal Action OnAuto;
        public void PauseGpu(){}
        public void Dispose(){}
        public Snapshot ReadSnapshot(){throw new InvalidOperationException();}
        public int Read(uint id) {
            if(id==Backend.CpuId)return 100;
            if(id==0x05050000)return 87;
            if(Stalled!=null && Stalled())return 0;
            return id==Backend.Fan1Id?4500:4800;
        }
        public void Auto(){Releases++;if(OnAuto!=null)OnAuto();}
        public void Write(uint id,int value) {
            if(id==Backend.Fan1Id) {
                A++;if(FailOne)throw new IOException("Synthetic fan failure");
                Check(value==4500,"first fan below maximum");
            } else {B++;Check(id==Backend.Fan2Id && value==4800,"second fan below maximum");}
            if(OnWrite!=null)OnWrite(id);
        }
    }
    static string NewKey(){return Prefix+Guid.NewGuid().ToString("N");}
    static Snapshot Sample(int cpu,int gpu,int a=0,int b=0) {
        return new Snapshot{Cpu=cpu,Gpu=gpu,Fan1=a,Fan2=b,At=new DateTime(2000,1,1,12,0,0)};
    }
    static FanPlan Plan(string mode) {
        var p=FanPlan.New();p.Version=2;p.Day=mode;
        if(mode=="custom")p.Override=new CustomOptions{Gpu=65,First=2200,Second=2200,Seconds=600,ForcedSeconds=600};
        return p;
    }
    static void Profiles() {
        foreach(var mode in Schedule.Keys)foreach(var onset in new[]{Sample(100,64),Sample(74,89),Sample(95,45),Sample(46,80)}) {
            string key=NewKey();double now=0;
            using(var g=new Guard(key,key+".gate")) {
                var hw=new Sim();g.Child=Process.GetCurrentProcess();
                using(var c=new Controller(hw,g,()=>now,()=>new DateTimeOffset(2000,1,1,12,0,0,TimeSpan.FromHours(8)))) {
                    c.Enable(Plan(mode));c.Tick(onset);
                    Check(c.Emergency && !c.Restarting && c.Goal[0]==4500 && c.Goal[1]==4800 &&
                        hw.A==1 && hw.B==1 && g.Armed.WaitOne(0) && File.Exists(Files.Marker),"hot start "+mode);
                    now=0.1;c.Tick(onset);Check(hw.A==1 && hw.B==1,"duplicate maximum");
                    now=1.2;c.Tick(Sample(98,87,0,4800));
                    Check(hw.A==2 && hw.B==1,"independent zero repair");
                    for(int i=2;i<=20;i++){now=i;c.Tick(Sample(98,87,4500,4800));}
                    Check(hw.A==2 && hw.B==1 && !c.CoolingAlarm,"rewrote healthy fans");
                    for(int i=21;i<=48;i++){now=i;c.Tick(Sample(60,50,4500,4800));}
                    now=49;c.Tick(Sample(60,50,4500,0));
                    now=50;c.Tick(Sample(60,50,4500,4800));
                    now=99;c.Tick(Sample(60,50,4500,4800));
                    Check(hw.B==2 && c.Emergency && hw.Releases==0,"timer gap or tach loss demoted protection");
                    c.Restore();Check(hw.Releases==1 && !File.Exists(Files.Marker),"explicit release");
                }
            }
        }
        var critical=new EmergencyCooling();
        var s=Sample(70,65,4500,4800);s.Board=new BoardFrame();
        s.Board.Values[0]=84;s.Board.Age[0]=4;
        Check(!critical.Update(0,s,false),"stale backup temperature");
        s.Board.Age[0]=1;Check(critical.Update(1,s,false),"fresh hot board");
        s.Board=null;
        for(int i=2;i<32;i++)Check(critical.Update(i,s,false),"early cooldown release");
        Check(!critical.Update(32,s,false),"stuck after verified cooling");
        var elevated=new EmergencyCooling();
        Check(!elevated.Update(0,Sample(88,73,0,3100),false),"single weak sample");
        Check(!elevated.Update(1,Sample(88,73,2700,3100),false),"isolated zero");
        Check(!elevated.Update(2,Sample(88,73,500,3100),false),"first weak sample");
        Check(elevated.Update(3,Sample(88,73,0,3100),false),"missed hot stall");
        var hot=Sample(100,64,0,0);
        Check(critical.Update(33,hot,false),"lost heat");
        for(int i=34;i<=36;i++)critical.Update(i,hot,false);
        Check(critical.Alarm,"sustained stop unannounced");
        Console.WriteLine("PASS: 7 modes x 4 onsets, dual zero, dropout, oscillation, cooldown, 600 s custom transition bypass.");
    }
    static void Failure() {
        int calls=0;
        Backend.Submit(()=>{calls++;return null;});
        var response=new MemoryStream();
        Backend.Submit(()=>{calls++;return response;});
        Check(calls==2 && !response.CanWrite,"command retried on null or optional response leaked");
        try {
            Backend.Submit(()=>{throw new IOException("simulated transport failure");});
            throw new Exception("ignored WMI exception");
        }catch(IOException){}
        string previous=NewKey(),current=NewKey();
        using(var session=new Guard(current,current+".gate")) {
            session.Child=Process.GetCurrentProcess();
            var fans=new Sim();
            using(var controller=new Controller(fans,session,()=>0,()=>DateTimeOffset.UtcNow)) {
                Files.Mark(previous);
                controller.Enable(Plan("geek"),false,true);
                controller.ClaimRecovery();
                Check(session.Armed.WaitOne(0) && !session.Fault.WaitOne(0) && Files.Owns(current) &&
                    !Files.Owns(previous) && fans.A+fans.B+fans.Releases==0,"unsafe stale marker takeover");
                controller.Tick(Sample(100,84,0,0));
                Check(fans.A==1 && fans.B==1 && fans.Releases==0,"failed to protect reclaimed owner");
            }
        }
        Console.WriteLine("PASS: optional WMI response, exception propagation and protected restart without blind writes.");
        bool alarm=false;
        try {
            Backend.Collect(id=>100,()=>{
                Check(alarm,"CPU alarm waited on NVIDIA");throw new TimeoutException();
            },()=>alarm=true);
            throw new Exception("accepted a missing GPU reading");
        }catch(TimeoutException){}
        alarm=false;
        try {
            Backend.Collect(id=>{
                if(id==Backend.CpuId)return 65;
                Check(alarm,"GPU alarm waited on tach");throw new IOException();
            },()=>85,()=>alarm=true);
            throw new Exception("accepted a missing tach");
        }catch(IOException){}
        Check(new FeedbackWindow().Add(Sample(100,64,0,0)).Contains("零"),"zero was displayed as stable");
        Console.WriteLine("PASS: CPU signal precedes blocked GPU, GPU signal precedes blocked tach, zero is visible.");
        string key=NewKey();double now=0;
        using(var g=new Guard(key,key+".gate")) {
            var hw=new Sim {FailOne=true};g.Child=Process.GetCurrentProcess();
            using(var c=new Controller(hw,g,()=>now,()=>DateTimeOffset.UtcNow)) {
                c.Enable(Plan("quiet"));c.Tick(Sample(100,62));
                Check(hw.A==1 && hw.B==1 && g.Fault.WaitOne(0) && hw.Releases==0,"fan 1 blocked fan 2");
                c.Protect();
                for(int i=1;i<=6;i++){now=i;c.Tick(Sample(60,40));}
                Check(hw.A==1 && hw.B==1 && hw.Releases==0 && !g.Resume.WaitOne(0),"competing with watchdog");
                now=7;c.Tick(Sample(60,50,4500,4800));
                now=8;c.Tick(Sample(60,50,4500,4800));Check(!g.Resume.WaitOne(0),"returned early");
                now=9;c.Tick(Sample(60,50,4500,4800));Check(g.Resume.WaitOne(0),"not eligible for return");
                Check(c.Emergency && File.Exists(Files.Marker),"dropped recovery metadata");
            }
        }
        Console.WriteLine("PASS: partial write failure, handover fence and verified recovery.");
    }
    internal static void CheckForm(MainForm form) {
        var flags=BindingFlags.NonPublic|BindingFlags.Instance;
        Func<string,object> get=key=>typeof(MainForm).GetField(key,flags).GetValue(form);
        Action<string,object> set=(key,value)=>typeof(MainForm).GetField(key,flags).SetValue(form,value);
        Check(get("controller")==null && get("guard")==null,"fixture attached to real hardware");
        var name=NewKey();
        using(var g=new Guard(name,name+".gate")) {
            g.Child=Process.GetCurrentProcess();
            var hw=new Sim();
            using(var c=new Controller(hw,g,()=>0,()=>DateTimeOffset.UtcNow)) {
                set("controller",c);set("guard",g);
                try {
                    c.Enable(Plan("quiet"));
                    var first=Sample(101,85,0,0);c.Tick(first);
                    typeof(MainForm).GetMethod("ShowSnapshot",flags).Invoke(form,new object[]{first});
                    var label=(Label)get("targetText");
                    Check(label.Text.Contains("4500 / 4800") && label.Text.Contains("零"),"UI omitted actual stop");
                    typeof(MainForm).GetMethod("HandleSensorFailure",flags).Invoke(form,
                        new object[]{new TimeoutException("Synthetic sensor failure")});
                    var retry=(GpuRecovery)get("gpuRecovery");
                    Check(retry.Waiting && retry.ResumeRequested && g.Fault.WaitOne(0) &&
                        g.Armed.WaitOne(0) && hw.Releases==0 && label.Text.Contains("4500 / 4800"),
                        "UI timeout lost active protection");
                    typeof(Button).GetMethod("OnClick",flags).Invoke(get("stop"),new object[]{EventArgs.Empty});
                    Check(!retry.Waiting && !c.Active && hw.Releases==1 && !g.Armed.WaitOne(0),
                        "explicit stop during emergency");
                    Console.WriteLine("PASS: UI shows zero and requested RPM separately, timeout retains ownership, explicit stop works.");
                }finally{set("controller",null);set("guard",null);}
            }
        }
    }
    static EventWaitHandle Event(string key,string type) {
        return new EventWaitHandle(false,EventResetMode.ManualReset,key+"."+type);
    }
    static void DelayedWrite() {
        string key=NewKey();var hw=new Sim();
        using(var g=new Guard(key,key+".gate"))
        using(var started=new ManualResetEvent(false))
        using(var finish=new ManualResetEvent(false)) {
            hw.OnWrite=id=>{started.Set();finish.WaitOne(2000);};
            var channel=new SafetyChannel(g,Backend.Fan1Id,4500,()=>hw,()=>true);
            channel.Tick(0);
            try {
                Check(started.WaitOne(1500),"delayed write absent");
                channel.Tick(6);
                Check(!channel.Verified && hw.A==1,"blocked write counted as motion");
            }finally{finish.Set();}
            Check(SpinWait.SpinUntil(()=>!channel.Writing,1500),"delayed write did not drain");
            channel.Tick(6.1);
            Check(SpinWait.SpinUntil(()=>channel.Verified,1500) && hw.A==1,"retry displaced first post-write read");
        }
    }
    internal static int Child(string key) {
        Guid test;
        if(!key.StartsWith(Prefix,StringComparison.Ordinal) ||
           !Guid.TryParseExact(key.Substring(Prefix.Length),"N",out test))return 2;
        using(var g=new Guard(key,key+".gate"))
        using(var one=Event(key,"first"))
        using(var two=Event(key,"second"))
        using(var proceed=Event(key,"proceed"))
        using(var auto=Event(key,"auto"))
        using(var dc=Event(key,"dc"))
        using(var stalled=Event(key,"stalled"))
        using(var alert=Event(key,"alert"))
        using(var late=Event(key,"late"))
        using(var gone=Event(key,"gone")) {
            var hw=new Sim {Stalled=()=>stalled.WaitOne(0)};
            hw.OnWrite=id=>{
                if(id==Backend.Fan1Id) {
                    one.Set();proceed.WaitOne(5000);
                } else two.Set();
            };
            hw.OnAuto=()=>auto.Set();
            var time=Stopwatch.StartNew();
            new SafetyWatch(g,()=>hw,()=>!dc.WaitOne(0),()=>gone.WaitOne(0) || time.ElapsedMilliseconds>20000,()=>alert.Set()).Run(gone);
            return hw.Releases==(late.WaitOne(0)?2:1)?0:3;
        }
    }
    static void ProcessTest(string reason) {
        string key=NewKey();
        using(var g=new Guard(key,key+".gate"))
        using(var one=Event(key,"first"))
        using(var two=Event(key,"second"))
        using(var proceed=Event(key,"proceed"))
        using(var auto=Event(key,"auto"))
        using(var dc=Event(key,"dc"))
        using(var stalled=Event(key,"stalled"))
        using(var alert=Event(key,"alert"))
        using(var late=Event(key,"late"))
        using(var gone=Event(key,"gone")) {
            g.Child=Process.Start(new ProcessStartInfo(typeof(SafetyTests).Assembly.Location,
                "--mock-safety "+key){UseShellExecute=false,CreateNoWindow=true});
            try {
                Check(g.Ready.WaitOne(4000),"watchdog handshake");
                // Even if the initial pulse has already been consumed, arm
                // alone must start a real timeout.
                Files.Mark(key);g.Progress(false);g.Pulse.Reset();g.Armed.Set();
                if(reason!="timeout")g.Wake.Set();
                if(reason=="timeout") {
                    Check(g.Lock(500),"simulated busy main gate");
                    try {
                        // Deliberately leave the owner idle with the mutex held.
                        var timer=Stopwatch.StartNew();
                        Check(!one.WaitOne(1700) && !two.WaitOne(0),"premature rescue");
                        Check(two.WaitOne(4000) && one.WaitOne(1500),"unresponsive gate or stuck first fan blocked guard");
                        Check(g.Fault.WaitOne(0) && !auto.WaitOne(0) && File.Exists(Files.Marker),"false auto handoff on stall");
                        Console.WriteLine("PASS: independent process requested both maxima after {0} ms with main gate held and fan 1 blocked.",timer.ElapsedMilliseconds);
                    } finally {g.Gate.ReleaseMutex();proceed.Set();}
                    Check(!SpinWait.SpinUntil(()=>!g.Fault.WaitOne(0),300),"unverified handback");
                    Check(g.PolicyBeat.WaitOne(2500),"no independent post-write feedback");
                    Check(g.Lock(500),"simulated resume gate");
                    try {
                        g.Progress(false);g.Resume.Set();g.Wake.Set();
                        Thread.Sleep(350);
                        Check(g.Fault.WaitOne(0),"handback bypassed the gate");
                    } finally {g.Gate.ReleaseMutex();}
                    Check(SpinWait.SpinUntil(()=>!g.Fault.WaitOne(0),1100),"single resume signal lost at gate");
                    g.Stop.Set();
                } else if(reason=="battery") {
                    proceed.Set();g.RequestBackup();Check(two.WaitOne(2000),"explicit sensor failure ignored");
                    dc.Set();g.Wake.Set();
                } else if(reason=="blocked-unplug") {
                    late.Set();g.RequestBackup();
                    Check(one.WaitOne(2000),"blocked write did not start");
                    dc.Set();g.Wake.Set();
                    Check(auto.WaitOne(2500) && File.Exists(Files.Marker),"late write not covered by provisional release");
                    proceed.Set();
                } else if(reason=="persistent-zero") {
                    stalled.Set();proceed.Set();g.RequestBackup();
                    Check(alert.WaitOne(5500) && g.Fault.WaitOne(0) && !auto.WaitOne(0),"persistent stop unannounced");
                    g.Stop.Set();
                } else {
                    if(reason=="failed-auto")stalled.Set();
                    gone.Set();
                }
                Check(g.Child.WaitForExit(6000) && g.Child.ExitCode==0 && auto.WaitOne(0) &&
                    !g.Armed.WaitOne(0),"no final auto on "+reason);
                if(reason=="failed-auto") {
                    Check(File.Exists(Files.Marker) && alert.WaitOne(0),"unconfirmed hot auto was reported safe");
                    Files.Clear(); // isolated test directory only
                } else Check(!File.Exists(Files.Marker),"marker retained on "+reason);
                if(reason=="exit" || reason=="failed-auto")Check(!one.WaitOne(0) && !two.WaitOne(0),"manual after exit");
            }finally {
                proceed.Set();g.Stop.Set();g.Child.WaitForExit(3000);
            }
        }
    }
    internal static void Run() {
        Profiles();Failure();DelayedWrite();
        ProcessTest("timeout");ProcessTest("battery");ProcessTest("exit");
        ProcessTest("blocked-unplug");ProcessTest("persistent-zero");ProcessTest("failed-auto");
        Console.WriteLine("PASS: delayed setter after unplug, alarm for stuck fans, unconfirmed OEM handoff retained.");
        Console.WriteLine("PASS: sensor timeout, battery during rescue, explicit stop, parent exit and recovery record.");
    }
}
