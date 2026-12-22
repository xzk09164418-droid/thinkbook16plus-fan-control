using System;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;
using System.Threading;

namespace ThinkBookFanCurve {
    // Only four auxiliary channels have a verified fan table on the discrete-GPU model.
    internal enum ThermalInput {
        Sktc, GpuVr, FiveVolt, CpuVr, Stp, Charge, GpuVr2, Storage0, Storage1,
        Wifi, Soc, Processor, Graphics, Nvidia, Count
    }

    internal sealed class BoardFrame {
        internal const int Count=(int)ThermalInput.Count;
        internal static readonly string[] Labels={
            "EC 独显", "GPU 供电", "5V 区", "CPU 供电", "STP", "充电区", "GPU 供电 2",
            "存储 0", "存储 1", "无线网卡", "处理器平台", "处理器", "核显", "独显"
        };
        internal static readonly string[] Names={
            "SKTC","SEN2","SEN3","SEN4","SEN1","SEN5","SEN6","STG0","STG1","WIFI",
            "TCPU","TCPU(1)","TCPU(2)","NVDGX"
        };
        internal static readonly string[] Domains={
            "EC","Other","Other","Other","Other","Other","Other","Storage","Storage",
            "Wireless","MultiFunction","Processor","Graphics","Nvdgx"
        };
        internal readonly double?[] Values=new double?[Count];
        internal readonly double?[] Age=new double?[Count];
        internal readonly bool[] Rejected=new bool[Count];
        internal string TraceStatus;
        internal int ValidCount {
            get {int n=0;foreach(var v in Values)if(v.HasValue)n++;return n;}
        }
        internal string Number(int i) {
            return Values[i].HasValue?Values[i].Value.ToString("0.#",CultureInfo.InvariantCulture)+"°C":"—";
        }
        internal string Summary() {
            return "EC 独显 "+Number(0)+"     GPU 供电 "+Number(1)+"     5V 区 "+Number(2)+"     CPU 供电 "+Number(3);
        }
        internal string Diagnostics() {
            var result=new StringBuilder();
            for(int i=0;i<Count;i++) {
                if(i>0)result.Append(' ');
                result.Append(Names[i]).Append('=').Append(Values[i].HasValue?
                    Values[i].Value.ToString("0.#",CultureInfo.InvariantCulture):"-");
            }
            return result.ToString();
        }
    }

    // A fresh value is retained only for the cadence of its own source. Every capture
    // produces an independent frame, never a reference to the worker's live arrays.
    internal sealed class BoardCache {
        internal const double DriverMaxAge=45, EcMaxAge=6;
        readonly object gate=new object();
        readonly double?[] values=new double?[BoardFrame.Count];
        readonly double?[] times=new double?[BoardFrame.Count];
        readonly long[] originalTimes=new long[BoardFrame.Count];
        string state="等待 Intel DTT";
        readonly Stopwatch clock=Stopwatch.StartNew();
        internal double Now {get{return clock.Elapsed.TotalSeconds;}}
        internal void Status(string message) {lock(gate)state=message;}
        internal static bool Plausible(int i,double value) {
            if(!(value>=5 && value<=125))return false;
            // SEN4._TMP can be a constant 20 in two firmware states. SKTC may
            // return 0, 1 or a forced 35. An ambiguous value cannot raise a floor.
            if(i==(int)ThermalInput.CpuVr && value==20)return false;
            if(i==(int)ThermalInput.Sktc && value==35)return false;
            return true;
        }
        internal void SetEc(double? value,double time) {
            lock(gate) {
                times[0]=time;
                values[0]=value.HasValue && Plausible(0,value.Value)?value:null;
            }
        }
        internal bool Accept(byte[] bytes,long stamp,long nowUtc,double now) {
            if(bytes==null || bytes.Length<12 || bytes.Length>512 || bytes.Length%2!=0 ||
               bytes[bytes.Length-1]!=0 || bytes[bytes.Length-2]!=0 || stamp<=0 || nowUtc<=0)return false;
            double delay=(nowUtc-stamp)/(double)TimeSpan.TicksPerSecond;
            if(delay < -1 || delay > DriverMaxAge)return false;
            string[] f=Encoding.Unicode.GetString(bytes).Split('\0');
            if(f.Length!=6 || f[5]!="" || f[2]!="TEMP" || f[4]!="ESIF_DATA_TEMPERATURE")return false;
            int i=Array.IndexOf(BoardFrame.Names,f[0]);
            if(i<1 || f[1]!=BoardFrame.Domains[i])return false;
            double degrees;
            bool ok=double.TryParse(f[3],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out degrees)
                && Plausible(i,degrees);
            lock(gate) {
                if(stamp<=originalTimes[i])return false;
                originalTimes[i]=stamp;
                times[i]=now-Math.Max(0,delay);
                values[i]=ok?(double?)degrees:null;
            }
            return ok;
        }
        internal BoardFrame Capture() {return Capture(Now);}
        internal BoardFrame Capture(double now) {
            var frame=new BoardFrame();
            lock(gate) {
                frame.TraceStatus=state;
                for(int i=0;i<BoardFrame.Count;i++) {
                    if(!times[i].HasValue)continue;
                    double elapsed=now-times[i].Value;
                    if(elapsed<0)continue;
                    frame.Age[i]=elapsed;
                    if(elapsed>(i==0?EcMaxAge:DriverMaxAge))continue;
                    frame.Values[i]=values[i];frame.Rejected[i]=!values[i].HasValue;
                }
            }
            return frame;
        }
    }

    // Optional sources run on independent background threads. A blocked SKTC
    // request cannot hold the controller's WMI object, UI thread or watchdog lock.
    internal sealed class BoardMonitor : IDisposable {
        readonly BoardCache cache=new BoardCache();
        readonly ManualResetEvent stopped=new ManualResetEvent(false);
        readonly Thread telemetry,ec;
        static int ecReader;
        int shutdown,workers=2;
        internal BoardMonitor() {
            telemetry=new Thread(TraceLoop) {IsBackground=true,Name="FanCurve DTT"};
            ec=new Thread(EcLoop) {IsBackground=true,Name="FanCurve SKTC"};
            try {telemetry.Start();ec.Start();}
            catch {stopped.Set();throw;}
        }
        internal BoardFrame Read() {return cache.Capture();}
        void WorkerDone() {if(Interlocked.Decrement(ref workers)==0)stopped.Dispose();}
        void TraceLoop() {
            try {
                while(!stopped.WaitOne(0)) {
                    try {OemTrace.Listen(cache,stopped);}
                    catch {cache.Status("DTT 读取失败，稍后重试");}
                    if(stopped.WaitOne(10000))return;
                }
            } finally {WorkerDone();}
        }
        void EcLoop() {
            try {
                while(!stopped.WaitOne(0)) {
                    if(Interlocked.CompareExchange(ref ecReader,1,0)!=0) {
                        if(stopped.WaitOne(2000))return;
                        continue;
                    }
                    try {
                        var scope=new ManagementScope(@"\\.\root\wmi");
                        scope.Options.EnablePrivileges=true;
                        scope.Options.Timeout=TimeSpan.FromSeconds(3);
                        scope.Connect();
                        using(var search=new ManagementObjectSearcher(scope,new ObjectQuery("SELECT * FROM LENOVO_OTHER_METHOD")))
                        using(var devices=search.Get()) {
                            foreach(ManagementObject device in devices) {
                                using(device) {
                                    while(!stopped.WaitOne(0)) {
                                        double at=cache.Now;
                                        using(var args=device.GetMethodParameters("GetFeatureValue")) {
                                            args["IDs"]=0x05050000u;
                                            using(var result=device.InvokeMethod("GetFeatureValue",args,
                                                new InvokeMethodOptions {Timeout=TimeSpan.FromSeconds(3)})) {
                                                // This WMI provider can expose only value, with no ReturnValue property.
                                                if(result==null || result["value"]==null || cache.Now-at>3)
                                                    throw new InvalidOperationException();
                                                foreach(PropertyData p in result.Properties)
                                                    if(String.Equals(p.Name,"ReturnValue",StringComparison.OrdinalIgnoreCase) && p.Value is bool && !(bool)p.Value)
                                                        throw new InvalidOperationException();
                                                cache.SetEc(Convert.ToUInt32(result["value"]),at);
                                            }
                                        }
                                        if(stopped.WaitOne(2000))return;
                                    }
                                }
                                break;
                            }
                        }
                    } catch {cache.SetEc(null,cache.Now);}
                    finally {Interlocked.Exchange(ref ecReader,0);}
                    if(stopped.WaitOne(10000))return;
                }
            } finally {WorkerDone();}
        }
        public void Dispose() {
            if(Interlocked.Exchange(ref shutdown,1)==0)stopped.Set();
        }
        internal bool Join(int ms) {return telemetry.Join(ms) && ec.Join(ms);}
    }
}
