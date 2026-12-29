// Offline command replay. This executable never constructs a Backend or a live watchdog.
using System;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Web.Script.Serialization;
using ThinkBookFanCurve;

sealed class ReplayFans : IFanHardware {
    public int First,Second,Count,Releases;
    public bool One,Two;
    public void Auto(){Releases++;First=Second=0;}
    public void Write(uint id,int rpm) {
        if(rpm%100!=0)throw new Exception("Unquantized command");
        if(id==Backend.Fan1Id && rpm>=1500 && rpm<=4500){First=rpm;One=true;}
        else if(id==Backend.Fan2Id && rpm>=1900 && rpm<=4800){Second=rpm;Two=true;}
        else throw new Exception("Invalid output");
        Count++;
    }
    public void PauseGpu(){}
    public Snapshot ReadSnapshot(){throw new Exception("Offline only");}
    public void Dispose(){}
}

static class Replay {
    static int Find(string[] names,string column,int fallback) {
        for(int i=0;i<names.Length;i++)
            if(String.Equals(names[i].Trim(),column,StringComparison.OrdinalIgnoreCase))return i;
        return fallback;
    }
    static int Source(Decision v,int i) {
        if(v==null || v.Trigger!=null)return -1;
        int floor=Schedule.Padded(v.Mode)?2200:i==0?1500:1900;
        return v.Bank.Fans[i].Target<floor?-1:v.Bank.Fans[i].Winner;
    }
    static string Slots(Decision v,int i) {
        return v==null?"-1,-1,-1,-1,-1":String.Join(",",v.Bank.Fans[i].Levels);
    }
    static int Main(string[] args) {
        Thread.CurrentThread.CurrentCulture=CultureInfo.InvariantCulture;
        bool feedback=args.Length==6 && args[5]=="--recorded-tach";
        if((args.Length!=5 && !feedback) || File.Exists(Files.Marker) || File.Exists(Files.Config))return 2;
        var cfg=FanPlan.Parse(File.ReadAllText(args[1]));
        string mode=args[4].ToLowerInvariant();
        if(mode!="auto") {
            if(Array.IndexOf(Schedule.Keys,mode)<0)throw new InvalidDataException("Unknown replay mode");
            cfg.Version=2;cfg.Day=mode;
        }
        cfg.Validate();
        var lines=File.ReadAllLines(args[0]);
        if(lines.Length<3)return 3;
        var names=lines[0].Split(',');
        int cpuCol=Find(names,"cpu",Find(names,"cpuC",4)),gpuCol=Find(names,"gpu",Find(names,"gpuC",5));
        int firstCol=Find(names,"fan1",Find(names,"actual1",6)),secondCol=Find(names,"fan2",Find(names,"actual2",7));
        int timeCol=Find(names,"time",-1);
        int lenovo=Find(names,"ITS_CurrentSettingV",-1),win=Find(names,"WindowsAC",-1),table=Find(names,"ITS_FanMode",-1);
        int[] channels={Find(names,"SKTC",-1),Find(names,"SEN2",-1),Find(names,"SEN3",-1),Find(names,"SEN4",-1)};
        int parity=int.Parse(args[3]);
        var hardware=new ReplayFans();
        double now=0;
            var begin=new DateTimeOffset(2000,1,10,12,0,0,TimeSpan.FromHours(8));
        DateTimeOffset wall=begin;
        var cache=new BoardCache();
        string name=@"Local\FanCurveReplay."+Guid.NewGuid().ToString("N");
        using(var guard=new Guard(name,name+".lock"))
        using(var writer=new StreamWriter(args[2],false)) {
            guard.Child=Process.GetCurrentProcess();
            var controller=new Controller(hardware,guard,()=>now,()=>wall);
            try {
                writer.WriteLine("second,cpu,gpu,mode,cmd1,cmd2,write1,write2,forced,goal1,goal2,firmware,source1,source2,cpuSlot,gpuSlot,gpuVrSlot,railSlot,cpuVrSlot,cpuSlot2,gpuSlot2,gpuVrSlot2,railSlot2,cpuVrSlot2,emergency,actual1,actual2,backup,alarm");
                for(int i=1+parity;i<lines.Length;i++) {
                    var fields=lines[i].Split(',');
                    now=i-1-parity;
                    if(fields.Length!=names.Length)throw new InvalidDataException("Column count at row "+(i+1));
                    wall=begin;
                    if((mode=="auto" || mode=="linked") && timeCol>=0 && fields[timeCol].Contains("T")) {
                        string stamp=fields[timeCol].Trim();
                        DateTimeOffset parsed;
                        bool zone=stamp.EndsWith("Z",StringComparison.OrdinalIgnoreCase) ||
                            (stamp.Length>6 && (stamp[stamp.Length-6]=='+' || stamp[stamp.Length-6]=='-'));
                        if(!zone || !DateTimeOffset.TryParse(stamp,CultureInfo.InvariantCulture,
                            DateTimeStyles.None,out parsed))throw new InvalidDataException("ISO timestamp with offset required at row "+(i+1));
                        wall=parsed;
                    }
                    int cpu=int.Parse(fields[cpuCol]),gpu=(int)Math.Ceiling(double.Parse(fields[gpuCol]));
                    if(cpu<10 || cpu>110 || gpu<10 || gpu>105)throw new InvalidDataException("Invalid core reading");
                    for(int j=0;j<channels.Length;j++) {
                        int col=channels[j];if(col<0 || String.IsNullOrWhiteSpace(fields[col]))continue;
                        double v;
                        if(j==0)cache.SetEc(double.TryParse(fields[col],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out v)?(double?)v:null,now);
                        else {
                            var payload=System.Text.Encoding.Unicode.GetBytes(BoardFrame.Names[j]+"\0Other\0TEMP\0"+fields[col]+"\0ESIF_DATA_TEMPERATURE\0");
                            long at=(long)((now+1)*TimeSpan.TicksPerSecond);
                            cache.Accept(payload,at,at,now);
                        }
                    }
                    var sample=new Snapshot {Cpu=cpu,Gpu=gpu,At=begin.AddSeconds(now).DateTime,Board=cache.Capture(now),
                        PlatformMode=lenovo<0?null:fields[lenovo]+"/"+(table<0?"0":fields[table]),
                        WindowsChoice=win<0 || fields[win].Length==0?-1:int.Parse(fields[win]),
                        Fan1=!feedback && hardware.First>0?hardware.First:int.Parse(fields[firstCol]),
                        Fan2=!feedback && hardware.Second>0?hardware.Second:int.Parse(fields[secondCol])};
                    if(sample.Fan1<0 || sample.Fan2<0 || sample.Fan1>6500 || sample.Fan2>6500)
                        throw new InvalidDataException("Invalid tach at row "+(i+1));
                    hardware.One=hardware.Two=false;
                    if(i==1+parity)controller.Enable(cfg);
                    controller.Tick(sample);
                    if(!controller.Active)throw new Exception("Unintended exit");
                    Decision decision=controller.Selected;
                    writer.WriteLine("{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14},{15},{16},{17},{18},{19},{20}",
                        i-1,cpu,gpu,controller.Mode,hardware.First,hardware.Second,hardware.One?1:0,hardware.Two?1:0,
                        decision!=null && decision.Trigger!=null?1:0,controller.Goal==null?0:controller.Goal[0],
                        controller.Goal==null?0:controller.Goal[1],0,
                        Source(decision,0),Source(decision,1),Slots(decision,0),Slots(decision,1),controller.Emergency?1:0,
                        sample.Fan1,sample.Fan2,guard.Fault.WaitOne(0)?1:0,controller.CoolingAlarm?1:0);
                }
                Console.WriteLine("Replay {0} +{1}s: {2} writes, {3} safety releases",mode,parity,hardware.Count,hardware.Releases);
            } finally {controller.Dispose();Files.Clear();}
        }
        return 0;
    }
}
