using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Diagnostics;
using System.Web.Script.Serialization;
using ThinkBookFanCurve;

internal static class SensorTests {
    static void Check(bool result,string why) {
        if(!result)throw new Exception("Sensor regression: "+why);
    }
    static byte[] Event(string name,string domain,string degrees) {
        return Encoding.Unicode.GetBytes(name+"\0"+domain+"\0TEMP\0"+degrees+"\0ESIF_DATA_TEMPERATURE\0");
    }
    static BoardFrame Frame(double? sk,double? gpu,double? rail,double? cpu) {
        var b=new BoardFrame();
        double?[] a={sk,gpu,rail,cpu};
        for(int i=0;i<4;i++){b.Values[i]=a[i];b.Age[i]=0;}
        return b;
    }
    static void CheckPublicCache() {
        var sensors=new BoardCache();
        int[] kinds={-1,14,14,14,14,14,14,8,8,7,9,0,1,44};
        for(int i=1;i<BoardFrame.Count;i++) {
            string name=i==11 || i==12?"TCPU":BoardFrame.Names[i];
            Check(IpfReader.Sensor(name,kinds[i])==i && IpfReader.Sensor(name,88)==-1,"IPF mapping "+i);
        }
        Check(IpfReader.Sensor("SKTC",14)<0 && IpfReader.Sensor("SEN4",0)<0 &&
            IpfReader.Sensor("TCPU(1)",0)<0,"nonexistent IPF bindings");
        string all="0,3262,3122,3352,3122,3212,3252,3142,3142,3310,3372,3382,3372,3222";
        string partial="1,3282,3132,3292"+new string(',',10);
        Check(!sensors.AcceptPublic(all,0,2,6.001) && !sensors.AcceptPublic(all,0,2,1),"late or future IPF data");
        Check(!sensors.AcceptPublic(all,1,2,3) && !sensors.AcceptPublic(all+",",0,2,3) &&
            !sensors.AcceptPublic(all.Replace("3310","?"),0,2,3) && !sensors.AcceptPublic(null,0,2,3),"damaged IPF frame");
        Check(sensors.Capture(5).ValidCount==0,"partial IPF frame leaked");
        Check(sensors.Accept(Event("SEN4","Other","75"),1,1,1),"setup ETW source");
        Check(sensors.AcceptPublic(all,0,2,3),"IPF all sensors");
        sensors.SetEc(47,2);
        var f=sensors.Capture(4);
        Check(f.ValidCount==14 && f.PublicCount==13 && f.HasControlInputs && f.Values[1]==53 && f.Values[2]==39 &&
            f.Values[3]==62 && f.Values[9]==57.8 && f.Age[1]==2 && f.SampleTime[1]==2,"deci-K conversion and age");
        Check(sensors.Capture(8).Values[3]==62 && sensors.Capture(8.01).Values[3]==null,"stale IPF returned older ETW");
        Check(sensors.Capture(47).Values[9]==57.8 && sensors.Capture(47.01).PublicCount==0,"display-only age");
        Check(sensors.AcceptPublic(partial,1,4,4.01),"IPF partial sample");
        var later=sensors.Capture(5);
        Check(later.Values[3]==56 && later.Values[1]==55 && later.Age[9]==3 && f.Values[3]==62,"partial refresh / earlier snapshot");
        Check(sensors.Accept(Event("SEN4","Other","67"),2,2,6),"new ETW event");
        Check(sensors.Capture(7).Values[3]==56 && sensors.Capture(10.01).Values[3]==67 &&
            !sensors.Capture(10.01).Direct[3],"event fallback");
        Check(sensors.AcceptPublic(partial.Replace("3292","2932"),1,12,12.1),"IPF placeholder response");
        Check(sensors.Capture(12.1).Rejected[3] && !sensors.Capture(12.1).Values[3].HasValue,"IPF CPU VR placeholder used");
        Check(sensors.AcceptPublic(partial,1,8,8.1) && !sensors.Capture(12.2).Values[3].HasValue,"out-of-order IPF sample");
        Check(sensors.AcceptPublic(partial,1,14,14.1) && sensors.Capture(14.1).Values[3]==56,"IPF recovery");
        var frame=sensors.Capture(14.5);frame.Age[3]=7;
        Check(!StepTable.Inputs(new Snapshot {Cpu=50,Gpu=40,Board=frame})[4].HasValue,"IPF deadline at point of use");
    }
    static void Parse() {
        Check(!OemTrace.Silent(89999,1,1000) && OemTrace.Silent(90001,1,1000),"DTT silence boundary");
        var monotone=new BoardCache();
        Check(monotone.Accept(Event("SEN2","Other","57.0"),10000,12500,12.5,1000),"raw QPC");
        Check(monotone.Capture(14).Age[1]==4 && monotone.Capture(14).Values[1]==57,"QPC clock conversion");
        Check(!monotone.Accept(Event("SEN2","Other","72.5"),11000,65000,65,1000),"late QPC");
        var store=new BoardCache();
        long t=DateTime.UtcNow.ToFileTimeUtc();
        long s=TimeSpan.TicksPerSecond;
        Check(store.Capture(0).ValidCount==0,"no initial values");
        store.SetEc(63,10);
        for(int i=1;i<BoardFrame.Count;i++){
            byte[] b=Event(BoardFrame.Names[i],BoardFrame.Domains[i],"42.7");
            Check(store.Accept(b,t,t+s,10),"supported input "+i);
        }
        var f=store.Capture(11);
        Check(f.ValidCount==14 && f.Values[0]==63 && f.Values[9]==42.7 && f.Age[9]==2,"field decode");
        Check(store.Capture(16).Values[0]==63 && !store.Capture(16.1).Values[0].HasValue,"EC expiry");
        Check(store.Capture(54).Values[1]==42.7 && !store.Capture(54.01).Values[1].HasValue,"driver expiry");
        Check(!store.Accept(Event("SEN2","Other","77"),t-s,t+s,12),"out of order event");
        Check(!store.Accept(Event("SEN2","Other","45"),t,t+s,12),"duplicate event");
        Check(store.Capture(12).Values[1]==42.7,"earlier event did not overwrite");
        Check(!store.Accept(Event("SEN2","Other","77"),t+s,t+48*s,12),"stale initial delivery");
        Check(!store.Accept(Event("SEN2","Other","77"),t+4*s,t+s,12),"future timestamp");
        Check(!store.Accept(Event("SEN2","Wireless","55"),t+2*s,t+2*s,12),"unrelated domain");
        Check(!store.Accept(Event("UNKNOWN","Other","99"),t+2*s,t+2*s,12),"unknown sensor");
        Check(!store.Accept(Event("SKTC","EC","99"),t+2*s,t+2*s,12),"SKTC is WMI only");
        Check(!store.Accept(Encoding.Unicode.GetBytes("SEN2\0Other\0POWER\0"+"55\0ESIF_DATA_TEMPERATURE\0"),t+s,t+s,12),"not TEMP");
        Check(!store.Accept(new byte[513],t,t,12) && !store.Accept(new byte[16],t,t,12),"malformed data");
        byte[] bad=Event("SEN2","Other","80");
        bad[bad.Length-2]=66;
        Check(!store.Accept(bad,t+s,t+s,12),"no terminator");
        string[] invalid={"0","1","20","255","126","-1","NaN","Infinity","1e1","41,7","","90 C"};
        int tick=2;
        foreach(string input in invalid) {
            tick++;
            Check(!store.Accept(Event("SEN4","Other",input),t+tick*s,t+tick*s,tick+10),"invalid CPU VR "+input);
            Check(!store.Capture(tick+10).Values[3].HasValue && store.Capture(tick+10).Rejected[3],"reject stale previous");
        }
        Check(f.Values[3]==42.7,"snapshot mutated");
        foreach(int value in new[]{0,1,35,255}) {
            store.SetEc(value,20);Check(!store.Capture(21).Values[0].HasValue,"SKTC ambiguous");
        }
        Check(!BoardCache.Plausible(1,double.NaN) && !BoardCache.Plausible(2,double.PositiveInfinity),"numeric validation");
        store.SetEc(45,30);Check(store.Capture(30).Values[0]==45,"recovered WMI value");
        store.SetEc(null,31);Check(!store.Capture(31).Values[0].HasValue,"drop failed result");
    }
    sealed class Fake : IFanHardware {
        internal int First=2200,Second=2200,Releases,Writes;
        internal bool FailNext;
        internal readonly System.Collections.Generic.List<string> Calls=new System.Collections.Generic.List<string>();
        public void Write(uint id,int rpm) {
            if(FailNext){FailNext=false;throw new IOException("test write failure");}
            bool one=id==Backend.Fan1Id;
            Check((one || id==Backend.Fan2Id) && rpm%100==0 && rpm>=(one?1500:1900) && rpm<=(one?4500:4800),"nonzero/manual range");
            if(one)First=rpm;else Second=rpm;
            Writes++;Calls.Add((one?"1:":"2:")+rpm);
        }
        public void Auto(){Releases++;Calls.Add("release");}
        public void PauseGpu(){}
        public Snapshot ReadSnapshot(){throw new InvalidOperationException("no live sensor");}
        public void Dispose(){}
    }
    static FanPlan Example() {
        var cfg=FanPlan.New();cfg.Day="custom";cfg.Groups=FanPlan.Reference();
        foreach(var row in cfg.Groups[0]){row.First=2700;row.Second=2900;}
        return cfg;
    }
    static void CheckModes() {
        var p=Example();
        var mid=new DateTimeOffset(2000,1,3,0,0,0,TimeSpan.FromHours(8));
        for(int i=-60;i<=86460;i++) {
            var local=mid.AddSeconds(i);
            Check(Schedule.Pick(local.ToUniversalTime(),p)==(local.Hour<10?FanMode.Balance:FanMode.Custom),"time conversion");
        }
        var name=@"Local\FanCurveTest."+Guid.NewGuid().ToString("N");
        var device=new Fake {First=2700,Second=2900};
        using(var guard=new Guard(name,name+".gate")) {
            guard.Child=Process.GetCurrentProcess();
            var clock=mid.AddMinutes(-5);double monotonic=0;
            var c=new Controller(device,guard,()=>monotonic,()=>clock);
            int cpu=55,gpu=45;
            string platform="0/4";
            BoardFrame board=Frame(46,43,32,40);
            Action tick=()=>{
                monotonic++;clock=clock.AddSeconds(1);
                board.SampleTime[0]=monotonic;
                c.Tick(new Snapshot {At=clock.DateTime,Cpu=cpu,Gpu=gpu,Fan1=device.First,Fan2=device.Second,PlatformMode=platform,Board=board});
            };
            try {
                c.Enable(p);
                for(int i=0;i<20;i++)tick();
                Check(c.Mode==FanMode.Custom && device.First==2700 && device.Second==2900,"saved custom preset");
                Check(device.Writes==2 && guard.Armed.WaitOne(0) && File.Exists(Files.Marker),"no periodic overwrite");
                platform="0/5";tick();tick();Check(device.Writes==2,"transient mode change");
                tick();Check(device.Writes==2 && device.Releases==0,"mode alone repeated healthy targets");
                for(int i=0;i<20;i++)tick();Check(device.Writes==2,"mode reassert storm");
                device.First=1600;for(int i=0;i<6;i++)tick();
                Check(device.First==2700 && device.Second==2900 && device.Writes==3,"single fan lost manual target");
                device.First=3900;for(int i=0;i<15;i++)tick();
                Check(device.Writes==3,"protective overspeed");
                device.First=2700;
                clock=mid.AddSeconds(-1);tick();
                Check(c.Mode==FanMode.Balance && c.Active && device.Releases==0 && device.First==2200 && device.Second==2200,"hot switch at midnight");
                Check(File.Exists(Files.Marker) && guard.Armed.WaitOne(0),"marker survives scheduled change");
                clock=mid.AddHours(10).AddSeconds(-2);tick();
                Check(c.Mode==FanMode.Balance,"early day");
                tick();Check(c.Mode==FanMode.Custom && device.First==2700 && device.Second==2900 && device.Releases==0,"restore custom at ten");
                p.Day="factory";c.Configure(p);tick();
                Check(c.Mode==FanMode.Factory && device.First==1500 && device.Second==1900 && device.Releases==0 && guard.Armed.WaitOne(0),"factory must remain manual");
                cpu=82;gpu=74;
                for(int i=0;i<50;i++)tick();
                Check(c.Goal.SequenceEqual(new[]{1500,1900}) && !c.Emergency,"no preemptive full speed");
                cpu=90;
                for(int i=0;i<55;i++)tick();
                Check(c.Goal.SequenceEqual(new[]{3400,3700}),"original high branch");
                int count=device.Writes;
                clock=mid.AddDays(1);tick();
                Check(c.Mode==FanMode.Balance && device.Writes==count && device.Releases==0,"high transfer changed the request");
                clock=mid.AddDays(1).AddHours(10);tick();
                Check(c.Mode==FanMode.Factory && device.Writes==count && device.Releases==0,"restore factory at ten");
                cpu=96;tick();
                Check(c.Emergency && device.Releases==0 && File.Exists(Files.Marker) &&
                    device.First==4500 && device.Second==4800,"critical full speed without losing ownership");
                count=device.Writes;
                for(int i=0;i<5;i++)tick();Check(device.Writes==count,"write during thermal protection");
                cpu=55;gpu=44;
                for(int i=0;i<32;i++)tick();
                Check(c.Active && !c.Emergency && device.Writes>count && File.Exists(Files.Marker),"reacquire after cooling");
                c.Restore();count=device.Writes;
                clock=mid;tick();clock=mid.AddHours(10);tick();
                Check(!c.Active && device.Writes==count && device.Releases==1 && !File.Exists(Files.Marker),"manual stop persists across schedule");
                clock=mid;c.Enable(p);tick();
                Check(c.Mode==FanMode.Balance && c.Goal.SequenceEqual(new[]{2200,2200}) && c.Active,"night launch must control");
                for(int i=0;i<16;i++)tick();
                Check(device.First==2200 && device.Second==2200,"night ramp did not settle");
                c.Restore();
                clock=mid.AddHours(12);c.Enable(p);device.FailNext=true;
                try {tick();throw new Exception("missing write failure");}catch(IOException){}
                Check(guard.Armed.WaitOne(0) && File.Exists(Files.Marker),"write failure left no guard");
                c.Restore();
            } finally {c.Dispose();}
        }
    }
    static void CheckLinkedModes() {
        var plan=FanPlan.New();plan.Version=2;plan.Day="linked";plan.Validate();
        var test=new FanACPolicy.HealthyOwner();
        Check(PowerWatch.AwaitBoard("0/2/5/2/0") && !PowerWatch.AwaitBoard("0/4/5/2/0") &&
            !PowerWatch.AwaitBoard("1/2/1/1/0") && !PowerWatch.AwaitBoard(null),"CPU VR availability on AC");
        Check(!test.Update(0,false,true,true,true) && test.Update(1,true,true,true,true) &&
            test.Update(5.99,false,true,true,true) && !test.Update(6,false,true,true,true),"policy heartbeat expiry");
        Check(!test.Update(7,true,false,true,true) && !test.Update(8,false,true,true,true),"policy needs an armed tick");
        Check(test.Update(9,true,true,true,true) && !test.Update(9.2,false,true,false,true),"owner exited");
        Check(!test.Update(10,true,true,true,false) && !test.Update(11,false,true,true,true),"AC return needs fresh tick");
        var midnight=new DateTimeOffset(2000,2,2,0,0,0,TimeSpan.FromHours(8));
        var file=Path.Combine(Files.Dir,"test-link-"+Guid.NewGuid().ToString("N"));
        try {
            var state=new ModeLink(file);
            Func<int,string,int,FanMode> tick=(s,o,w)=>state.Choose(midnight.AddSeconds(s).ToUniversalTime(),
                plan,new Snapshot{PlatformMode=o,WindowsChoice=w},false);
            Check(tick(-5,"3/4/5/2/0",3)==FanMode.Performance,"performance boot");
            Check(tick(-2,"3/2/5/5/1",3)==FanMode.Performance,"automatic table change selected a profile");
            Check(tick(0,"3/2/5/5/1",3)==FanMode.Balance && tick(1,"3/4/5/2/0",3)==FanMode.Balance,
                "midnight not applied exactly once");
            Check(tick(2,"4/4",3)==FanMode.Geek && tick(3,"4/2",3)==FanMode.Geek,"manual geek after midnight");
            state=new ModeLink(file);
            Check(tick(4,"4/4",3)==FanMode.Geek && tick(5,null,-1)==FanMode.Geek,"restart or missing input reset selection");
            Check(tick(6,"4/4",1)==FanMode.Quiet && tick(7,"1/4",1)==FanMode.Quiet,"Windows efficiency");
            Check(tick(8,"1/4",0)==FanMode.Balance && tick(9,"0/4",0)==FanMode.Balance,"Windows balance");
            Check(tick(10,"3/4",0)==FanMode.Performance && tick(11,"3/4",3)==FanMode.Performance,"Fn+Q then Windows");
            Check(tick(36001,"3/2/5/5/0",3)==FanMode.Performance,"ten o'clock overwrote the user");
            Check(tick(86400,"3/4",3)==FanMode.Balance,"next midnight missing");
            plan.Day="custom";Check(state.Choose(midnight.AddDays(1),plan,null,true)==FanMode.Custom,"custom after midnight");
            Check(tick(86405,"1/4",1)==FanMode.Custom,"pinned custom overridden");
            plan.Day="linked";Check(state.Choose(midnight.AddDays(1).AddSeconds(6),plan,null,true)==FanMode.Quiet,"return to linked");
        } finally {if(File.Exists(file))File.Delete(file);}
        Check(ModeLink.FromWindows(Guid.Empty)==0 &&
            ModeLink.FromWindows(new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"))==1 &&
            ModeLink.FromWindows(new Guid("ded574b5-45a0-4f42-8737-46345c09c238"))==3 &&
            ModeLink.FromWindows(Guid.NewGuid())==-1 && ModeLink.FromIts("2/4")==-1,"power preference IDs");
        var modes=new[]{FanMode.Quiet,FanMode.Balance,FanMode.Performance,FanMode.Geek};
        int[,] high={{2200,2500},{3400,3700},{4100,4300},{4500,4800}};
        for(int j=0;j<modes.Length;j++){
            var validation=plan.Copy();validation.Groups=StockProfiles.For(modes[j]);validation.Validate();
            for(int ch=0;ch<5;ch++){
                var dispatch=new Dispatch(plan);
                var board=Frame(30,30,30,30);
                var shot=new Snapshot{Cpu=39,Gpu=30,Fan1=2200,Fan2=2200,Board=board};
                for(int frame=0;frame<80;frame++) {
                    shot.At=midnight.DateTime.AddSeconds(frame);board.SampleTime[0]=frame;
                    if(frame>=10) {
                        if(ch==0)shot.Cpu=93;
                        else board.Values[ch-1]=94;
                    }
                    var decision=dispatch.Visit(shot,modes[j],frame);
                    if(frame<10)Check(decision.Target.SequenceEqual(new[]{2200,2200}),"wrong low floor");
                    if(frame==79) {
                        Check(decision.Target[0]==high[j,0] && decision.Target[1]==high[j,1],"wrong factory maximum "+modes[j]+"/"+ch);
                        Check(decision.Bank.Fans[1].Winner==ch,"wrong controlling channel");
                    }
                }
            }
        }
        Console.WriteLine("PASS: four OEM modes, five lanes per mode, low floors, user inputs, one midnight edge, persistence and lease expiry.");
    }
    static void CheckRestart() {
        var warm=new StartupReadiness();
        var s=new Snapshot{Fan1=2200,Fan2=2500,Cpu=55,Gpu=45};
        Check(warm.Wait(1,2,s) && warm.Wait(1.5,2,s) && !warm.Wait(2,2,s),"unbounded board wait");
        Check(warm.Wait(2.25,3,s),"new session blocked");
        s.Board=Frame(49,50,45,52);Check(!warm.Wait(2.35,3,s),"valid board delayed");
        s.Board=null;s.Fan1=0;Check(!warm.Wait(3,4,s),"cold fan delayed for board");
        s.Fan1=2200;s.Cpu=80;Check(!warm.Wait(4,5,s),"hot fan delayed for board");
        var second=new RestartRamp(1900);
        Check(second.Begin(0,2200,0)==1900 &&
            second.Step(1.32,2500,2200,true)==1900 &&
            second.Step(2.31,2500,2200,true)==2000 &&
            second.Step(4.31,2500,2300,true)==2100 &&
            second.Step(6.31,2200,2500,true)==2200 && !second.Active,"late board retarget jumped");
        Check(second.Begin(7,2200,0)==1900 &&
            second.Step(8,3700,2300,false)==3700 && !second.Active,"high request was held");
        var cfg=Example();
        foreach(var step in cfg.Groups[0])step.First=step.Second=3200;
        var hw=new Fake();
        var zero=new DateTimeOffset(2000,1,1,12,0,0,TimeSpan.FromHours(8));
        double now=0;
        string mode="0/4/5/2/0";
        var name=@"Local\Restart."+Guid.NewGuid().ToString("N");
        using(var g=new Guard(name,name+".gate")){
            g.Child=Process.GetCurrentProcess();
            using(var c=new Controller(hw,g,()=>now,()=>zero.AddSeconds(now))) {
                Action<double,int,int,int> read=(at,a,b,cpu)=>{
                    now=at;
                    c.Tick(new Snapshot {At=zero.AddSeconds(now).DateTime,PlatformMode=mode,Cpu=cpu,Gpu=43,
                        Fan1=a,Fan2=b,Board=Frame(43,41,33,42)});
                };
                Action<double,int,int> probe=(at,a,b)=>{
                    now=at;c.InspectTach(new TachReading(a,b,mode));
                };
                c.Enable(cfg);
                read(0,0,0,52);
                Check(c.Restarting && hw.First==1500 && hw.Second==1900 && c.Goal.SequenceEqual(new[]{3200,3200}),
                    "restart must use the two minimum manual targets");
                for(int i=1;i<=40;i++) {
                    int last=hw.Writes;
                    probe(i-.5,hw.First,hw.Second);
                    Check(hw.Writes==last,"review advanced the ramp");
                    read(i,hw.First,hw.Second,52);
                    Check(hw.First==Math.Min(3200,1500+100*(i/2)) && hw.Second==Math.Min(3200,1900+100*(i/2)),
                        "100 RPM step or deadline");
                }
                Check(!c.Restarting && !c.IsTransition && hw.Writes==32,"redundant ramp writes");
                mode="0/3/5/2/0";
                probe(40.18,0,0);probe(40.34,0,0);
                Check(hw.First==1500 && hw.Second==1900 && c.Restarting,"paired table restart");
                read(41,1800,2300,55);read(42,1800,2300,77);
                Check(hw.First==3200 && hw.Second==3200 && !c.Restarting,"ramp held back cooling");
                for(int i=43;i<=51;i++)read(i,3200,3200,55);
                int before=hw.Writes;
                read(52,3200,0,55);read(53,3200,0,55);
                Check(hw.First==3200 && hw.Second==1900 && hw.Writes==before+1,"healthy peer was restarted");
                read(54,3200,0,55);read(55,3200,0,55);read(56,3200,0,55);
                Check(!c.Restarting && hw.Second==3200,"failed spinup never left restart mode");
                c.Restore();
                c.Enable(cfg);read(60,2500,2600,53);
                Check(hw.First==2500 && hw.Second==2600,"moving fans were lowered to the start floor");
                c.Restore();c.Enable(cfg);read(61,0,0,82);
                Check(!c.Restarting && hw.First==3200 && hw.Second==3200,"high temperature cold start delayed");
                c.Restore();c.Enable(cfg);read(62,0,0,54);
                c.Restore();probe(62.5,0,0);
                Check(!c.Restarting && !g.Armed.WaitOne(0),"restart survived release");
            }
        }
        Console.WriteLine("PASS: soft restart from minimum, warm handoff, per-rotor ramp, failed spinup, temperature and stop.");
    }
    static FanPlan DirectExample() {
        // Isolate ownership tests from the optional low-load restart ramp.
        var plan=Example();plan.Override=new CustomOptions{Seconds=0};return plan;
    }
    static void CheckTableReview() {
        var c=new PollCadence();
        Check(c.Select(0,0,true,true)==PollJob.Full,"first full sample");
        Check(c.RequestReview(0.10) && !c.RequestReview(0.15),"notification storm bypassed throttle");
        Check(c.Review(0.11,0,true,true)==PollJob.Tach,"no prompt table review");
        Check(c.Review(0.13,0,true,true)==PollJob.Skip,"duplicate review");
        Check(c.Review(0.28,0,true,false)==PollJob.Skip && c.Review(0.30,0,false,true)==PollJob.Skip &&
            c.Review(0.34,1,true,true)==PollJob.Skip,"review bypassed controller or lifecycle");
        Check(c.Review(0.86,0,true,true)==PollJob.Skip && c.Select(1,0,true,true)==PollJob.Full,
            "review displaced a primary sample");
        Check(c.Review(1.23,0,true,true)==PollJob.Skip && !c.RequestReview(1.25),"unbounded review");
        Check(c.RequestReview(4),"review did not re-arm");
        c.Select(4,0,true,true);
        c.SkipTachFor(4,30);
        Check(c.Review(4.2,0,true,true)==PollJob.Skip && !c.RequestReview(8),"slow-read backoff");
        Check(c.Select(40,0,true,true)==PollJob.Full && c.RequestReview(40.1),"review retry");
        c.Select(40.2,1,true,true);
        Check(c.Review(40.4,1,true,true)==PollJob.Skip,"review survived power change");
        int jobs=0;
        c.Select(45,1,true,true);c.RequestReview(45);
        for(int i=0;i<100;i++)if(c.Review(45+i*0.01,1,true,true)==PollJob.Tach)jobs++;
        Check(jobs>0 && jobs<=7,"review budget");

        const string high="0/4/5/2/0",low="0/2/5/2/0";
        foreach(string bad in new string[]{null,"","/2","0","0/-","0/0","0/20","0//5"})
            Check(PlatformState.FanTable(bad)==0,"bad table accepted");
        foreach(string profile in new[]{high,"3/4/5/2/0","0/4/5/5/0","0/4/5/2/6","0/6/5/2/0",null}) {
            var e=new FanTableEvidence();
            e.Observe(0,high,3200,3200);
            Check(!e.Observe(0.5,profile,0,0) && !e.Observe(0.70,profile,0,0),
                "unrelated platform hint accepted");
        }
        foreach(bool reverse in new[]{false,true}){
            var e=new FanTableEvidence();
            string a=reverse?low:high,b=reverse?high:low;
            e.Observe(0,a,3200,3200);
            Check(!e.Observe(0.5,b,0,0) && !e.Observe(0.58,b,0,0) && e.Observe(0.66,b,0,0),
                "table evidence timing");
            Check(!e.Observe(0.7,b,3200,3200) && !e.Observe(0.9,b,0,0) && !e.Observe(1,b,0,3200),
                "interrupted stop");
            Check(!e.Observe(2,b,0,0) && !e.Observe(2.16,b,0,0),"expired hint");
            e.Observe(3,a,3200,3200);
            Check(!e.Observe(6,b,0,0) && !e.Observe(6.16,b,0,0),"stale mode history");
        }
        var hw=new Fake();double now=0;
        var epoch=new DateTimeOffset(2000,1,2,12,0,0,TimeSpan.FromHours(8));
        var name=@"Local\TableReview."+Guid.NewGuid().ToString("N");
        using(var g=new Guard(name,name+".gate")) {
            g.Child=Process.GetCurrentProcess();
            using(var ctrl=new Controller(hw,g,()=>now,()=>epoch.AddSeconds(now))){
                Action<double,int,int,string> full=(t,a,b,m)=>{
                    now=t;
                    ctrl.Tick(new Snapshot{At=epoch.AddSeconds(t).DateTime,Cpu=50,Gpu=41,Fan1=a,Fan2=b,
                        Board=Frame(41,42,35,41),PlatformMode=m});
                };
                Action<double,int,int,string> probe=(t,a,b,m)=>{
                    now=t;ctrl.InspectTach(new TachReading(a,b,m));
                };
                ctrl.Enable(DirectExample());
                for(int i=0;i<10;i++)full(i,2700,2900,high);
                probe(9.21,2700,2900,low);probe(9.40,2700,2900,low);
                probe(9.60,0,0,low);probe(9.77,2700,2900,low);
                Check(hw.Writes==2,"healthy table change or isolated zero rewrote command");
                for(int i=10;i<=15;i++)full(i,2700,2900,low);
                probe(15.5,2700,2900,low);
                full(16,0,0,high);probe(16.05,0,0,high);
                Check(hw.Writes==2,"early paired repair");
                g.Pulse.Reset();
                probe(16.32,0,0,high);
                Check(hw.Writes==4 && hw.Calls[2]=="1:2700" && hw.Calls[3]=="2:2900" &&
                    !g.Pulse.WaitOne(0),"asymmetric callback spacing or watchdog bypass");
                probe(16.48,0,0,high);probe(16.67,0,0,high);full(17,0,0,high);
                Check(hw.Writes==4,"repeated paired repair during spin-up");
                for(int i=18;i<=28;i++)full(i,2700,2900,high);
                probe(28.32,0,2900,low);probe(28.52,0,2900,low);
                Check(hw.Writes==4,"single fan used paired threshold");
                probe(28.81,0,2900,low);
                Check(hw.Writes==5 && hw.Calls[4]=="1:2700","ordinary single-fan repair");
                for(int i=29;i<=38;i++)full(i,2700,2900,low);
                probe(38.80,0,0,high);full(39,0,0,high);
                Check(hw.Writes==7,"paired stop through regular tick");
                for(int i=40;i<=50;i++)full(i,2700,2900,high);
                full(51,0,0,high);probe(51.32,0,0,high);
                Check(hw.Writes==7,"unchanged table bypassed confirmation time");
                probe(51.49,0,0,high);
                Check(hw.Writes==9 && hw.Releases==0,"ordinary review missed persistent stop");
                ctrl.Restore();
            }
        }
        Console.WriteLine("PASS: bounded table reviews, paired confirmation, delayed callbacks and unchanged single-fan safety.");
    }
    static void CheckTachCadence() {
        var pace=new PollCadence();
        int full=0,half=0;
        for(int i=0;i<120;i++){
            double time=i*0.5;
            var kind=pace.Select(time,5,true,true);
            if(kind==PollJob.Full)full++;
            if(kind==PollJob.Tach)half++;
            Check(pace.Select(time+0.05,5,true,true)==PollJob.Skip,"rapid notification produced another poll");
        }
        Check(full==60 && half==60,"fast feedback changed control cadence");
        Check(pace.Select(60,5,true,true)==PollJob.Full,"full sample due");
        pace.SkipTachFor(60,30);
        Check(pace.Select(60.5,5,true,true)==PollJob.Skip && pace.Select(61,5,true,true)==PollJob.Full,
            "slow optional reads must not postpone primary control");
        Check(pace.Select(61.1,6,true,true)==PollJob.Full && pace.Select(61.2,7,false,false)==PollJob.Full,
            "power changes must start from full sample");
        Check(pace.Select(100,7,true,true)==PollJob.Full && pace.Select(100.5,7,true,false)==PollJob.Skip,
            "disabled extra sample reached hardware");
        Check(pace.Select(101,7,true,true)==PollJob.Full && pace.Select(101.5,7,true,true)==PollJob.Tach,
            "extra reads failed to resume");
        var monitor=new RpmDeviationMonitor();
        int[] targets={3200,3200};
        Action<double,int> probe=(t,rpm)=>monitor.ObserveTach(t,10+t,10+t,targets,new TachReading(rpm,3200,null));
        Func<double,int,bool> fullRead=(t,rpm)=>monitor.Observe(t,10+t,3200,3200,rpm,3200);
        Check(!fullRead(0,0),"unconfirmed zero on primary read");
        probe(0.44,0);Check(!monitor.Fan1Due,"short or duplicate stop sample");
        probe(0.50,3200);Check(!fullRead(1,0),"healthy interleaved sample ignored");
        probe(1.51,0);Check(monitor.Fan1Due && !monitor.Fan2Due,"confirmed stop not isolated");
        monitor.Reset();
        for(int i=0;i<4;i++) {
            Check(!fullRead(i,2700),"ordinary deficit confirmed too early");
            probe(i+0.5,2700);Check(!monitor.Fan1Due,"ordinary deficit repaired from optional read");
        }
        Check(fullRead(4,2700) && !monitor.Fan2Due,"primary deficit recovery disrupted");
        monitor.Reset();
        Check(!fullRead(0,0) && fullRead(1,0),"zero recovery depends on optional reads");
        foreach(int invalid in new[]{-1,6501,Int32.MaxValue}) {
            try{new TachReading(invalid,3300,"0/4");throw new Exception("invalid tach accepted");}catch(InvalidDataException){}
        }
        var plan=DirectExample();
        var hw=new Fake();
        var start=new DateTimeOffset(2000,1,2,13,0,0,TimeSpan.FromHours(8));
        double now=0;int temp=55;
        var name=@"Local\HalfStep."+Guid.NewGuid().ToString("N");
        using(var g=new Guard(name,name+".gate")){
            g.Child=Process.GetCurrentProcess();
            using(var c=new Controller(hw,g,()=>now,()=>start.AddSeconds(now))){
                Action<double,int,int> tick=(t,a,b)=>{
                    now=t;var board=Frame(45,42,35,44);board.SampleTime[0]=t;
                    c.Tick(new Snapshot{At=start.AddSeconds(t).DateTime,Cpu=temp,Gpu=42,Fan1=a,Fan2=b,
                        PlatformMode="0/4",Board=board});
                };
                Action<double,int,int> extra=(t,a,b)=>{now=t;c.InspectTach(new TachReading(a,b,"0/4"));};
                c.Enable(plan);
                extra(0,0,0);Check(hw.Writes==0,"partial reading acquired control");
                for(int i=1;i<=10;i++) {
                    tick(i,2700,2900);
                    var decision=c.Selected;
                    var state=decision.Bank.Slots(0);
                    var filter=decision.Bank.Fans[0].Filtered[0];
                    g.Pulse.Reset();
                    extra(i+.5,2700,2900);
                    Check(c.Selected==decision && decision.Bank.Slots(0)==state && decision.Bank.Fans[0].Filtered[0]==filter,
                        "partial sensor input advanced curve");
                    Check(!g.Pulse.WaitOne(0),"partial sensor poll masqueraded as a heartbeat");
                }
                Check(hw.Writes==2,"healthy checks repeated a command");
                tick(11,0,0);extra(11.5,2700,2900);
                tick(12,0,0);extra(12.5,2700,2900);
                Check(hw.Writes==2,"single sample dropout reasserted");
                tick(13,0,0);extra(13.5,0,0);
                Check(hw.Writes==4 && hw.Calls[2]=="1:2700" && hw.Calls[3]=="2:2900","dual stop on full sample");
                for(int i=14;i<=24;i++)tick(i,2700,2900);
                extra(24.5,0,2900);Check(hw.Writes==4,"unconfirmed partial zero");
                tick(25,0,2900);Check(hw.Writes==5 && hw.Calls[4]=="1:2700","stop began between ticks");
                tick(26,2700,0);extra(26.5,2700,0);
                Check(hw.Writes==6 && hw.Calls[5]=="2:2900","second fan delayed by first");
                for(int i=27;i<=36;i++)tick(i,2700,2900);
                tick(37,0,0);extra(37.95,0,0);Check(hw.Writes==6,"late tach repaired");
                tick(38,2700,2900);tick(39,0,0);c.Configure(plan.Copy());extra(39.5,0,0);
                Check(hw.Writes==6,"stale tach after edit");
                tick(40,2700,2900);tick(41,0,0);g.Fault.Set();extra(41.5,0,0);g.Fault.Reset();
                Check(hw.Writes==6,"tach wrote past watchdog fault");
                tick(42,2700,2900);tick(43,0,0);
                start=start.AddHours(12);extra(43.5,0,0);start=start.AddHours(-12);
                Check(hw.Writes==6,"tach across overnight switch");
                tick(44,2700,2900);temp=100;tick(45,0,0);extra(45.5,0,0);
                Check(hw.Writes==8 && hw.Releases==0 && c.Emergency && !c.CanSampleTach &&
                    hw.First==4500 && hw.Second==4800 && g.Armed.WaitOne(0),"tach overrode maximum cooling");
                c.Restore();extra(46,0,0);Check(hw.Writes==8 && hw.Releases==1 && !g.Armed.WaitOne(0),"tap after manual release");
            }
        }
        Console.WriteLine("PASS: interleaved tach checks, unchanged thermal cadence, single/dual recovery and stale-sample rejection.");
    }
    static void CheckFeedbackOwnership() {
        var cfg=DirectExample();var hw=new Fake();
        var start=new DateTimeOffset(2000,1,1,13,0,0,TimeSpan.FromHours(8));
        double now=0;
        string platform="0/4";
        var name=@"Local\FanCurveTest."+Guid.NewGuid().ToString("N");
        using(var guard=new Guard(name,name+".gate")) {
            guard.Child=Process.GetCurrentProcess();
            using(var c=new Controller(hw,guard,()=>now,()=>start.AddSeconds(now))) {
                Action<int,int> tick=(a,b)=>{
                    now++;
                    c.Tick(new Snapshot {At=start.AddSeconds(now).DateTime,PlatformMode=platform,
                        Cpu=53,Gpu=44,Fan1=a,Fan2=b,Board=Frame(44,46,35,45)});
                };
                c.Enable(cfg);
                for(int i=0;i<100;i++) {
                    platform=(i/4%2==0)?"0/4":"3/4";
                    tick(2700,2900);
                }
                Check(hw.Writes==2 && hw.Releases==0,"healthy fans rewritten on platform changes");
                for(int i=0;i<24;i++) {
                    platform=(i/3%2==0)?"1/4":"3/5";
                    tick(i%8==0?0:2700,i%8==0?0:2900);
                }
                Check(hw.Writes==2 && hw.Releases==0,"one zero triggered a repair");
                tick(0,2900);Check(hw.Writes==2,"first zero acted on");
                tick(0,2900);Check(hw.Writes==3 && hw.Calls[2]=="1:2700","failed to recover only fan 1");
                tick(0,0);tick(0,0);
                Check(hw.Writes==4 && hw.Calls[3]=="2:2900","cooldown suppressed independent fan 2");
                for(int i=0;i<12;i++)tick(2700,2900);
                tick(0,0);tick(0,0);
                Check(hw.Writes==6 && hw.Calls[4]=="1:2700" && hw.Calls[5]=="2:2900","dual loss after recovery");
                for(int i=0;i<14;i++)tick(2700,2900);
                tick(400,2900);tick(0,2900);
                Check(hw.Writes==6,"a single zero inherited a partial slowdown");
                tick(500,2900);
                Check(hw.Writes==7 && hw.Calls[6]=="1:2700","coasting fan was missed");
                for(int i=0;i<25;i++)tick(3300,3600);
                Check(hw.Writes==7,"protective rise was overridden");
                for(int i=0;i<120;i++)tick(2700,0);
                Check(hw.Writes>=10 && hw.Writes<=14 && hw.Calls.Skip(7).All(x=>x=="2:2900"),
                    "persistent stall backoff or cross-fan write");
                Check(hw.Releases==0 && guard.Armed.WaitOne(0),"premature firmware handoff");
                c.Restore();
                Check(hw.Releases==1 && !File.Exists(Files.Marker),"control not released explicitly");
            }
        }
        var monitor=new RpmDeviationMonitor();
        Func<double,double,int,bool> slow=(time,age,rpm)=>monitor.Observe(time,age,3200,3200,rpm,3200);
        Check(!slow(0,30,0) && !slow(0,30,0) && !slow(0.2,30.2,0),"duplicated or near-simultaneous tach");
        Check(!slow(4,34,0) && slow(5,35,0),"long gap counted as continuous");
        monitor.Reset();
        Check(!slow(1,1,0) && !slow(2,2,0) && slow(3,3,0),"startup settling or sustained zero");
        monitor.Reset();
        Check(!slow(0,15,0) && !slow(1,16,3200) && !slow(2,17,0) && !slow(3,18,3200),"transient zero");
        monitor.Reset();
        Check(!slow(0,15,2900) && !slow(2,17,2900) && !slow(4,19,0) && slow(5,20,0),"zero must not inherit low feedback time");
        monitor.Reset();
        Check(!slow(0,15,-1) && !slow(1,16,0) && !slow(2,17,7000),"invalid feedback");
    }
    static void CheckChannels() {
        var p=Example();var d=new Dispatch(p);
        var b=Frame(60,43,33,42);
        var raw=new Snapshot {Cpu=58,Gpu=55,Board=b};
        var start=new DateTime(2000,1,1);
        int i=0;
        Func<FanMode,Decision> visit=m=>{i++;raw.At=start.AddSeconds(i);b.SampleTime[0]=i;return d.Visit(raw,m,i);};
        var a=visit(FanMode.Balance);
        for(int t=0;t<18;t++)a=visit(FanMode.Balance);
        Check(a.Target.SequenceEqual(new[]{2200,2200}),"low floor");
        b.Values[3]=64;for(int t=0;t<5;t++)a=visit(FanMode.Balance);
        Check(a.Target.SequenceEqual(new[]{2200,2500}) && a.Bank.Fans[0].Winner==4,"CPU VR");
        b.Values[3]=63;a=visit(FanMode.Factory);Check(a.Bank.Fans[0].Levels[4]==4,"preserve history");
        b.Values[3]=60;a=visit(FanMode.Factory);Check(a.Target.SequenceEqual(new[]{1900,2200}),"CPU VR down");
        b.Values[1]=94;for(int t=0;t<12;t++)a=visit(FanMode.Factory);
        Check(a.Bank.Fans[0].Levels[2]==9 && a.Bank.Fans[0].Levels[1]==0,"GPU lanes conflated");
        b.Values[0]=94;for(int t=0;t<50;t++)a=visit(FanMode.Balance);
        Check(a.Bank.Fans[0].Levels[2]==9 && a.Bank.Fans[0].Levels[1]==8,"different GPU thresholds");
        b.Values[1]=60;b.Values[0]=60;
        for(int t=0;t<20;t++)a=visit(FanMode.Factory);
        b.Values[2]=55;for(int t=0;t<10;t++)a=visit(FanMode.Factory);
        Check(a.Target.SequenceEqual(new[]{3400,3700}) && a.Bank.Fans[0].Winner==3,"5V");
        b.Age[2]=46;a=visit(FanMode.Factory);
        Check(a.Bank.Fans[0].Levels[3]==0 && a.Bank.Fans[0].Requests[3]==0,"clear stale rails");
        b.Values[0]=35;b.Values[3]=20;for(int j=4;j<BoardFrame.Count;j++){b.Values[j]=102;b.Age[j]=0;}
        a=visit(FanMode.Factory);Check(a.Target.SequenceEqual(new[]{1500,1900}),"display-only/placeholder affected speed");
        b.Values[0]=66;visit(FanMode.Balance);
        var sk=d.Factory.Fans[0].Filtered[1];
        raw.At=raw.At.AddSeconds(1);d.Visit(raw,FanMode.Balance,++i);
        Check(sk==d.Factory.Fans[0].Filtered[1],"repeated EC sample was filtered twice");
        b.Values[2]=35;b.Age[2]=0;b.Values[3]=40;raw.Cpu=50;
        for(int j=0;j<200;j++){
            raw.Cpu=40+j%54;raw.Gpu=35+j%44;b.Values[2]=32+(j%26);
            var mode=(j%2==0)?FanMode.Balance:FanMode.Factory;
            a=visit(mode);
            for(int fan=0;fan<2;fan++){
                int max=a.Bank.Fans[fan].Requests.Max();
                int min=mode==FanMode.Balance?2200:fan==0?1500:1900;
                Check(a.Target[fan]==Math.Max(max,min),"floor changed high endpoint");
            }
        }
    }
    static void CheckOverrides() {
        var p=Example();p.Override=new CustomOptions {Cpu=76,Gpu=74,Sktc=78,GraphicsPower=80,Rail=52,CpuPower=70,
            First=3900,Second=4400,Seconds=20,ForcedSeconds=8,Hysteresis=3};
        p.Validate();var d=new Dispatch(p);
        var b=Frame(46,43,33,45);var s=new Snapshot{Cpu=58,Gpu=45,Board=b};
        var date=new DateTime(2000,1,1);
        int i=0;
        Func<FanMode,Decision> visit=m=>{s.At=date.AddSeconds(++i);b.SampleTime[0]=i;return d.Visit(s,m,i);};
        var v=visit(FanMode.Custom);
        Check(v.Trigger==null && v.Transition==20,"normal transition");
        s.Cpu=76;v=visit(FanMode.Custom);
        Check(v.Target.SequenceEqual(new[]{3900,4400}) && v.Trigger!=null && v.Transition==8,"explicit force");
        s.Cpu=74;Check(visit(FanMode.Custom).Trigger!=null,"force hold");
        var edit=p.Copy();edit.Groups[0][0].Second-=100;
        d.Configure(edit,true);
        Check(visit(FanMode.Custom).Trigger!=null,"unrelated edit dropped forced hysteresis");
        s.Cpu=73;Check(visit(FanMode.Custom).Trigger==null,"force release");
        s.Gpu=74;Check(visit(FanMode.Custom).Trigger=="GPU 核心","GPU threshold");
        Check(visit(FanMode.Balance).Trigger==null && visit(FanMode.Factory).Transition==0,"leaked override");
        s.Gpu=50;
        foreach(var lane in new[]{0,1,2,3}) {
            b.Values[lane]=95;Check(visit(FanMode.Custom).Trigger!=null,"missing auxiliary force");
            b.Age[lane]=50;Check(visit(FanMode.Custom).Trigger==null,"stale override");b.Values[lane]=40;b.Age[lane]=0;
        }
        var r=new OptionalTransition();
        Check(r.Next(0,2200,3200,10)==2200 && r.Next(5,2200,3200,10)==2700 &&
            r.Next(10,2700,3200,10)==3200 && r.Next(11,3200,2400,0)==2400,"ramp timing");
        Check(r.Next(12,2400,3400,8)==2400 && r.Next(16,2400,3400,8)==2900 &&
            r.Next(17,2900,2000,10)==2900 && r.Next(27,2900,2000,10)==2000,"ramp reversal");
        p.Override.First=0;
        try {p.Validate();throw new Exception("zero forced target accepted");}catch(InvalidDataException){}
    }
    static void CheckPowerTables() {
        var plan=FanPlan.New();
        var dispatch=new Dispatch(plan);
        var b=Frame(40,36,34,40);
        var s=new Snapshot {Cpu=44,Gpu=40,Board=b};
        int n=0;
        Func<FanMode,Decision> visit=m=>{
            s.At=new DateTime(2000,1,1).AddSeconds(++n);b.SampleTime[0]=n;
            return dispatch.Visit(s,m,n);
        };
        Action<int,int,int,int> test=(rail,vr,first,second)=>{
            b.Values[2]=rail;b.Values[3]=vr;
            var x=visit(FanMode.Custom);
            for(int t=0;t<10;t++)x=visit(FanMode.Custom);
            Check(x.Target[0]==first && x.Target[1]==second && x.Trigger==null && x.Transition==0,
                "custom power defaults 5V="+rail+" CPU VR="+vr);
        };
        test(34,40,3200,3200);test(49,55,3200,3200);test(50,55,3200,3400);
        test(54,55,3200,3400);test(55,55,4500,4800);
        Check(visit(FanMode.Balance).Target.SequenceEqual(new[]{3400,3700}),"night used custom rail RPM");
        test(46,55,4500,4800);test(45,55,3200,3400);test(40,55,3200,3200);
        test(35,56,3400,3700);test(35,58,3800,4100);test(35,60,4100,4300);
        test(35,61,4100,4300);
        b.Values[3]=62;
        Check(visit(FanMode.Custom).Target.SequenceEqual(new[]{4500,4800}),"CPU VR 62 boundary");
        var next=plan.Copy();next.Groups[0][9].First+=100;
        int previous=dispatch.Custom.Fans[0].Filtered[0];
        dispatch.Configure(next,true);
        Check(dispatch.Custom.Fans[0].Filtered[0]==previous &&
            visit(FanMode.Custom).Target.SequenceEqual(new[]{4500,4800}),"editing CPU dropped warm CPU VR");
        Check(visit(FanMode.Balance).Target.SequenceEqual(new[]{2200,2200}),"night used custom CPU VR RPM");
        Check(visit(FanMode.Factory).Target.SequenceEqual(new[]{1900,2200}),"factory used custom CPU VR RPM");
        test(35,61,4500,4800);test(35,60,4100,4300);test(35,58,3800,4100);
        test(35,56,3400,3700);test(35,54,3200,3200);
        b.Values[3]=62;
        for(int j=5;j<=8;j++)
            Check(visit(FanMode.Custom).Bank.Fans[0].Levels[4]==j,"CPU VR skipped a repeated dispatch");
        b.Age[3]=46;
        Check(visit(FanMode.Custom).Target.SequenceEqual(new[]{3200,3200}),"stale CPU VR held full speed");
        plan.Groups[2][0].First=2400;plan.Groups[3][0].First=2500;plan.Validate();
        var reloaded=FanPlan.Parse(new JavaScriptSerializer().Serialize(plan));
        Check(reloaded.Groups[2][0].First==2400 && reloaded.Groups[3][0].First==2500,"custom edit lost on reload");
    }
    static void CheckProfiles() {
        string test=Path.Combine(Files.Dir,"plan-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(test);
        string legacy=Path.Combine(test,"old.json"),file=Path.Combine(test,"new.json");
        var old=new FanPlan.Legacy {Offset=1,Points=Enumerable.Range(0,9).Select(i=>
            new FanPlan.LegacyPoint {Temperature=30+10*i,Fan1=1800+i*200,Fan2=2100+i*200}).ToList()};
        var json=new JavaScriptSerializer();
        File.WriteAllText(legacy,json.Serialize(old));
        var p=FanPlan.Load(file,legacy);
        Check(p.Day=="custom" && p.Groups.Length==4 && p.Offset==1,"migration preference");
        for(int i=0;i<9;i++)foreach(int g in new[]{0,1}) {
            var row=p.Groups[g][i];Check(row.First==old.Points[i].Fan1 && row.Second==old.Points[i].Fan2,"preserve legacy pair");
            if(i>0)Check(row.Enter==old.Points[i].Temperature && row.Leave==row.Enter-5,"legacy hysteresis");
        }
        Check(p.Groups[2][4].Enter==50 && p.Groups[2][4].First==3200 && p.Groups[2][4].Second==3400 &&
            p.Groups[3][8].Enter==62 && p.Groups[3][8].Leave==60 && p.Groups[3][8].First==4500 &&
            p.Groups[3][8].Second==4800 && p.Override==null,"migration power tables");
        p.Groups[0][1].First+=100;Check(p.Groups[0][1].First!=p.Groups[1][1].First,"shallow migration");
        p.Override=new CustomOptions{Rail=52,Seconds=12,ForcedSeconds=3};
        p.Day="factory";p.Save(file);var saved=FanPlan.Load(file,legacy);
        Check(saved.Day=="factory" && saved.Override.Seconds==12 && saved.Groups[0][1].First==p.Groups[0][1].First,"migration overwrote selection");
        saved.Groups[2][2].Leave=saved.Groups[2][2].Enter;
        try{saved.Save(file);throw new Exception("inverted thresholds allowed");}catch(InvalidDataException){}
        Check(FanPlan.Load(file,legacy).Day=="factory","failed save damaged profile");
        var f=FanPlan.New();f.Groups[0][1].First=123;
        try{f.Validate();throw new Exception("unquantized input accepted");}catch(InvalidDataException){}
    }
    public static void Run() {
        Parse();CheckPublicCache();CheckProfiles();CheckChannels();CheckModes();CheckOverrides();CheckPowerTables();
        CheckFeedbackOwnership();CheckTachCadence();CheckTableReview();CheckRestart();CheckLinkedModes();
        Console.WriteLine("PASS: IPF/ETW fallback, 14 sensors, 4 groups, 5 inputs, power tables, clock switching, guards and optional transitions.");
    }
}
