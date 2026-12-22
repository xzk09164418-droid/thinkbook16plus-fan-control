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
        var device=new Fake();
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
                tick();Check(device.Writes==4 && device.Releases==0,"confirmed mode reload reasserts once");
                for(int i=0;i<20;i++)tick();Check(device.Writes==4,"mode reassert storm");
                device.First=1600;for(int i=0;i<6;i++)tick();
                Check(device.First==2700 && device.Second==2900 && device.Writes==5,"single fan lost manual target");
                device.First=3900;for(int i=0;i<15;i++)tick();
                Check(device.Writes==5,"protective overspeed");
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
                Check(c.Goal.SequenceEqual(new[]{1500,1900}) && !c.FirmwareCooling,"no preemptive full speed");
                cpu=90;
                for(int i=0;i<55;i++)tick();
                Check(c.Goal.SequenceEqual(new[]{3400,3700}),"original high branch");
                int count=device.Writes;
                clock=mid.AddDays(1);tick();
                Check(c.Mode==FanMode.Balance && device.Writes==count && device.Releases==0,"high transfer changed the request");
                clock=mid.AddDays(1).AddHours(10);tick();
                Check(c.Mode==FanMode.Factory && device.Writes==count && device.Releases==0,"restore factory at ten");
                cpu=96;
                for(int i=0;i<6;i++)tick();
                Check(!c.FirmwareCooling,"premature thermal release");
                tick();Check(c.FirmwareCooling && device.Releases==1 && !File.Exists(Files.Marker),"critical thermal handoff");
                count=device.Writes;
                for(int i=0;i<5;i++)tick();Check(device.Writes==count,"write during thermal protection");
                cpu=55;gpu=44;
                for(int i=0;i<32;i++)tick();
                Check(c.Active && !c.FirmwareCooling && device.Writes>count && File.Exists(Files.Marker),"reacquire after cooling");
                c.Restore();count=device.Writes;
                clock=mid;tick();clock=mid.AddHours(10);tick();
                Check(!c.Active && device.Writes==count && device.Releases==2 && !File.Exists(Files.Marker),"manual stop persists across schedule");
                clock=mid;c.Enable(p);tick();Check(c.Mode==FanMode.Balance && device.First==2200 && device.Second==2200,"night launch must control");
                c.Restore();
                clock=mid.AddHours(12);c.Enable(p);device.FailNext=true;
                try {tick();throw new Exception("missing write failure");}catch(IOException){}
                Check(guard.Armed.WaitOne(0) && File.Exists(Files.Marker),"write failure left no guard");
                c.Restore();
            } finally {c.Dispose();}
        }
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
        Console.WriteLine("PASS: IPF/ETW fallback, 14 sensors, 4 groups, 5 inputs, power tables, clock switching, guards and optional transitions.");
    }
}
