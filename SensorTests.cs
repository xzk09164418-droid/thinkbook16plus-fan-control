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
    static CurveConfig Preset() {
        var cfg=new JavaScriptSerializer().Deserialize<CurveConfig>(Files.Preset());
        cfg.Validate();return cfg;
    }
    static void Parse() {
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
    static void Hysteresis() {
        var p=new BoardPolicy();
        Action<double?,double?,double?,double?,int,int> verify=(sk,g,r,c,x,y)=>{
            p.Update(Frame(sk,g,r,c),true);
            Check(p.First==x && p.Second==y,"floor "+sk+"/"+g+"/"+r+"/"+c+" expected "+x+"/"+y);
        };
        verify(79,79,44,47,0,0);
        verify(80,79,44,47,2200,2500);
        verify(71,null,null,null,2200,2500);
        verify(70,null,null,null,0,0);
        verify(null,85,null,null,3100,3400);
        verify(null,76,null,null,3100,3400);
        verify(null,75,null,null,2200,2500);
        verify(null,70,45,null,2200,2500);
        verify(null,null,50,null,3100,3400);
        verify(null,null,55,null,3400,3700);
        verify(null,null,46,null,3400,3700);
        verify(null,null,45,null,3100,3400);
        verify(null,null,40,null,2200,2500);
        verify(null,null,35,null,0,0);
        int[] rising={48,50,53,64,66,68};
        int[] falling={46,48,51,60,63,65};
        int[] first={0,1500,1800,1900,2200,2800,3400};
        int[] second={0,1900,2100,2200,2500,3100,3700};
        for(int i=0;i<6;i++) {
            verify(null,null,null,rising[i]-.1,first[i],second[i]);
            verify(null,null,null,rising[i],first[i+1],second[i+1]);
        }
        for(int i=5;i>=0;i--) {
            verify(null,null,null,falling[i]+.1,first[i+1],second[i+1]);
            verify(null,null,null,falling[i],first[i],second[i]);
        }
        verify(80,85,55,66,3400,3700);
        Check(p.FirstSource==2 && p.SecondSource==2,"5V arbitration");
        var goal=new[]{4200,3200};p.Raise(goal);
        Check(goal[0]==4200 && goal[1]==3700 && p.Raised,"per-fan maximum");
        var emergency=new[]{4500,4800};p.Raise(emergency);
        Check(emergency[0]==4500 && emergency[1]==4800 && !p.Raised,"no suppression of full speed");
        var invalid=Frame(95,95,75,82);
        invalid.Age[0]=7;invalid.Age[1]=46;invalid.Age[2]=null;invalid.Values[3]=20;
        for(int i=4;i<BoardFrame.Count;i++){invalid.Values[i]=100;invalid.Age[i]=0;}
        p.Update(invalid,true);
        Check(p.First==0 && p.Second==0,"no invalid or display-only input drives fans");
        verify(null,null,44,null,0,0);
        p.Update(Frame(90,95,75,82),false);
        Check(p.First==0 && p.Second==0,"opt-out");
        p.Update(null,true);Check(p.FirstSource==-1 && !p.Raised,"no telemetry");
    }
    sealed class Simulated : IFanHardware {
        internal int First=2200,Second=2200,Released;
        public void Write(uint id,int rpm) {
            int before=id==Backend.Fan1Id?First:Second;
            Check(Math.Abs(before-rpm)<=100 && rpm>0,"bounded controller step");
            if(id==Backend.Fan1Id)First=rpm;else Second=rpm;
        }
        public void PauseGpu(){}
        public void Auto(){Released++;}
        public Snapshot ReadSnapshot(){throw new InvalidOperationException();}
        public void Dispose(){}
    }
    static void Flow(bool enabled) {
        var hw=new Simulated();
        double now=0;
        var clock=new DateTimeOffset(2000,1,1,12,0,0,TimeSpan.FromHours(8));
        string name=@"Local\FanCurveTest."+Guid.NewGuid().ToString("N");
        using(var guard=new Guard(name,name+".gate")) {
            guard.Child=Process.GetCurrentProcess();
            var c=new Controller(hw,guard,()=>now,()=>clock.AddSeconds(now));
            var cfg=Preset();cfg.UseBoardFloor=enabled;
            try {
                c.Enable(cfg);
                for(int sec=0;sec<=160;sec+=2) {
                    now=sec;
                    c.Tick(new Snapshot{Cpu=60,Gpu=50,Fan1=hw.First,Fan2=hw.Second,At=clock.AddSeconds(now).DateTime,
                        Board=sec<100?null:Frame(50,50,54,63)});
                    if(sec>=100) {
                        Check(c.Goal[0]==(enabled?3100:2200) && c.Goal[1]==(enabled?3400:2200),"bounded demand");
                        Check(c.Rate==148 && !c.FullSpeedDemand && !c.FirmwareCooling && hw.Released==0,"board-only rise");
                    }
                }
                Check(hw.First==(enabled?2400:2200) && hw.Second==hw.First,"rate budget");
                now+=2;
                c.Tick(new Snapshot{Cpu=60,Gpu=50,Fan1=hw.First,Fan2=hw.Second,At=clock.AddSeconds(now).DateTime});
                Check(c.Board.First==0 && c.Active && hw.Released==0,"channel failure cannot relinquish control");
                now+=2;
                c.Tick(new Snapshot{Cpu=60,Gpu=74,Fan1=hw.First,Fan2=hw.Second,At=clock.AddSeconds(now).DateTime,Board=Frame(99,99,99,99)});
                Check(c.Goal[0]==4500 && c.Goal[1]==4800 && c.Rate==2000,"core safety");
                clock=clock.AddHours(12);now+=2;
                c.Tick(new Snapshot{Cpu=65,Gpu=50,Fan1=hw.First,Fan2=hw.Second,At=clock.AddSeconds(now).DateTime,Board=Frame(99,99,99,99)});
                Check(!c.Active && c.ScheduledPaused && c.Board.First==0 && hw.Released==1,"night restoration");
            } finally {c.Dispose();}
        }
    }
    static void Profiles() {
        var cfg=Preset();
        Check(cfg.BoardEnabled && cfg.Profile!=null && cfg.Profile.Enabled,"embedded default");
        Check(!CurveConfig.Default().BoardEnabled,"old custom curve unchanged");
        Check(File.ReadAllText(Path.Combine(Files.Dir,"..","profiles","quiet-2200.json"))==Files.Preset(),"embedded preset differs");
        cfg.UseBoardFloor=false;
        var json=new JavaScriptSerializer();
        Check(!json.Deserialize<CurveConfig>(json.Serialize(cfg)).BoardEnabled,"disabled setting persists");
        string folder=Path.Combine(Files.Dir,"state-"+Guid.NewGuid().ToString("N"));
        string old=Path.Combine(folder,"old"),settings=Path.Combine(folder,"settings");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old,"curve-balance.json"),Files.Preset());
        File.WriteAllText(Path.Combine(old,"curve-settings.json"),json.Serialize(CurveConfig.Default()));
        File.WriteAllText(Path.Combine(old,"curve-recovery.json"),"{}");
        try {
            Files.SetStorage(settings);
            Files.ImportPrevious(old);
            Check(File.Exists(Files.Marker) && File.Exists(Files.Config) && File.ReadAllText(Files.Balanced)==Files.Preset(),"portable upgrade");
            File.WriteAllText(Files.Balanced,json.Serialize(cfg));
            Files.ImportPrevious(old);
            Check(!json.Deserialize<CurveConfig>(File.ReadAllText(Files.Balanced)).BoardEnabled,"never overwrite settings");
        } finally {Files.SetStorage(Files.Dir);}
    }
    public static void Run() {
        Parse();Hysteresis();Profiles();Flow(false);Flow(true);
        Console.WriteLine("PASS: 14 auxiliary sensors, event schema, expiry, placeholders, hysteresis, per-fan arbitration, opt-out, rate, overnight release and profile migration.");
    }
}
