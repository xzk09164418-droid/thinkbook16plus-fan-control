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
    static int Main(string[] args) {
        Thread.CurrentThread.CurrentCulture=CultureInfo.InvariantCulture;
        if(args.Length!=4 || File.Exists(Files.Marker) || File.Exists(Files.Config))return 2;
        var cfg=new JavaScriptSerializer().Deserialize<CurveConfig>(File.ReadAllText(args[1]));
        cfg.Validate();
        var lines=File.ReadAllLines(args[0]);
        int parity=int.Parse(args[3]);
        var hardware=new ReplayFans();
        double now=0;
        var begin=new DateTimeOffset(2000,1,10,12,0,0,TimeSpan.FromHours(8));
        string name=@"Local\FanCurveReplay."+Guid.NewGuid().ToString("N");
        using(var guard=new Guard(name,name+".lock"))
        using(var writer=new StreamWriter(args[2],false)) {
            guard.Child=Process.GetCurrentProcess();
            var controller=new Controller(hardware,guard,()=>now,()=>begin.AddSeconds(now));
            try {
                controller.Enable(cfg);
                writer.WriteLine("second,cpu,gpu,index,cmd1,cmd2,write1,write2,hot,transition,goal1,goal2,rate,firmware");
                int previous1=0,previous2=0;
                int step=2;
                for(int i=1+parity;i<lines.Length;i+=step) {
                    var fields=lines[i].Split(',');
                    now=(i-1-parity);
                    int cpu=int.Parse(fields[4]),gpu=(int)Math.Ceiling(double.Parse(fields[5]));
                    var s=new Snapshot {Cpu=cpu,Gpu=gpu,At=begin.AddSeconds(now).DateTime,
                        Fan1=hardware.First>0?hardware.First:int.Parse(fields[6]),
                        Fan2=hardware.Second>0?hardware.Second:int.Parse(fields[7])};
                    hardware.One=hardware.Two=false;
                    controller.Tick(s);
                    if(!controller.Active)throw new Exception("Unintended controller exit");
                    if(!controller.FirmwareCooling && CurveConfig.IsFullSpeed(cpu,gpu) &&
                        (controller.Goal==null || controller.Goal[0]!=4500 || controller.Goal[1]!=4800 || controller.Rate!=2000))
                        throw new Exception("Missed max demand");
                    if(!controller.FirmwareCooling && ((previous1!=0 && Math.Abs(hardware.First-previous1)>100) ||
                        (previous2!=0 && Math.Abs(hardware.Second-previous2)>100)))throw new Exception("RPM step exceeded");
                    previous1=hardware.First;previous2=hardware.Second;
                    step=controller.Rate>600?1:2;
                    writer.WriteLine("{0},{1},{2},{3:F4},{4},{5},{6},{7},{8},{9},{10},{11},{12:F3},{13}",i-1,cpu,gpu,
                        controller.CurveTemperature,hardware.First,hardware.Second,hardware.One?1:0,hardware.Two?1:0,
                        controller.FullSpeedDemand?1:0,controller.StartupProgress!=null?1:0,
                        controller.Goal==null?0:controller.Goal[0],controller.Goal==null?0:controller.Goal[1],
                        controller.Rate,controller.FirmwareCooling?1:0);
                }
                Console.WriteLine("Replay {0} start +{1}s: {2} writes, {3} safety releases",Path.GetFileName(args[1]),parity,hardware.Count,hardware.Releases);
            } finally {controller.Dispose();Files.Clear();}
        }
        return 0;
    }
}
