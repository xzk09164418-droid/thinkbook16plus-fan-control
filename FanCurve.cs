using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Management;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;
using System.Web.Script.Serialization;

[assembly:System.Reflection.AssemblyTitle("FanCurve")]
[assembly:System.Reflection.AssemblyVersion("0.3.0.0")]
[assembly:System.Reflection.AssemblyFileVersion("0.3.0.0")]

namespace ThinkBookFanCurve {
    public sealed class PointConfig {
        public double Temperature {get;set;}
        public int Fan1 {get;set;}
        public int Fan2 {get;set;}
    }
    public sealed class CurveConfig {
        public int Offset {get;set;}
        public List<PointConfig> Points {get;set;}
        public BalancedProfile Profile {get;set;}
        public bool? UseBoardFloor {get;set;}
        internal bool BoardEnabled {get{return UseBoardFloor??(Profile!=null);}}
        public const int CpuFullSpeed=82, GpuFullSpeed=74;
        public static bool IsFullSpeed(double cpu,double gpu) {return cpu>=CpuFullSpeed || gpu>=GpuFullSpeed;}
        public static CurveConfig Default() {
            return new CurveConfig {Offset=5, Points=new List<PointConfig> {
                new PointConfig {Temperature=30, Fan1=2000, Fan2=2400},
                new PointConfig {Temperature=40, Fan1=2300, Fan2=2700},
                new PointConfig {Temperature=50, Fan1=2600, Fan2=2900},
                new PointConfig {Temperature=60, Fan1=2800, Fan2=3100},
                new PointConfig {Temperature=70, Fan1=3600, Fan2=3900},
                new PointConfig {Temperature=80, Fan1=4200, Fan2=4500},
                new PointConfig {Temperature=90, Fan1=4400, Fan2=4700},
                new PointConfig {Temperature=100, Fan1=4500, Fan2=4800},
                new PointConfig {Temperature=110, Fan1=4500, Fan2=4800}
            }};
        }
        public void Validate() {
            if(Offset<0 || Offset>15 || Points==null || Points.Count!=9)
                throw new Exception("偏移需为 0–15°C，曲线需包含 30–110°C 的 9 个节点。");
            if(Profile!=null)Profile.Validate();
            int previous1=0,previous2=0;
            for(int i=0;i<Points.Count;i++) {
                PointConfig p=Points[i];
                if(p==null || !(p.Temperature>=30 && p.Temperature<=110) || p.Temperature!=Math.Round(p.Temperature) ||
                   (Profile==null && p.Temperature!=30+10*i) ||
                   (Profile!=null && ((i==0 && p.Temperature!=30) || (i>0 && p.Temperature<=Points[i-1].Temperature) ||
                   (i==8 && p.Temperature!=82))))throw new Exception("温度节点不符合当前曲线，必须严格递增。");
                if(p.Fan1<1500 || p.Fan1>4500 || p.Fan2<1900 || p.Fan2>4800 || p.Fan1<previous1 || p.Fan2<previous2)
                    throw new Exception("转速需随温度不下降。风扇 1：1500–4500；风扇 2：1900–4800 RPM。");
                if(Profile!=null && (p.Fan1>4400 || p.Fan2>4700))
                    throw new Exception("平衡曲线最高 4400 / 4700 RPM，全速保留给温度保护。");
                if(p.Temperature>=100 && (p.Fan1!=4500 || p.Fan2!=4800))throw new Exception("100°C 和 110°C 节点需为 4500 / 4800 RPM。");
                previous1=p.Fan1;previous2=p.Fan2;
            }
        }
        public int[] Target(double cpu, double gpu) {
            if (IsFullSpeed(cpu,gpu)) return new [] {4500,4800};
            if(Profile!=null)return BalancedProfile.At(this,Profile.Combine(cpu,gpu)+Offset);
            double t=Math.Max(cpu,gpu)+Offset;
            PointConfig low=Points[0], high=Points[0];
            if (t>=Points[Points.Count-1].Temperature) low=high=Points[Points.Count-1];
            else {
                for(int i=1;i<Points.Count;i++) {
                    if(t<=Points[i].Temperature) {low=Points[i-1];high=Points[i];break;}
                }
            }
            double f=low==high?0:Math.Max(0,Math.Min(1,(t-low.Temperature)/(high.Temperature-low.Temperature)));
            // Reserve full speed for the unshifted CPU/GPU thresholds; offset and rounding cannot trigger it early.
            return new [] {Math.Min(4400,(int)(Math.Ceiling((low.Fan1+(high.Fan1-low.Fan1)*f)/100)*100)),
                          Math.Min(4700,(int)(Math.Ceiling((low.Fan2+(high.Fan2-low.Fan2)*f)/100)*100))};
        }
    }
    // The measured profile has an embedded default. The editable curve keeps
    // its fixed nodes and arithmetic mean control. All emergency thresholds stay independent.
    public sealed class BalancedProfile {
        public int Version {get;set;}
        public bool Enabled {get;set;}
        public string Kind {get;set;}
        public double Lead {get;set;}
        public double Weight {get;set;}
        public double Pre {get;set;}
        public double Up {get;set;}
        public double Down {get;set;}
        public void Validate() {
            if(Version!=1 || !new[]{"cpu","gpu","max","blend","instant","mean180"}.Contains(Kind) ||
               !(Lead>=0 && Lead<=16 && Weight>=0 && Weight<=1 && Pre>=0 && Pre<=30 &&
                 Up>=0 && Up<=180 && Down>=0 && Down<=180))
                throw new Exception("平衡曲线参数无效。");
        }
        public double Combine(double cpu,double gpu) {
            if(Kind=="cpu")return cpu;
            if(Kind=="gpu")return gpu+Lead;
            if(Kind=="blend")return Weight*cpu+(1-Weight)*(gpu+Lead);
            return Math.Max(cpu,gpu+Lead);
        }
        static int Y(PointConfig p,int fan) {return fan==0?p.Fan1:p.Fan2;}
        static double Slope(List<PointConfig> p,int i,int fan) {
            return (Y(p[i+1],fan)-Y(p[i],fan))/(p[i+1].Temperature-p[i].Temperature);
        }
        // Shape-preserving piecewise cubic Hermite interpolation (PCHIP).
        static double Tangent(List<PointConfig> p,int i,int fan) {
            int last=p.Count-1;
            if(i==0 || i==last) {
                int a=i==0?0:last-1,b=i==0?1:last-2;
                double h=p[a+1].Temperature-p[a].Temperature,k=p[b+1].Temperature-p[b].Temperature;
                double m=Slope(p,a,fan);
                return Math.Max(0,Math.Min(3*m,((2*h+k)*m-h*Slope(p,b,fan))/(h+k)));
            }
            double left=Slope(p,i-1,fan),right=Slope(p,i,fan);
            if(left<=0 || right<=0)return 0;
            double before=p[i].Temperature-p[i-1].Temperature,after=p[i+1].Temperature-p[i].Temperature;
            double a1=2*after+before,a2=after+2*before;
            return (a1+a2)/(a1/left+a2/right);
        }
        public static double Interpolate(List<PointConfig> p,double x,int fan) {
            if(x<=p[0].Temperature)return Y(p[0],fan);
            if(x>=p[p.Count-1].Temperature)return Y(p[p.Count-1],fan);
            int i=0;while(x>p[i+1].Temperature)i++;
            double h=p[i+1].Temperature-p[i].Temperature;
            double t=(x-p[i].Temperature)/h,u=1-t;
            double lo=Y(p[i],fan),hi=Y(p[i+1],fan);
            double v=(1+2*t)*u*u*lo+(1+2*u)*t*t*hi+h*t*u*(u*Tangent(p,i,fan)-t*Tangent(p,i+1,fan));
            return Math.Min(hi,Math.Max(lo,v));
        }
        public static int Round(double rpm) {return (int)Math.Round(rpm/100,MidpointRounding.AwayFromZero)*100;}
        public static int[] At(CurveConfig c,double t) {
            return new[]{Math.Min(4400,Round(Interpolate(c.Points,t,0))),Math.Min(4700,Round(Interpolate(c.Points,t,1)))};
        }
    }

    public sealed class MeasuredControl {
        double last=double.NaN,cpu,gpu,filtered,fastCpu,fastGpu,warmCpu,warmGpu;
        public double Index {get;private set;}
        public bool Protecting {get;private set;}
        public void Reset() {last=double.NaN;Index=0;Protecting=false;}
        static double Follow(double old,double input,double dt,double tau) {
            return tau<=0?input:old+(input-old)*(1-Math.Exp(-dt/tau));
        }
        public void Observe(double now,Snapshot s,CurveConfig c,TemperatureAverage average) {
            var fit=c.Profile;
            double dt=now-last;
            if(double.IsNaN(last) || dt<0 || dt>6) {
                cpu=warmCpu=fastCpu=s.Cpu;gpu=warmGpu=fastGpu=s.Gpu;
                filtered=fit.Combine(cpu,gpu);
            } else {
                fastCpu=Follow(fastCpu,s.Cpu,dt,3);fastGpu=Follow(fastGpu,s.Gpu,dt,3);
                warmCpu=Follow(warmCpu,s.Cpu,dt,6);warmGpu=Follow(warmGpu,s.Gpu,dt,6);
                cpu=Follow(cpu,s.Cpu,dt,fit.Pre);gpu=Follow(gpu,s.Gpu,dt,fit.Pre);
                double v=fit.Combine(cpu,gpu);
                filtered=Follow(filtered,v,dt,v>=filtered?fit.Up:fit.Down);
            }
            last=now;
            Index=(fit.Kind=="mean180"?Math.Max(average.Cpu,average.Gpu):filtered)+c.Offset;
        }
        public int[] Demand(CurveConfig c,int[] ramp,int[] previous) {
            // This is the desired endpoint only. Every nonzero write goes through FanRamp.
            double warmest=Math.Max(fastCpu,fastGpu+8);
            double sustained=Math.Max(warmCpu,warmGpu+8);
            double guard=warmest>=80?warmest:Math.Max(sustained,warmest-1.5);
            double x=Math.Max(0,Math.Min(1,(guard-71)/10));
            double safety=x*x*(3-2*x);
            int[] demand=ramp==null?BalancedProfile.At(c,Index):(int[])ramp.Clone();
            Protecting=false;
            for(int fan=0;fan<2;fan++) {
                int floor=x<=0?0:BalancedProfile.Round(1700+fan*300+2700*safety);
                if(previous!=null) {
                    int old=previous[fan];
                    // An additional WMI write can briefly accelerate the fan even for a small change.
                    if(ramp==null && Math.Abs(BalancedProfile.Interpolate(c.Points,Index,fan)-old)<115)
                        demand[fan]=old;
                }
                if(floor>demand[fan]) {
                    demand[fan]=floor;
                    if(previous==null || floor>previous[fan])Protecting=true;
                }
            }
            return demand;
        }
    }
    public sealed class Snapshot {
        internal BoardFrame Board;
        public int Cpu, Gpu, Fan1, Fan2;
        public DateTime At;
    }
    // Describes actual tachometer observations only, never substitutes a forecast for feedback.
    public sealed class FeedbackWindow {
        readonly List<Snapshot> recent=new List<Snapshot>();
        DateTime lastChange=DateTime.MinValue;
        public void Clear() {recent.Clear();lastChange=DateTime.MinValue;}
        public string Add(Snapshot s) {
            if(recent.Count>0) {
                var last=recent[recent.Count-1];
                double gap=(s.At-last.At).TotalSeconds;
                if(gap<=0 || gap>5)Clear();
                else if(s.Fan1!=last.Fan1 || s.Fan2!=last.Fan2)lastChange=s.At;
            }
            recent.Add(s);
            while(recent.Count>1 && (s.At-recent[0].At).TotalSeconds>=30)recent.RemoveAt(0);
            double span=(s.At-recent[0].At).TotalSeconds;
            if((s.At-lastChange).TotalSeconds<6)return "转速变化中";
            if(span<6)return "观察中";
            if(span<27.5 || recent.Count<13 || recent.Any(v=>v.Fan1!=s.Fan1 || v.Fan2!=s.Fan2))
                return "转速稳定";
            return Stable(v=>v.Cpu) && Stable(v=>v.Gpu)?"温度和转速稳定":"转速稳定";
        }
        bool Stable(Func<Snapshot,double> temp) {
            var first=recent[0].At;var last=recent[recent.Count-1].At;
            double meanTime=recent.Average(v=>(v.At-first).TotalSeconds);
            double numerator=0,denominator=0;
            foreach(var v in recent) {
                double t=(v.At-first).TotalSeconds-meanTime;
                numerator+=t*temp(v);denominator+=t*t;
            }
            return denominator>0 && Math.Abs(numerator/denominator)<=.03 &&
                Math.Abs(recent.Where(v=>(v.At-first).TotalSeconds<10).Average(temp)-
                    recent.Where(v=>(last-v.At).TotalSeconds<10).Average(temp))<=1;
        }
    }
    // Timestamped rolling samples; long sampling gaps discard stale history.
    public sealed class TemperatureAverage {
        readonly Queue<Snapshot> samples=new Queue<Snapshot>();
        public double Cpu {get;private set;}
        public double Gpu {get;private set;}
        DateTime last=DateTime.MinValue;
        public void Clear() {samples.Clear();last=DateTime.MinValue;Cpu=Gpu=0;}
        public void Add(Snapshot sample) {
            if(last!=DateTime.MinValue && (sample.At<last || (sample.At-last).TotalSeconds>15)) Clear();
            if(sample.At==last)return;
            last=sample.At;
            samples.Enqueue(sample);
            while(samples.Count>0 && (sample.At-samples.Peek().At).TotalSeconds>=180) samples.Dequeue();
            Cpu=samples.Average(x=>(double)x.Cpu);Gpu=samples.Average(x=>(double)x.Gpu);
        }
        public int[] Target(CurveConfig config,Snapshot current) {
            Add(current);
            return CurveConfig.IsFullSpeed(current.Cpu,current.Gpu) ? new [] {4500,4800} : config.Target(Cpu,Gpu);
        }
    }
    public sealed class GpuTemperatureException : Exception {
        public GpuTemperatureException(string message,Exception inner=null):base(message,inner) {}
    }
    public static class GpuTemperature {
        public static int Parse(string output) {
            int gpu=-1;
            foreach(string line in output.Split(new [] {'\r','\n'},StringSplitOptions.RemoveEmptyEntries)) {
                int value;
                decimal degrees;
                if(!decimal.TryParse(line.Trim(),System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture,out degrees) || degrees<10 || degrees>105)
                    throw new GpuTemperatureException("NVIDIA 温度数据无效。");
                // Round up so a fractional reading never understates the GPU temperature.
                value=(int)Math.Ceiling(degrees);
                gpu=Math.Max(gpu,value);
            }
            if(gpu<0)throw new GpuTemperatureException("NVIDIA 未返回温度数据。");
            return gpu;
        }
        public static int Read() {
            try {
                string smi=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"nvidia-smi.exe");
                var psi=new ProcessStartInfo(smi,"--query-gpu=temperature.gpu --format=csv,noheader,nounits") {
                    CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true
                };
                using(var p=Process.Start(psi)) {
                    var output=new System.Text.StringBuilder();
                    p.OutputDataReceived+=(s,e)=> {if(e.Data!=null)output.AppendLine(e.Data);};
                    p.ErrorDataReceived+=(s,e)=>{};
                    p.BeginOutputReadLine();p.BeginErrorReadLine();
                    if(!p.WaitForExit(2500)) {try {p.Kill();}catch{}throw new GpuTemperatureException("GPU 温度读取超时。");}
                    p.WaitForExit(); // Drain asynchronous output after the process has exited.
                    if(p.ExitCode!=0)throw new GpuTemperatureException("NVIDIA 温度读取失败，退出码 "+p.ExitCode+"。");
                    return Parse(output.ToString());
                }
            }catch(GpuTemperatureException) {throw;}
            catch(Exception ex) {throw new GpuTemperatureException("GPU 温度读取不可用："+ex.Message,ex);}
        }
    }
    // nvml.h: NVML_FI_DEV_GPU_TEMP uses nvmlFieldValue_t with a double in degrees C.
    // The vendor DLL is supplied with the DCH driver. Never load a copy from the app directory.
    internal sealed class NvmlTemperature {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Field {
            public uint Id,Scope;
            public long Timestamp,Latency;
            public int Type,Result;
            public double Value;
        }
        const uint GpuTemp=308;
        const long EpochTicks=621355968000000000L;
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetCount_v2(out uint count);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index,out IntPtr device);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetFieldValues(IntPtr device,int count,ref Field field);

        bool initialized;
        static void Check(int code,string query) {
            if(code!=0)throw new GpuTemperatureException("NVML "+query+" 错误 "+code);
        }
        internal static int Validate(Field f,long nowUs) {
            Check(f.Result,"GPU_TEMP");
            if(f.Id!=GpuTemp || f.Type!=0 || !(f.Value>=10 && f.Value<=105))
                throw new GpuTemperatureException("NVML 温度数据无效。");
            if(f.Timestamp<nowUs-2500000 || f.Timestamp>nowUs+1000000)
                throw new GpuTemperatureException("NVML 温度时间戳无效。");
            return (int)Math.Ceiling(f.Value);
        }
        internal int Read() {
            if(!initialized) {Check(nvmlInit_v2(),"init");initialized=true;}
            uint count;
            Check(nvmlDeviceGetCount_v2(out count),"count");
            if(count==0)throw new GpuTemperatureException("NVML 未发现显卡。");
            int hottest=0;
            for(uint index=0;index<count;index++) {
                IntPtr device;
                Check(nvmlDeviceGetHandleByIndex_v2(index,out device),"device");
                var field=new Field {Id=GpuTemp,Result=-1};
                Check(nvmlDeviceGetFieldValues(device,1,ref field),"read");
                hottest=Math.Max(hottest,Validate(field,(DateTime.UtcNow.Ticks-EpochTicks)/10));
            }
            return hottest;
        }
        internal void Close() {
            if(!initialized)return;
            initialized=false;nvmlShutdown();
        }
    }

    internal sealed class GpuReader {
        readonly object sync=new object();
        readonly Func<int> primary,backup;
        readonly Action close;
        readonly int timeout;
        Task pending;
        bool closing;
        int generation;
        // A snapshot is rejected by the UI after 5 s. Reserve time for the
        // three WMI reads and dispatch, even on the last in-budget attempt.
        const int GpuBudgetMs=4250;
        string source;
        public GpuReader():this(new NvmlTemperature()) {}
        GpuReader(NvmlTemperature nvml):this(nvml.Read,GpuTemperature.Read,nvml.Close,1000) {}
        internal GpuReader(Func<int> read,Func<int> fallback,Action stop,int timeoutMs) {
            primary=read;backup=fallback;close=stop;timeout=timeoutMs;
        }
        void SetSource(string value,string reason) {
            if(source==value)return;
            source=value;Files.Log("GPU_SOURCE "+value+reason);
        }
        // At most one outstanding native call, including cleanup. Never reuse a late result.
        // Driver stalls must not block the UI, the watchdog or the next fallback query.
        public void Pause() {
            lock(sync){generation++;ClosePending();}
        }
        void ClosePending() {
            if(pending==null || closing)return;
            closing=true;
            pending=pending.ContinueWith(t=>{
                if(t.IsFaulted)t.Exception.Handle(ex=>true);
                try {close();} catch(Exception ex) {Files.Log("NVML_CLOSE: "+ex.Message);}
            },TaskScheduler.Default);
        }
        bool TryNative(int request,int wait,out int degrees,out string reason) {
            degrees=0;reason="NVML 正忙";
            Task<int> query;
            lock(sync) {
                if(generation!=request || wait<=0 || (pending!=null && !pending.IsCompleted))return false;
                closing=false;
                pending=query=Task.Factory.StartNew(primary,CancellationToken.None,TaskCreationOptions.None,TaskScheduler.Default);
            }
            try {
                if(query.Wait(wait)) {
                    degrees=query.Result;
                    if(degrees<10 || degrees>105)throw new GpuTemperatureException("NVML 温度越界。");
                    lock(sync) {
                        if(generation==request && pending==query)return true;
                    }
                    reason="本轮采样已取消";
                } else reason="NVML 读取超时";
            } catch(Exception ex) {reason=ex.GetBaseException().Message;}
            lock(sync) {
                if(pending==query)ClosePending();
            }
            return false;
        }
        void CheckGeneration(int request) {
            lock(sync) {
                if(request!=generation)throw new GpuTemperatureException("本轮采样已取消。");
            }
        }
        public int Read() {
            var clock=Stopwatch.StartNew();
            int degrees,request;string reason;
            lock(sync)request=generation;
            if(TryNative(request,timeout,out degrees,out reason)) {
                SetSource("NVML","");return degrees;
            }
            CheckGeneration(request);
            try {
                degrees=backup();
                CheckGeneration(request);
                if(degrees<10 || degrees>105)throw new GpuTemperatureException("备用温度越界。");
                SetSource("nvidia-smi"," reason="+reason);return degrees;
            } catch(Exception ex) {
                CheckGeneration(request);
                // Both interfaces share the driver. A brief device wake can time
                // out both. Reopen once only if cleanup finished and time remains.
                Task cleanup;
                lock(sync)cleanup=closing?pending:null;
                int left=GpuBudgetMs-(int)clock.ElapsedMilliseconds;
                if(cleanup!=null && !cleanup.IsCompleted && left>100)
                    cleanup.Wait(Math.Min(200,left-100));
                left=GpuBudgetMs-(int)clock.ElapsedMilliseconds;
                string retry="剩余时间不足";
                if(left>=100 && TryNative(request,Math.Min(timeout,left),out degrees,out retry)) {
                    CheckGeneration(request);
                    if(clock.ElapsedMilliseconds<=GpuBudgetMs) {
                        Files.Log("GPU_FRESH_RETRY: NVML recovered in "+clock.ElapsedMilliseconds+
                                  " ms; first="+reason+"; smi="+ex.Message);
                        SetSource("NVML","");return degrees;
                    }
                    retry="超过本轮读取时间";
                }
                throw new GpuTemperatureException(reason+"；nvidia-smi："+ex.Message+"；新读数："+retry,ex);
            }
        }
    }
    public sealed class GpuRecovery {
        public bool Waiting {get;private set;}
        public bool ResumeRequested {get;private set;}
        public int HealthyCount {get;private set;}
        public double NextAttempt {get;private set;}
        int failures;double firstHealthy,lastHealthy=double.NaN;
        public void Cancel() {Waiting=ResumeRequested=false;HealthyCount=failures=0;NextAttempt=0;lastHealthy=double.NaN;}
        public bool Due(double now) {return !Waiting || now>=NextAttempt;}
        public void Fail(double now,bool wantsControl) {
            Waiting=true;ResumeRequested|=wantsControl;HealthyCount=0;lastHealthy=double.NaN;
            failures=Math.Min(failures+1,4);NextAttempt=now+Math.Min(60,10*Math.Pow(2,failures-1));
        }
        public bool Healthy(double now) {
            if(!Waiting || !Due(now))return false;
            if(double.IsNaN(lastHealthy) || now-lastHealthy>6 || now<lastHealthy) {HealthyCount=0;firstHealthy=now;}
            HealthyCount++;lastHealthy=now;NextAttempt=now+2;
            return HealthyCount>=3 && now-firstHealthy>=4;
        }
    }
    public interface IFanHardware : IDisposable {
        void Auto();
        void Write(uint id,int value);
        Snapshot ReadSnapshot();
        void PauseGpu();
    }
    public sealed class Backend : IFanHardware {
        readonly GpuReader gpuReader=new GpuReader();
        public void PauseGpu() {gpuReader.Pause();}
        readonly object sync = new object();
        public const uint Fan1Id=0x04030001, Fan2Id=0x04030002, CpuId=0x05040000;
        readonly ManagementScope scope;
        ManagementObject device;
        public Backend() {
            scope=new ManagementScope(@"\\.\root\wmi");
            scope.Options.EnablePrivileges=true;
            scope.Options.Timeout=TimeSpan.FromSeconds(3);
            scope.Connect();
            using(var search=new ManagementObjectSearcher(scope,new ObjectQuery("SELECT * FROM LENOVO_OTHER_METHOD"))) {
                foreach(ManagementObject item in search.Get()) {device=item;break;}
            }
            if(device==null) throw new Exception("联想 WMI 接口不可用。");
        }
        public static void CheckMachine() {
            using(var search=new ManagementObjectSearcher("SELECT Manufacturer,Model FROM Win32_ComputerSystem")) {
                bool ok=false;
                foreach(ManagementObject item in search.Get())
                    ok=Convert.ToString(item["Manufacturer"]).Trim()=="LENOVO" && Convert.ToString(item["Model"]).StartsWith("21LE");
                if(!ok) throw new Exception("此版本仅针对实测的 LENOVO 21LE。");
            }
            using(var search=new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS")) {
                foreach(ManagementObject item in search.Get())
                    if(Convert.ToString(item["SMBIOSBIOSVersion"])!="NJCN66WW") throw new Exception("BIOS 版本与实测 NJCN66WW 不符，未启用控制。");
            }
        }
        public int Read(uint id) {
            lock(sync) {
            using(var input=device.GetMethodParameters("GetFeatureValue")) {
                input["IDs"]=id;
                using(var output=device.InvokeMethod("GetFeatureValue",input,new InvokeMethodOptions {Timeout=TimeSpan.FromSeconds(3)})) {
                    if(output==null || output["value"]==null) throw new Exception("WMI 未返回有效数据。");
                    return checked((int)Convert.ToUInt32(output["value"]));
                }
            }
        }
        }
        public void Write(uint id, int value) {
            lock(sync) {
            if(id!=Fan1Id && id!=Fan2Id) throw new Exception("未允许的写入接口。");
            if(value!=0 && (value%100!=0 || value<(id==Fan1Id?1500:1900) || value>(id==Fan1Id?4500:4800)))
                throw new Exception("目标 RPM 超出本机已确认范围。");
            using(var input=device.GetMethodParameters("SetFeatureValue")) {
                input["IDs"]=id;input["value"]=(uint)value;
                using(var output=device.InvokeMethod("SetFeatureValue",input,new InvokeMethodOptions {Timeout=TimeSpan.FromSeconds(3)})) {}
            }
        }
        }
        public void Auto() {
            try { SendAuto(); }
            catch(Exception first) {
                // Retry both failed commands with a new WMI object, as the watchdog does.
                try { using(var fresh=new Backend()) fresh.SendAuto(); }
                catch(Exception retry) { throw new Exception("自动恢复重试失败："+retry.GetBaseException().Message, retry); }
                Files.Log("AUTO: restored via fresh WMI connection after "+first.GetBaseException().Message);
            }
        }
        void SendAuto() {
            // On NJCN66WW, either zero target sends the shared EC command 0x46/0x84.
            Exception failure=null;
            try {Write(Fan1Id,0);} catch(Exception ex) {failure=ex;}
            try {Write(Fan2Id,0);} catch(Exception ex) {if(failure!=null) throw new Exception("两个自动恢复命令均失败。",ex);return;}
            // One successful 0x84 command restores both fans on this exact firmware.
        }
        public Snapshot ReadSnapshot() {
            int gpu=gpuReader.Read();
            int cpu=Read(CpuId), fan1=Read(Fan1Id), fan2=Read(Fan2Id);
            if(cpu<10 || cpu>110 || gpu<10 || gpu>105 || fan1<0 || fan1>6500 || fan2<0 || fan2>6500)
                throw new Exception("温度或转速读数超出合理范围。");
            return new Snapshot {Cpu=cpu,Gpu=gpu,Fan1=fan1,Fan2=fan2,At=DateTime.Now};
        }
        public void Dispose() {PauseGpu();lock(sync) {if(device!=null) {device.Dispose();device=null;}}}
    }
    public static class Files {
        public static readonly string Dir=AppDomain.CurrentDomain.BaseDirectory;
        static string state=Dir;
        public static string Marker {get{return Path.Combine(state,"curve-recovery.json");}}
        public static string Config {get{return Path.Combine(state,"curve-settings.json");}}
        public static string Balanced {get{return Path.Combine(state,"curve-balance.json");}}
        public static string LogPath {get{return Path.Combine(state,"curve.log");}}
        internal static string Preset() {
            using(var stream=typeof(Files).Assembly.GetManifestResourceStream("FanCurve.Preset")) {
                if(stream==null)throw new InvalidDataException("缺少内置平衡曲线。");
                using(var reader=new StreamReader(stream))return reader.ReadToEnd();
            }
        }
        // Diagnostics and offline tests retain an isolated executable directory.
        // No executable code is loaded from the user data directory.
        internal static void UseUserStorage() {
            string home=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if(String.IsNullOrEmpty(home))throw new IOException("无法定位本地应用数据目录。");
            SetStorage(Path.Combine(home,"ThinkBookFanCurve","21LE"));
        }
        internal static void SetStorage(string path) {
            Directory.CreateDirectory(path);
            state=path;
        }
        internal static void ImportPrevious(string source) {
            // Never overwrite an existing user profile. An uncleared legacy
            // marker must block automatic startup until firmware is restored.
            foreach(string target in new[]{Marker,Config,Balanced}) {
                var legacy=Path.Combine(source,Path.GetFileName(target));
                if(File.Exists(legacy) && !File.Exists(target))File.Copy(legacy,target,false);
            }
        }
        public static void Log(string message) {
            try {
                if(File.Exists(LogPath) && new FileInfo(LogPath).Length>1024*1024) File.Copy(LogPath,LogPath+".previous",true);
                if(File.Exists(LogPath) && new FileInfo(LogPath).Length>1024*1024) File.WriteAllText(LogPath,"");
                File.AppendAllText(LogPath,DateTime.Now.ToString("o")+" "+message+Environment.NewLine);
            } catch {}
        }
        public static void Mark() {
            File.WriteAllText(Marker,"{\"Model\":\"21LE\",\"BIOS\":\"NJCN66WW\",\"ManualControlMayBeActive\":true}");
        }
        public static void Clear() {
            if(File.Exists(Marker))File.Delete(Marker);
            var old=Path.Combine(Dir,"curve-recovery.json");
            if(!String.Equals(old,Marker,StringComparison.OrdinalIgnoreCase) && File.Exists(old))File.Delete(old);
        }
    }
    public sealed class Guard : IDisposable {
        public readonly EventWaitHandle Pulse, Armed, Fault, Ready, Stop;
        public readonly Mutex Gate;
        public Process Child;
        readonly string name;
        public Guard(string eventBase):this(eventBase,@"Local\FanCurve21LE.Hardware") {}
        internal Guard(string eventBase,string gateName) {
            name=eventBase;
            Pulse=new EventWaitHandle(false,EventResetMode.AutoReset,name+".pulse");
            Armed=new EventWaitHandle(false,EventResetMode.ManualReset,name+".armed");
            Fault=new EventWaitHandle(false,EventResetMode.ManualReset,name+".fault");
            Ready=new EventWaitHandle(false,EventResetMode.ManualReset,name+".ready");
            Stop=new EventWaitHandle(false,EventResetMode.ManualReset,name+".stop");
            Gate=new Mutex(false,gateName);
        }
        public bool Lock(int milliseconds) {
            try {return Gate.WaitOne(milliseconds);} catch(AbandonedMutexException) {return true;}
        }
        public void Start() {
            Ready.Reset();Stop.Reset();
            string exe=Application.ExecutablePath;
            Child=Process.Start(new ProcessStartInfo(exe,"--watchdog "+Process.GetCurrentProcess().Id+" "+name) {
                UseShellExecute=false,CreateNoWindow=true
            });
            if(!Ready.WaitOne(5000) || Child.HasExited) throw new Exception("异常退出保护进程未能启动。");
        }
        public bool Alive {get {return Child!=null && !Child.HasExited;}}
        public static int WaitForActivity(bool armed,WaitHandle pulse,WaitHandle parentExited,WaitHandle stop,WaitHandle arm) {
            // Observe Arm itself: a pulse can be consumed just before the caller arms the watchdog.
            return WaitHandle.WaitAny(armed?new [] {pulse,parentExited,stop}:new [] {pulse,parentExited,stop,arm},armed?500:Timeout.Infinite);
        }
        public static int Watch(int parentId,string eventBase) {
            try {return WatchWithGate(parentId,eventBase,@"Local\FanCurve21LE.Hardware");}
            finally {OemTrace.CleanAfterExit();}
        }
        internal static int WatchWithGate(int parentId,string eventBase,string gateName) {
            // A late child must not recreate a new, permanently idle session
            // after its parent has abandoned the 5 s startup handshake. Keep
            // the original stop event open across the construction race.
            EventWaitHandle ownerStop;
            try {ownerStop=EventWaitHandle.OpenExisting(eventBase+".stop");}
            catch(WaitHandleCannotBeOpenedException){return 0;}
            using(ownerStop) {
                if(ownerStop.WaitOne(0))return 0;
                return WatchSession(parentId,eventBase,gateName);
            }
        }
        static int WatchSession(int parentId,string eventBase,string gateName) {
            using(var guard=new Guard(eventBase,gateName)) {
                Process parent;
                try {parent=Process.GetProcessById(parentId);} catch {return 1;}
                var age=Stopwatch.StartNew();
                using(var parentExited=new EventWaitHandle(false,EventResetMode.ManualReset)) {
                parentExited.SafeWaitHandle=new Microsoft.Win32.SafeHandles.SafeWaitHandle(parent.Handle,false);
                guard.Ready.Set();
                while(true) {
                    bool alive;
                    try {alive=!parent.HasExited;} catch {alive=false;}
                    int signal=WaitForActivity(guard.Armed.WaitOne(0),guard.Pulse,parentExited,guard.Stop,guard.Armed);
                    if(signal==0 || signal==3)age.Restart();
                    if(signal==1 || signal==2)alive=false;
                    bool armed=guard.Armed.WaitOne(0);
                    if(!armed) {age.Restart();if(!alive) break;continue;}
                    if(alive && age.ElapsedMilliseconds<12000) continue;
                    guard.Fault.Set();
                    // Lock + fault prevents the UI from writing a manual target after this restore.
                    if(!guard.Lock(5000)) continue;
                    try {
                        using(var backend=new Backend())backend.Auto();
                        guard.Armed.Reset();Files.Clear();
                        Files.Log("WATCHDOG: automatic control restore commands sent.");
                    } catch(Exception ex) {Files.Log("WATCHDOG restore failed: "+ex.Message);Thread.Sleep(1000);}
                    finally {guard.Gate.ReleaseMutex();}
                    if(!alive && !guard.Armed.WaitOne(0)) break;
                }
                }
                parent.Dispose();
            }
            return 0;
        }
        public void Dispose() {if(Child!=null)Stop.Set();Pulse.Dispose();Armed.Dispose();Fault.Dispose();Ready.Dispose();Stop.Dispose();Gate.Dispose();if(Child!=null)Child.Dispose();}
    }
    public sealed class RpmDeviationMonitor {
        // WMI reports 100 RPM steps. Only persistent underspeed can request a correction.
        // Do not try to suppress a firmware speed-up or the transient overshoot after a write.
        sealed class Fan {
            internal int Count;
            internal double Duration;
            internal bool Due;
            double first,last=double.NaN;
            int target;
            public void Reset() {Count=0;Duration=0;Due=false;last=double.NaN;}
            public void Observe(double now,double age,int requested,int actual) {
                Due=false;
                if(target!=requested || now<last || now-last>6)Reset();
                target=requested;
                if(now==last)return;
                bool stalled=actual==0;
                if(age<(stalled?6:10) || requested-actual<300) {Reset();return;}
                if(Count==0)first=now;
                last=now;Count++;Duration=now-first;
                Due=stalled ? Count>=2 && Duration>=1.5 : Count>=3 && Duration>=3.5;
            }
        }
        readonly Fan first=new Fan(),second=new Fan();
        public int Count {get {return Math.Max(first.Count,second.Count);}}
        public double Duration {get {return Math.Max(first.Duration,second.Duration);}}
        public bool Fan1Due {get {return first.Due;}}
        public bool Fan2Due {get {return second.Due;}}
        public void Reset() {first.Reset();second.Reset();}
        public bool Observe(double now,double age,int target1,int target2,int actual1,int actual2) {
            return Observe(now,age,age,target1,target2,actual1,actual2);
        }
        public bool Observe(double now,double age1,double age2,int target1,int target2,int actual1,int actual2) {
            first.Observe(now,age1,target1,actual1);
            second.Observe(now,age2,target2,actual2);
            return Fan1Due || Fan2Due;
        }
        public void Wrote(bool fan1,bool fan2) {if(fan1)first.Reset();if(fan2)second.Reset();}
    }
    public sealed class StartupTransition {
        public enum Stage { Sampling, Ramping, Complete }
        public Stage Phase {get;private set;}
        public double Started {get;private set;}
        public double RampStarted {get;private set;}
        public int Count {get;private set;}
        public double CpuMean {get;private set;}
        public double GpuMean {get;private set;}
        public double Fan1Mean {get;private set;}
        public double Fan2Mean {get;private set;}
        public int[] EndTarget {get;private set;}
        double cpuSum,gpuSum,fan1Sum,fan2Sum,last=double.NaN;
        public void Begin(double now) {
            Phase=Stage.Sampling;Started=now;Count=0;cpuSum=gpuSum=fan1Sum=fan2Sum=0;
            CpuMean=GpuMean=Fan1Mean=Fan2Mean=0;EndTarget=null;last=double.NaN;
        }
        public string Progress(double now) {
            if(Phase==Stage.Complete)return null;
            bool sampling=Phase==Stage.Sampling;
            int limit=sampling?30:60;
            int elapsed=(int)Math.Floor(Math.Max(0,Math.Min(limit,now-(sampling?Started:RampStarted))));
            return sampling
                ? String.Format("启动采样：{0}/30 秒；记录实际温度与转速，低于 1500 时补至 1500/1900 RPM。",elapsed)
                : String.Format("启动过渡：{0}/60 秒；按变化率限制逐步趋近 {1}/{2} RPM。",elapsed,EndTarget[0],EndTarget[1]);
        }
        public void Cancel() {Phase=Stage.Complete;EndTarget=null;}
        static double Clamp(double value,int min,int max) {return Math.Max(min,Math.Min(max,value));}
        public int[] Update(double now,Snapshot sample,CurveConfig config) {
            if(Phase==Stage.Complete)return null;
            if(Phase==Stage.Sampling) {
                if(!double.IsNaN(last) && (now<last || now-last>6))Begin(now);
                if(now-Started<30 || Count==0) {
                    if(now!=last) {cpuSum+=sample.Cpu;gpuSum+=sample.Gpu;fan1Sum+=sample.Fan1;fan2Sum+=sample.Fan2;Count++;last=now;}
                    return null;
                }
                CpuMean=cpuSum/Count;GpuMean=gpuSum/Count;Fan1Mean=fan1Sum/Count;Fan2Mean=fan2Sum/Count;
                EndTarget=config.Target(CpuMean,GpuMean);RampStarted=now;Phase=Stage.Ramping;
            }
            double fraction=Math.Max(0,Math.Min(1,(now-RampStarted)/60));
            if(fraction>=1)Phase=Stage.Complete;
            double first=Clamp(Fan1Mean,1500,4500),second=Clamp(Fan2Mean,1900,4800);
            return new [] {(int)(Math.Ceiling((first+(EndTarget[0]-first)*fraction)/100)*100),
                          (int)(Math.Ceiling((second+(EndTarget[1]-second)*fraction)/100)*100)};
        }
    }
    // A channel is seeded from live RPM when control starts. No carry-over across
    // firmware control. Reassertions do not grant a new step or refill the budget.
    public sealed class FanRamp {
        public const int Quantum=100, Daily=148, Hot=2000;
        readonly Queue<double> changes=new Queue<double>();
        public int Command {get;private set;}
        double last=double.NaN,lastChange=double.NegativeInfinity,credit;
        public void Reset() {Command=0;last=double.NaN;lastChange=double.NegativeInfinity;credit=0;changes.Clear();}
        public static double Speed(double cpu,double gpu) {
            double x=Math.Max(0,Math.Min(1,(Math.Max(cpu,gpu+8)-74)/8));
            return Daily+(Hot-Daily)*x*x*(3-2*x);
        }
        public int Next(double now,int measured,int target,int min,int max,double speed) {
            if(Command==0) return Math.Max(min,Math.Min(max,BalancedProfile.Round(measured)));
            double dt=now-last;
            if(!(dt>=0 && dt<=6)) {credit=0;dt=0;}
            last=now;
            // Integrate elapsed time, not tick count. A direction change shares the same
            // budget. Accumulate at most one idle step and never catch up after a gap.
            double advance=dt*Math.Max(Daily,Math.Min(Hot,speed))/60.0;
            credit=Math.Min(target==Command?Quantum:Quantum+advance,credit+advance);
            while(changes.Count!=0 && now-changes.Peek()>=60.0)changes.Dequeue();
            if(target==Command || credit<Quantum-1e-7 || now-lastChange<2.9 || changes.Count>=Hot/Quantum)return Command;
            return Math.Max(min,Math.Min(max,Command+Math.Sign(target-Command)*Quantum));
        }
        public void Applied(double now,int rpm) {
            if(Command==rpm)return;
            if(Command==0){last=now;credit=0;}
            else {
                if(Math.Abs(rpm-Command)>Quantum)throw new Exception("转速步长异常。");
                changes.Enqueue(now);
                credit=Math.Max(0,credit-Quantum);
            }
            Command=rpm;lastChange=now;
        }
    }
    public sealed class ThermalOverride {
        public bool Active {get;private set;}
        double? coolSince;
        public void Reset() {Active=false;coolSince=null;}
        public bool Run(double now,int cpu,int gpu) {
            if(CurveConfig.IsFullSpeed(cpu,gpu)) {Active=true;coolSince=null;}
            else if(Active) {
                if(cpu<79 && gpu<71) {
                    if(!coolSince.HasValue)coolSince=now;
                    if(now-coolSince.Value>=15)Reset();
                } else coolSince=null;
            }
            return Active;
        }
    }
    // If a genuine overtemperature persists while under-speed, let the machine's
    // own cooling policy take over. No out-of-budget RPM commands are ever sent.
    public sealed class ThermalFallback {
        public bool Released {get;private set;}
        double? hotSince,coolSince;
        double last=double.NaN;
        public void Reset(){Released=false;hotSince=coolSince=null;last=double.NaN;}
        public bool Update(double now,Snapshot s) {
            if(now<last || now-last>6)hotSince=coolSince=null;
            last=now;
            if(Released) {
                if(s.Cpu<79 && s.Gpu<71){
                    if(!coolSince.HasValue)coolSince=now;
                    if(now-coolSince.Value>=30)Reset();
                }else coolSince=null;
            } else if((s.Fan1<4200 || s.Fan2<4500) && (s.Cpu>=95 || s.Gpu>=80)) {
                if(!hotSince.HasValue)hotSince=now;
                if(s.Cpu>=100 || s.Gpu>=83 || now-hotSince.Value>=6)Released=true;
            }else hotSince=null;
            return Released;
        }
    }
    public sealed class DailyControlSchedule {
        public bool Paused {get;private set;}
        public static bool IsQuiet(DateTimeOffset time) {return time.ToOffset(TimeSpan.FromHours(8)).Hour<10;}
        public void Cancel() {Paused=false;}
        public bool Check(DateTimeOffset time,bool active,Action release,Action resume) {
            if(IsQuiet(time)) {
                if(active) {release();Paused=true;}
                return false;
            }
            if(Paused) {
                Paused=false;
                try {resume();}catch {Paused=true;throw;}
            }
            return true;
        }
    }
    public sealed class BatteryPause {
        public bool Paused {get;private set;}
        public bool ResumeRequested {get;private set;}
        public bool Released {get {return released;}}
        bool released;
        public void CancelResume() {ResumeRequested=false;}
        public bool Check(bool online,bool wantsControl,Action release,Action resume) {
            if(!online) {
                if(!Paused) {Paused=true;released=false;ResumeRequested=wantsControl;}
                if(!released) {release();released=true;}
                return false;
            }
            if(Paused) {
                if(!released) {release();released=true;}
                if(ResumeRequested)resume();
                Paused=false;ResumeRequested=false;
            }
            return true;
        }
    }
    public sealed class SamplingMinimum {
        readonly double[] lastWrite={double.NegativeInfinity,double.NegativeInfinity};
        public bool Applied {get;private set;}
        public void Reset() {lastWrite[0]=lastWrite[1]=double.NegativeInfinity;Applied=false;}
        public void Apply(double now,int fan1,int fan2,Action<int,int> write) {
            int[] actual={fan1,fan2};
            for(int i=0;i<2;i++) {
                if(actual[i]>=1500 || now-lastWrite[i]<6)continue;
                write(i,i==0?1500:1900);
                lastWrite[i]=now;Applied=true;
            }
        }
    }
    public sealed class Controller : IDisposable {
        public bool Active {get;private set;}
        readonly DailyControlSchedule schedule=new DailyControlSchedule();
        public bool ScheduledPaused {get {return schedule.Paused;}}
        public readonly IFanHardware Hardware;
        public readonly Guard Guard;
        public CurveConfig Config;
        public int[] LastTarget;
        public readonly TemperatureAverage Average=new TemperatureAverage();
        public string Note="自动控制";
        double lastWrite=double.NegativeInfinity;
        readonly Func<double> seconds;
        readonly Func<DateTimeOffset> utcNow;
        readonly RpmDeviationMonitor deviation=new RpmDeviationMonitor();
        bool awaitingFeedback;
        readonly StartupTransition startup=new StartupTransition();
        readonly MeasuredControl measured=new MeasuredControl();
        internal readonly BoardPolicy Board=new BoardPolicy();
        public double CurveTemperature {get {return Config.Profile==null?Math.Max(Average.Cpu,Average.Gpu)+Config.Offset:measured.Index;}}
        public bool IsSampling {get {return Active && startup.Phase==StartupTransition.Stage.Sampling;}}
        readonly SamplingMinimum samplingMinimum=new SamplingMinimum();
        public string StartupProgress {get {return Active?startup.Progress(seconds()):null;}}
        public bool SamplingFloorActive {get {return startup.Phase==StartupTransition.Stage.Sampling && samplingMinimum.Applied;}}
        readonly ThermalOverride heat=new ThermalOverride();
        readonly ThermalFallback fallback=new ThermalFallback();
        readonly FanRamp ramp1=new FanRamp(),ramp2=new FanRamp();
        public double Rate {get;private set;}
        public int[] Goal {get;private set;}
        public bool FirmwareCooling {get {return fallback.Released;}}
        public bool FullSpeedDemand {get;private set;}
        double targetChangedAt,lastFan1,lastFan2,lastFeedbackLog=double.NegativeInfinity;
        double? downSince;
        public Controller(Backend backend,Guard guard):this(backend,guard,null,()=>DateTimeOffset.UtcNow) {}
        internal Controller(IFanHardware backend,Guard guard,Func<double> timer,Func<DateTimeOffset> now) {
            Hardware=backend;Guard=guard;utcNow=now;
            var clock=Stopwatch.StartNew();
            seconds=timer??(()=>clock.Elapsed.TotalSeconds);
        }
        public void Enable(CurveConfig config) {
            config.Validate();
            if(File.Exists(Files.Marker)) throw new Exception("发现未恢复记录，请先点击恢复自动。");
            if(!Guard.Alive) throw new Exception("保护进程未运行。");
            Config=config;heat.Reset();fallback.Reset();schedule.Cancel();awaitingFeedback=false;
            var now=utcNow();
            if(DailyControlSchedule.IsQuiet(now)) {
                schedule.Check(now,true,()=> {if(Active || Guard.Armed.WaitOne(0))Restore();},()=>{});
                Note="定时暂停：UTC+8 00:00–10:00 由系统调速；10:00 后恢复曲线。";
                Files.Log("SCHEDULE_DEFER: enable requested during UTC+8 quiet hours.");return;
            }
            Guard.Fault.Reset();Guard.Pulse.Set();
            BeginStartup(seconds());
        }
        void BeginStartup(double now) {
            Active=true;LastTarget=null;downSince=null;deviation.Reset();lastFeedbackLog=double.NegativeInfinity;
            Average.Clear();startup.Begin(now);samplingMinimum.Reset();measured.Reset();Board.Reset();
            ramp1.Reset();ramp2.Reset();Rate=FanRamp.Daily;Goal=null;FullSpeedDemand=false;awaitingFeedback=false;
            Note="启动采样：前 30 秒记录温度与转速；低于 1500 RPM 时补至硬件最低转速。";
            Files.Log("STARTUP_SAMPLE_BEGIN: 30 seconds sampling with low-RPM floor (1500/1900), then 60 seconds linear ramp.");
        }
        public void Restore() {
            schedule.Cancel();
            if(!Guard.Lock(5000)) throw new Exception("硬件接口忙，恢复尚未完成。");
            try {
                startup.Cancel();heat.Reset();fallback.Reset();Board.Reset();Goal=null;FullSpeedDemand=false;Active=false;Hardware.Auto();Guard.Armed.Reset();Files.Clear();
                LastTarget=null;deviation.Reset();Note="已发送恢复自动控制命令";Files.Log(Note);
            } finally {Guard.Gate.ReleaseMutex();}
        }
        public bool ApplySchedule() {
            bool allowed=schedule.Check(utcNow(),Active || Guard.Armed.WaitOne(0),()=> {
                Restore();Files.Log("SCHEDULE_PAUSE: UTC+8 00:00-10:00; firmware automatic restored.");
            },()=> {
                Enable(Config);Files.Log("SCHEDULE_RESUME: UTC+8 quiet hours ended; fresh startup sampling.");
            });
            if(!allowed && ScheduledPaused)Note="定时暂停：UTC+8 00:00–10:00 由系统调速；10:00 后恢复曲线。";
            return allowed;
        }
        public void Tick(Snapshot snapshot) {
            if(!ApplySchedule())return;
            Average.Add(snapshot);
            if(!Active) return;
            if(!Guard.Alive || Guard.Fault.WaitOne(0)) {Active=false;throw new Exception("保护进程异常或已触发自动恢复。");}

            if(!Guard.Lock(1000)) throw new Exception("硬件接口忙。");
            try {
                if(!ApplySchedule() || !Active)return;
                if(Guard.Fault.WaitOne(0)) throw new Exception("已触发自动恢复。");
                Guard.Pulse.Set();
                double feedbackNow=seconds();
                bool balanced=Config.Profile!=null;
                bool released=fallback.Released;
                if(fallback.Update(feedbackNow,snapshot)) {
                    if(!released) {
                        Hardware.Auto();Guard.Armed.Reset();Files.Clear();startup.Cancel();heat.Reset();Average.Clear();Board.Reset();
                        LastTarget=Goal=null;FullSpeedDemand=false;Rate=FanRamp.Daily;
                        Files.Log("THERMAL_AUTO: critical temperature and insufficient RPM; firmware cooling. CPU="+snapshot.Cpu+" GPU="+snapshot.Gpu);
                    }
                    Note="极端温度保护：已交回固件；温度持续回落 30 秒后重新采样。";
                    return;
                }
                if(released) {
                    BeginStartup(feedbackNow);Average.Add(snapshot);
                    Files.Log("THERMAL_RESUME: fresh sampling after firmware cooling.");
                }
                if(balanced)measured.Observe(feedbackNow,snapshot,Config,Average);
                Rate=FanRamp.Speed(snapshot.Cpu,snapshot.Gpu);
                bool urgent=CurveConfig.IsFullSpeed(snapshot.Cpu,snapshot.Gpu);
                bool hold=heat.Run(feedbackNow,snapshot.Cpu,snapshot.Gpu);
                if(urgent && !FullSpeedDemand)Files.Log("FULL_SPEED_DEMAND: smooth ramp, CPU="+snapshot.Cpu+" GPU="+snapshot.Gpu);
                FullSpeedDemand=urgent;
                if(urgent && startup.Phase!=StartupTransition.Stage.Complete) {
                    startup.Cancel();Files.Log("STARTUP_HOT: using live RPM and bounded full-speed demand.");
                }
                StartupTransition.Stage phaseBefore=startup.Phase;
                double samplingStart=startup.Started;
                int[] rampTarget=startup.Update(feedbackNow,snapshot,Config);
                if(startup.Started!=samplingStart) {
                    Average.Clear();Average.Add(snapshot);Board.Reset();
                    Files.Log("STARTUP_SAMPLE_RESET: sampling gap; collecting a fresh 30-second window.");
                }
                Board.Update(snapshot.Board,Config.BoardEnabled);
                if(startup.Phase==StartupTransition.Stage.Sampling) {
                    samplingMinimum.Apply(feedbackNow,snapshot.Fan1,snapshot.Fan2,(fan,rpm)=> {
                        Files.Mark();Guard.Pulse.Set();Guard.Armed.Set();
                        Hardware.Write(fan==0?Backend.Fan1Id:Backend.Fan2Id,rpm);
                        (fan==0?ramp1:ramp2).Applied(seconds(),rpm);
                        Files.Log("STARTUP_MINIMUM Fan="+(fan+1)+" Target="+rpm+" Actual="+(fan==0?snapshot.Fan1:snapshot.Fan2));
                    });
                    Note=startup.Progress(feedbackNow);
                    return;
                }
                bool transition=phaseBefore!=StartupTransition.Stage.Complete;
                bool transitionEnded=transition && startup.Phase==StartupTransition.Stage.Complete;
                if(phaseBefore==StartupTransition.Stage.Sampling) {
                    Files.Log(String.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "STARTUP_BASELINE Samples={0} AverageCPU={1:F2} AverageGPU={2:F2} AverageFan1={3:F2} AverageFan2={4:F2} EndTarget={5}/{6}",
                        startup.Count,startup.CpuMean,startup.GpuMean,startup.Fan1Mean,startup.Fan2Mean,startup.EndTarget[0],startup.EndTarget[1]));
                    Files.Mark();Guard.Pulse.Set();Guard.Armed.Set();
                }
                // The first ramp command has no prior manual target. Use the two live RPM
                // readings as its starting point, including when the laptop starts warm.
                int[] reference=LastTarget;
                if(balanced && reference==null)
                    reference=new[]{Math.Max(1500,Math.Min(4500,BalancedProfile.Round(snapshot.Fan1))),
                                    Math.Max(1900,Math.Min(4800,BalancedProfile.Round(snapshot.Fan2)))};
                int[] target=balanced?measured.Demand(Config,transition?rampTarget:null,reference):
                    (transition?rampTarget:Average.Target(Config,snapshot));
                if(urgent)target=new [] {4500,4800};
                else if(hold && LastTarget!=null) {
                    // Hysteresis prevents a drop but never keeps forcing an acceleration after a transient.
                    for(int i=0;i<2;i++)target[i]=Math.Max(LastTarget[i],target[i]);
                }
                // The optional floor can only increase a demand. All commands
                // still pass through the regular startup anchor and step budget.
                Board.Raise(target);
                Goal=(int[])target.Clone();
                if(transitionEnded)Files.Log(balanced?"STARTUP_RAMP_END: measured balance profile active.":"STARTUP_RAMP_END: 3-minute average control active.");
                bool reassert=false;
                if(LastTarget!=null) {
                    int previousCount=deviation.Count;
                    reassert=deviation.Observe(feedbackNow,feedbackNow-lastFan1,feedbackNow-lastFan2,
                        LastTarget[0],LastTarget[1],snapshot.Fan1,snapshot.Fan2);
                    string detail=String.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "Target={0}/{1} Actual={2}/{3} Delta={4}/{5} Count={6} DeviationSeconds={7:F1} TargetAgeSeconds={8:F1} CPU={9} GPU={10} AverageCPU={11:F1} AverageGPU={12:F1}",
                        LastTarget[0],LastTarget[1],snapshot.Fan1,snapshot.Fan2,
                        snapshot.Fan1-LastTarget[0],snapshot.Fan2-LastTarget[1],deviation.Count,deviation.Duration,
                        feedbackNow-targetChangedAt,snapshot.Cpu,snapshot.Gpu,Average.Cpu,Average.Gpu);
                    if(awaitingFeedback && feedbackNow-targetChangedAt>=10 &&
                        Math.Abs(snapshot.Fan1-LastTarget[0])<300 && Math.Abs(snapshot.Fan2-LastTarget[1])<300) {
                        Files.Log("RPM_RECOVERED "+detail);awaitingFeedback=false;lastFeedbackLog=feedbackNow;
                    } else if(deviation.Count>0 || previousCount>0 || feedbackNow-lastFeedbackLog>=30) {
                        Files.Log((deviation.Count>0?"RPM_DEVIATION ":previousCount>0?"RPM_DEVIATION_RESET ":"RPM_FEEDBACK ")+detail);
                        lastFeedbackLog=feedbackNow;
                    }
                }
                if(!transition && LastTarget!=null && target[0]<=LastTarget[0] && target[1]<=LastTarget[1] &&
                   (target[0]<LastTarget[0] || target[1]<LastTarget[1])) {
                    if(!downSince.HasValue) downSince=feedbackNow;
                    if(feedbackNow-downSince.Value<15) target=(int[])LastTarget.Clone();
                } else downSince=null;
                target[0]=ramp1.Next(feedbackNow,snapshot.Fan1,target[0],1500,4500,Rate);
                target[1]=ramp2.Next(feedbackNow,snapshot.Fan2,target[1],1900,4800,Rate);
                bool different=LastTarget==null || target[0]!=LastTarget[0] || target[1]!=LastTarget[1];
                if(different) {
                    if(!Guard.Armed.WaitOne(0)) {Files.Mark();Guard.Pulse.Set();Guard.Armed.Set();}
                    bool first=LastTarget==null || LastTarget[0]!=target[0] || deviation.Fan1Due;
                    bool second=LastTarget==null || LastTarget[1]!=target[1] || deviation.Fan2Due;
                    if(first) {Hardware.Write(Backend.Fan1Id,target[0]);lastFan1=seconds();ramp1.Applied(lastFan1,target[0]);}
                    if(second) {Hardware.Write(Backend.Fan2Id,target[1]);lastFan2=seconds();ramp2.Applied(lastFan2,target[1]);}
                    awaitingFeedback=false;
                    LastTarget=target;lastWrite=feedbackNow;targetChangedAt=feedbackNow;downSince=null;deviation.Wrote(first,second);lastFeedbackLog=double.NegativeInfinity;
                    Files.Log("Target="+target[0]+"/"+target[1]+" CPU="+snapshot.Cpu+" GPU="+snapshot.Gpu+" AverageCPU="+Average.Cpu.ToString("F1")+" AverageGPU="+Average.Gpu.ToString("F1")+
                        " Goal="+Goal[0]+"/"+Goal[1]+" Rate="+Rate.ToString("F0")+
                        (balanced?" BalancedIndex="+CurveTemperature.ToString("F1")+" Guard="+measured.Protecting:""));
                } else if(reassert && feedbackNow-lastWrite>=6) {
                    // Keep the current curve, downshift delay, thermal history, recovery marker
                    // and watchdog. A correction is a nonzero write, never Auto() or BeginStartup().
                    if(deviation.Fan1Due) {Hardware.Write(Backend.Fan1Id,target[0]);lastFan1=feedbackNow;}
                    if(deviation.Fan2Due) {Hardware.Write(Backend.Fan2Id,target[1]);lastFan2=feedbackNow;}
                    Files.Log("RPM_REASSERT Target="+target[0]+"/"+target[1]+" Actual="+snapshot.Fan1+"/"+snapshot.Fan2+
                        " Fans="+(deviation.Fan1Due?"1":"")+(deviation.Fan2Due?"2":"")+" AwaitingFeedback=True");
                    awaitingFeedback=true;lastWrite=targetChangedAt=feedbackNow;deviation.Wrote(deviation.Fan1Due,deviation.Fan2Due);lastFeedbackLog=feedbackNow;
                }
                Note=urgent?"高温调速：以 2000 RPM/分钟趋近 4500 / 4800 RPM。":startup.Phase==StartupTransition.Stage.Ramping?startup.Progress(feedbackNow):
                    awaitingFeedback?"曲线控制中（已补发转速指令，等待反馈）":deviation.Count>0?"曲线控制中（正在确认转速偏低）":
                    balanced?(measured.Protecting?"平衡曲线 · 快速升温保护":"平衡曲线 · 平滑调速中"):"3 分钟均温控制中（降速延迟 15 秒）";
                Guard.Pulse.Set();
            } finally {Guard.Gate.ReleaseMutex();}
        }
        public void Dispose() {if(Active || Guard.Armed.WaitOne(0)) Restore();}
    }
    public static class LoginStartup {
        public const string Owner="ThinkBookFanCurve21LE";
        public static string TaskName {get {return Owner+"-"+WindowsIdentity.GetCurrent().User.Value;}}
        static dynamic Root() {dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));service.Connect();return service.GetFolder("\\");}
        static string Escape(string value) {return System.Security.SecurityElement.Escape(value);}
        public static string Xml(string executable,bool enabled,string arguments) {
            string sid=Escape(WindowsIdentity.GetCurrent().User.Value);
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
                "<Task version=\"1.3\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<RegistrationInfo><Description>Fan Curve: apply saved curve at user logon</Description><Source>"+Owner+"</Source></RegistrationInfo>" +
                "<Triggers><LogonTrigger><Enabled>true</Enabled><Delay>PT30S</Delay><UserId>"+sid+"</UserId></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"User\"><UserId>"+sid+"</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
                "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>false</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable>" +
                "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><Enabled>"+(enabled?"true":"false")+"</Enabled>" +
                "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>" +
                "<Actions Context=\"User\"><Exec><Command>"+Escape(Path.GetFullPath(executable))+"</Command><Arguments>"+Escape(arguments)+"</Arguments>" +
                "<WorkingDirectory>"+Escape(Path.GetDirectoryName(Path.GetFullPath(executable)))+"</WorkingDirectory></Exec></Actions></Task>";
        }
        static string ReadXml(string name) {
            try {return (string)Root().GetTask(name).Xml;}
            catch(Exception ex) {if((uint)ex.HResult==0x80070002 || (uint)ex.HResult==0x80070003)return null;throw;}
        }
        static string Value(string xml,string xpath) {
            var doc=new System.Xml.XmlDocument();doc.LoadXml(xml);
            var ns=new System.Xml.XmlNamespaceManager(doc.NameTable);ns.AddNamespace("t","http://schemas.microsoft.com/windows/2004/02/mit/task");
            var node=doc.SelectSingleNode(xpath,ns);return node==null?null:node.InnerText;
        }
        static void CheckOwner(string xml) {
            if(xml!=null && Value(xml,"/t:Task/t:RegistrationInfo/t:Source")!=Owner) throw new Exception("同名计划任务不是本程序创建的，未修改。");
        }
        public static void Register(string name,string executable,bool enabled,string arguments) {
            CheckOwner(ReadXml(name));
            Root().RegisterTask(name,Xml(executable,enabled,arguments),6,null,null,3,null);
            string actual=ReadXml(name);
            if(Value(actual,"/t:Task/t:Actions/t:Exec/t:Command")!=Path.GetFullPath(executable) ||
               Value(actual,"/t:Task/t:Actions/t:Exec/t:Arguments")!=arguments) throw new Exception("启动项路径验证失败。");
        }
        public static void Remove(string name) {
            string xml=ReadXml(name);if(xml==null)return;CheckOwner(xml);Root().DeleteTask(name,0);
            if(ReadXml(name)!=null)throw new Exception("启动项删除验证失败。");
        }
        public static string Status() {
            string xml=ReadXml(TaskName);if(xml==null)return "登录启动：未注册";
            CheckOwner(xml);
            string target=Value(xml,"/t:Task/t:Actions/t:Exec/t:Command");
            bool here=String.Equals(target,Application.ExecutablePath,StringComparison.OrdinalIgnoreCase);
            bool enabled=Value(xml,"/t:Task/t:Settings/t:Enabled")!="false";
            return "登录启动："+(enabled?"已注册":"已禁用")+"；"+(here?"当前目录":"路径已变化，请重新注册")+"（登录后约 30 秒接管）";
        }
        public static bool SelfTest() {
            string name=TaskName+"-Test-"+Guid.NewGuid().ToString("N");
            string moved=Path.Combine(Path.GetTempPath(),"Fan Curve 移动测试 "+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(moved);
            string executable=Path.Combine(moved,"FanCurve.exe");
            try {
                File.Copy(Application.ExecutablePath,executable);
                Register(name,Application.ExecutablePath,false,"--autostart");
                string first=ReadXml(name);
                if(Value(first,"/t:Task/t:Principals/t:Principal/t:RunLevel")!="HighestAvailable" ||
                   Value(first,"/t:Task/t:Principals/t:Principal/t:LogonType")!="InteractiveToken" ||
                   Value(first,"/t:Task/t:Settings/t:ExecutionTimeLimit")!="PT0S") throw new Exception("Task settings mismatch.");
                Register(name,executable,false,"--autostart");
                string next=ReadXml(name);
                if(Value(next,"/t:Task/t:Actions/t:Exec/t:WorkingDirectory")!=moved)throw new Exception("Relocation failed.");
                Remove(name);
                File.WriteAllText(Path.Combine(Files.Dir,"startup-self-test.txt"),"PASS: real task registration, highest interactive privileges, disabled test task, relocation with spaces/Chinese path, deletion. Production login task unchanged.");
                return true;
            } finally {
                Remove(name);
                // Only remove exact files created by this test; no recursive deletion.
                if(File.Exists(executable))File.Delete(executable);
                if(Directory.Exists(moved))Directory.Delete(moved,false);
            }
        }
    }

    // No MainForm is assigned: Application.Run must not show a window at logon.
    public sealed class TrayApplicationContext : ApplicationContext {
        readonly MainForm window;
        public TrayApplicationContext(MainForm form) {
            window=form;window.FormClosed+=WindowClosed;
            window.StartBackground();
        }
        void WindowClosed(object sender,FormClosedEventArgs e) {ExitThread();}
        protected override void Dispose(bool disposing) {
            if(disposing)window.FormClosed-=WindowClosed;
            base.Dispose(disposing);
        }
    }
    public sealed partial class MainForm : Form {
        readonly Label readings=new Label(), status=new Label(), targetText=new Label();
        readonly FeedbackWindow actualState=new FeedbackWindow();
        readonly CheckBox useBalance=new CheckBox {Text="使用实测平衡曲线",AutoSize=true,Margin=new Padding(22,8,0,0)};
        readonly Label notes=new Label {AutoSize=true,Dock=DockStyle.Fill,Margin=new Padding(0,0,10,0)};
        CurveConfig customConfig,balancedConfig;
        readonly DataGridView grid=new DataGridView();
        readonly NumericUpDown offset=new NumericUpDown();
        readonly Button start=new Button(), stop=new Button(), save=new Button(), registerStartup=new Button(), removeStartup=new Button();
        readonly Label startupStatus=new Label();
        bool pendingAuto,savedConfigValid; readonly bool loginLaunch; DateTime startupDeadline;
        string lastInitError;
        readonly Chart chart=new Chart();
        readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer progressTimer=new System.Windows.Forms.Timer {Interval=100};
        string displayedProgress;
        void RefreshProgress() {
            if(closing || suspended || controller==null || status.Text!=displayedProgress) {progressTimer.Stop();return;}
            string current=controller.StartupProgress;
            if(current==null) {progressTimer.Stop();return;}
            if(current!=displayedProgress)status.Text=displayedProgress=current;
        }
        Controller controller; Guard guard;
        bool busy,closing,exitRequested;
        bool suspended,resumeAfterSleep;
        readonly GpuRecovery gpuRecovery=new GpuRecovery();
        readonly Stopwatch sensorClock=Stopwatch.StartNew();
        internal Func<PowerLineStatus> ReadPowerStatus=()=>SystemInformation.PowerStatus.PowerLineStatus;
        // Keep callbacks alive when showing/hiding recreates the form handle.
        readonly Control dispatcher=new Control();
        readonly BatteryPause battery=new BatteryPause();
        int powerGeneration;
        bool background,sessionStarted;
        Action initializeSession;
        readonly NotifyIcon tray=new NotifyIcon();
        readonly ContextMenuStrip trayMenu=new ContextMenuStrip();
        protected override void SetVisibleCore(bool value) {base.SetVisibleCore(value && !background);}
        public void StartBackground() {
            HideWindow();
            var handle=Handle;
            if(!sessionStarted) {sessionStarted=true;initializeSession();}
        }
        void OpenWindow() {background=false;ShowInTaskbar=true;Show();WindowState=FormWindowState.Normal;Activate();}
        void HideWindow() {background=true;ShowInTaskbar=false;Hide();}
        void RequestExit() {exitRequested=true;if(!busy)Close();}
        Microsoft.Win32.PowerModeChangedEventHandler powerHandler;
        public MainForm(bool smoke, bool autostart) {
            progressTimer.Tick+=(a,b)=>RefreshProgress();
            var dispatchHandle=dispatcher.Handle;
            loginLaunch=autostart;
            background=autostart;ShowInTaskbar=!autostart;
            using(var iconStream=typeof(MainForm).Assembly.GetManifestResourceStream("FanCurve.Icon")) {
                Icon=new Icon(iconStream);
            }
            tray.Icon=Icon;tray.Text="Fan Curve 风扇控制";
            trayMenu.Items.Add("打开界面",null,(s,e)=>OpenWindow());
            trayMenu.Items.Add("隐藏到托盘",null,(s,e)=>HideWindow());
            trayMenu.Items.Add("恢复自动并退出",null,(s,e)=>RequestExit());
            tray.ContextMenuStrip=trayMenu;tray.DoubleClick+=(s,e)=>OpenWindow();tray.Visible=true;

            Font=new Font("Microsoft YaHei UI",10);
            Text="Fan Curve · ThinkBook 16+ 2024";ClientSize=new Size(980,740);
            StartPosition=FormStartPosition.CenterScreen;MinimumSize=new Size(740,570);
            BackColor=Color.FromArgb(247,249,251);DoubleBuffered=true;
            var viewport=new Panel {Dock=DockStyle.Fill,AutoScroll=true};
            var root=new TableLayoutPanel {Dock=DockStyle.Top,ColumnCount=1,RowCount=9,Padding=new Padding(18),MinimumSize=new Size(0,650)};
            for(int i=0;i<9;i++)root.RowStyles.Add(new RowStyle(i==4?SizeType.Percent:SizeType.AutoSize,i==4?100:0));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            viewport.Controls.Add(root);
            viewport.ClientSizeChanged+=(s,e)=>root.Height=Math.Max(root.MinimumSize.Height,viewport.ClientSize.Height);
            Controls.Add(viewport);
            var heading=new Label {Text="温度 → 风扇转速",AutoSize=true,Font=new Font(Font.FontFamily,17,FontStyle.Bold),Margin=new Padding(0,0,0,5)};
            var title=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,Margin=new Padding(0)};
            title.Controls.Add(heading);title.Controls.Add(useBalance);
            AddSensorControls(root,title);
            root.Controls.Add(title,0,0);
            readings.AutoSize=true;readings.Font=new Font(Font.FontFamily,11,FontStyle.Bold);readings.Margin=new Padding(0,0,0,8);root.Controls.Add(readings,0,2);
            targetText.AutoSize=true;targetText.Margin=new Padding(0,0,0,10);root.Controls.Add(targetText,0,3);
            var middle=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=new Padding(0)};
            middle.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,59));middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,41));
            root.Controls.Add(middle,0,4);
            chart.Dock=DockStyle.Fill;chart.BackColor=BackColor;chart.Margin=new Padding(0,0,12,0);
            var area=new ChartArea("curve");
            area.AxisX.Minimum=30;area.AxisX.Maximum=110;area.AxisX.Interval=10;area.AxisX.Title="用于曲线的温度 (°C)";
            area.AxisY.Minimum=1000;area.AxisY.Maximum=5000;area.AxisY.Interval=1000;area.AxisY.Title="目标 RPM";
            area.BackColor=Color.White;
            area.AxisX.MajorGrid.LineColor=area.AxisY.MajorGrid.LineColor=Color.FromArgb(225,231,235);
            chart.ChartAreas.Add(area);chart.Legends.Add(new Legend {Docking=Docking.Top});
            foreach(string name in new [] {"风扇 1","风扇 2"}) {
                var series=new Series(name) {ChartType=SeriesChartType.Line,BorderWidth=3,MarkerStyle=MarkerStyle.Circle,MarkerSize=7};
                series.Color=name=="风扇 1"?Color.Teal:Color.MediumPurple;chart.Series.Add(series);
            }
            middle.Controls.Add(chart,0,0);
            var right=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=new Padding(0)};
            right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            right.RowStyles.Add(new RowStyle(SizeType.Percent,100));right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            middle.Controls.Add(right,1,0);
            grid.Dock=DockStyle.Fill;grid.Margin=new Padding(0,0,0,8);
            grid.AllowUserToAddRows=false;grid.AllowUserToDeleteRows=false;grid.RowHeadersVisible=false;
            grid.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;grid.BackgroundColor=Color.White;
            grid.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.AllCells;
            grid.Columns.Add("temp","温度 °C");grid.Columns[0].ReadOnly=true;grid.Columns.Add("fan1","风扇1 RPM");grid.Columns.Add("fan2","风扇2 RPM");
            right.Controls.Add(grid,0,0);
            var editRow=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,WrapContents=true,Margin=new Padding(0)};
            editRow.Controls.Add(new Label {Text="温度偏移",AutoSize=true,Margin=new Padding(0,8,8,0)});
            offset.Width=65;offset.Minimum=0;offset.Maximum=15;offset.Margin=new Padding(0,3,4,0);editRow.Controls.Add(offset);
            editRow.Controls.Add(new Label {Text="°C",AutoSize=true,Margin=new Padding(0,8,8,0)});
            StyleButton(save,"保存曲线",95);editRow.Controls.Add(save);right.Controls.Add(editRow,0,1);
            var actions=new TableLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=new Padding(0,10,0,8)};
            actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,59));actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,41));
            root.Controls.Add(actions,0,5);
            actions.Controls.Add(notes,0,0);
            var buttons=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,WrapContents=true,Margin=new Padding(0)};
            StyleButton(start,"启用曲线",118);StyleButton(stop,"恢复自动",118);
            buttons.Controls.Add(start);buttons.Controls.Add(stop);actions.Controls.Add(buttons,1,0);
            var startupRow=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,WrapContents=true,Margin=new Padding(0,4,0,4)};
            StyleButton(registerStartup,"注册/更新登录启动",175);StyleButton(removeStartup,"删除登录启动",145);
            startupRow.Controls.Add(registerStartup);startupRow.Controls.Add(removeStartup);root.Controls.Add(startupRow,0,6);
            startupStatus.AutoSize=true;startupStatus.Dock=DockStyle.Fill;startupStatus.Margin=new Padding(0,3,0,6);root.Controls.Add(startupStatus,0,7);
            status.AutoSize=true;status.Dock=DockStyle.Fill;status.MinimumSize=new Size(0,34);status.Margin=new Padding(0,4,0,0);root.Controls.Add(status,0,8);
            registerStartup.Click+=(s,e)=>StartupAction(()=> {
                var c=ReadConfig();c.Validate();SaveConfig(c);
                LoginStartup.Register(LoginStartup.TaskName,Application.ExecutablePath,true,"--autostart");
                status.Text="已保存曲线并注册登录启动；下次登录约 30 秒后自动接管。";
            });
            removeStartup.Click+=(s,e)=>StartupAction(()=> {
                LoginStartup.Remove(LoginStartup.TaskName);
                pendingAuto=false;
                status.Text="登录启动已删除；当前风扇状态不变。";
            });
            start.Click+=(s,e)=>RunAction(()=> {
                if(!CheckPower())return;
                if(busy) throw new Exception("正在读取温度，请稍后再启用。");
                CurveConfig c=ReadConfig();c.Validate();
                SaveConfig(c);gpuRecovery.Cancel();pendingAuto=true;powerGeneration++;
                startupDeadline=DateTime.UtcNow.AddMinutes(2);UpdateControls();Poll();
            });
            stop.Click+=(s,e)=>RunAction(()=> {pendingAuto=false;resumeAfterSleep=false;gpuRecovery.Cancel();battery.CancelResume();if(controller!=null && (!battery.Paused || !battery.Released))controller.Restore();UpdateControls();status.Text=battery.Paused?"电池供电：系统调速；已取消接电后自动接管。":controller==null?"已取消自动接管。":controller.Note;});
            save.Click+=(s,e)=>RunAction(()=> {var c=ReadConfig();c.Validate();SaveConfig(c);Plot(c);status.Text="曲线已保存；点击启用曲线后才会控制风扇。";});
            grid.CellEndEdit+=(s,e)=> {try {var c=ReadConfig();c.Validate();Plot(c);} catch(Exception ex) {status.Text=ex.Message;}};
            LoadConfig();RefreshStartupStatus();
            useBalance.CheckedChanged+=(s,e)=> {
                DisplayConfig(useBalance.Checked?balancedConfig:customConfig);
                status.Text="已切换预览，保存或启用后记住选择。两套曲线分别保存。";
            };
            initializeSession=()=> {
                Rectangle available=Screen.FromControl(this).WorkingArea;
                Size=new Size(Math.Min(Width,available.Width-24),Math.Min(Height,available.Height-24));
                if(smoke) {
                    boardText.Text="EC 独显 47°C     GPU 供电 53°C     5V 区 41°C     CPU 供电 56°C";
                    readings.Text="CPU 54°C     GPU 47°C     风扇 1：1500 RPM     风扇 2：1900 RPM（布局测试示例）";
                    targetText.Text="目标：固件自动";status.Text="界面布局测试；没有调用硬件。";
                    PerformLayout();
                    var all=new List<Control>();CollectControls(this,all);
                    foreach(Button button in all.OfType<Button>()) {
                        if(String.IsNullOrWhiteSpace(button.Text))throw new Exception("Blank button label.");
                        Rectangle rect=button.RectangleToScreen(button.ClientRectangle);
                        foreach(Label label in all.OfType<Label>()) {
                            if(label.Visible && rect.IntersectsWith(label.RectangleToScreen(label.ClientRectangle)))
                                { using(var debugImage=new Bitmap(Width,Height)){DrawToBitmap(debugImage,new Rectangle(0,0,Width,Height));debugImage.Save(Path.Combine(Files.Dir,"curve-ui.png"));} throw new Exception("Label overlaps button: "+button.Text+" "+rect+" label="+label.Text+" "+label.RectangleToScreen(label.ClientRectangle)); }
                        }
                    }
                    File.WriteAllText(Path.Combine(Files.Dir,"curve-layout-test.txt"),"PASS: all buttons have text; no Label overlaps any button at current display DPI.");
                    using(var bitmap=new Bitmap(Width,Height)) {DrawToBitmap(bitmap,new Rectangle(0,0,Width,Height));bitmap.Save(Path.Combine(Files.Dir,"curve-ui.png"));}
                    var closeTimer=new System.Windows.Forms.Timer {Interval=300};closeTimer.Tick+=(a,b)=>{closeTimer.Stop();RequestExit();closeTimer.Dispose();};closeTimer.Start();return;
                }
                Rectangle work=Screen.FromControl(this).WorkingArea;
                Size=new Size(Math.Min(Width,work.Width-24),Math.Min(Height,work.Height-24));
                Location=new Point(work.Left+(work.Width-Width)/2,work.Top+(work.Height-Height)/2);
                pendingAuto=autostart && savedConfigValid;
                startupDeadline=DateTime.UtcNow.AddMinutes(2);
                powerHandler=(sender,powerEvent)=> {
                    try {
                        Action handle=()=>HandlePowerChange(powerEvent.Mode);
                        if(powerEvent.Mode==Microsoft.Win32.PowerModes.Suspend)dispatcher.Invoke(handle);
                        else dispatcher.BeginInvoke(handle);
                    }catch(InvalidOperationException){}
                };
                Microsoft.Win32.SystemEvents.PowerModeChanged+=powerHandler;
                timer.Interval=2000;timer.Tick+=(a,b)=>Poll();timer.Start();Poll();
                if(Environment.GetCommandLineArgs().Contains("--startup-probe")) {
                    var probeTimer=new System.Windows.Forms.Timer {Interval=15000};
                    probeTimer.Tick+=(sender,eventArgs)=> {
                        if(busy)return;
                        probeTimer.Stop();
                        Snapshot sample=controller==null || battery.Paused?null:controller.Hardware.ReadSnapshot();
                        File.WriteAllText(Path.Combine(Files.Dir,"startup-probe.json"),
                            new JavaScriptSerializer().Serialize(new {Active=controller!=null && controller.Active,
                            Offset=controller!=null && controller.Config!=null?controller.Config.Offset:-1,
                            Target=controller==null?null:controller.LastTarget,Snapshot=sample,Status=status.Text}));
                        RequestExit();probeTimer.Dispose();
                    };
                    probeTimer.Start();
                }

            };
            Shown+=(s,e)=> {if(!sessionStarted) {sessionStarted=true;initializeSession();}};
            FormClosing+=(s,e)=> {
                if(e.CloseReason==CloseReason.UserClosing && !exitRequested) {e.Cancel=true;HideWindow();return;}
                bool shutdown=e.CloseReason==CloseReason.WindowsShutDown;
                if(busy && !shutdown) {exitRequested=true;e.Cancel=true;status.Text="正在等待读取结束，随后退出。";return;}
                closing=true;timer.Stop();
                try {
                    if(controller!=null && (controller.Active || guard.Armed.WaitOne(0))) controller.Restore();
                } catch(Exception ex) {
                    Files.Log("EXIT_RESTORE_FAILED: "+ex.Message);
                    if(!shutdown) {e.Cancel=true;closing=false;exitRequested=false;OpenWindow();status.Text="自动恢复失败，窗口保持打开："+ex.Message;timer.Start();}
                }
            };
            FormClosed+=(s,e)=> {StopBoard(true);if(powerHandler!=null) Microsoft.Win32.SystemEvents.PowerModeChanged-=powerHandler;progressTimer.Dispose();timer.Dispose();tray.Dispose();trayMenu.Dispose();dispatcher.Dispose();if(guard!=null)guard.Dispose();if(controller!=null && !busy)controller.Hardware.Dispose();};
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
        }
        static void CollectControls(Control parent,List<Control> result) {foreach(Control child in parent.Controls) {result.Add(child);CollectControls(child,result);}}
        static void StyleButton(Button button,string text,int width) {
            button.Text=text;button.AutoSize=false;button.Size=new Size(width,38);
            button.Padding=new Padding(3,1,3,1);button.Margin=new Padding(0,0,8,3);
            button.UseVisualStyleBackColor=true;
        }
        void StartupAction(Action action) {
            try {action();} catch(Exception ex) {status.Text="启动项操作失败："+ex.Message;Files.Log(status.Text);}
            RefreshStartupStatus();
        }
        void RefreshStartupStatus() {
            try {startupStatus.Text=LoginStartup.Status();}
            catch(Exception ex) {startupStatus.Text="登录启动状态读取失败："+ex.Message;}
        }
        void TryInitialize() {
            if(controller!=null)return;
            Backend backend=null;Guard newGuard=null;
            try {
                Backend.CheckMachine();
                backend=new Backend();
                newGuard=new Guard(@"Local\FanCurve21LE."+Guid.NewGuid().ToString("N"));newGuard.Start();
                controller=new Controller(backend,newGuard);guard=newGuard;
                lastInitError=null;
                status.Text=pendingAuto?"登录启动：等待有效温度后接管。":
                    (loginLaunch && !savedConfigValid?"自动接管已取消：没有有效的已保存曲线，请保存后重新注册。":
                    (File.Exists(Files.Marker)?"检测到未恢复记录，请先点击恢复自动。":"当前为监控状态；点击启用曲线才会接管。"));
                UpdateControls();
            } catch(Exception ex) {
                if(controller==null) {if(newGuard!=null)newGuard.Dispose();if(backend!=null)backend.Dispose();}
                if(lastInitError!=ex.Message){lastInitError=ex.Message;Files.Log("INIT_WAIT: "+ex.Message);}
                if(pendingAuto && DateTime.UtcNow<startupDeadline)status.Text="登录启动：等待驱动就绪，最多重试 2 分钟。"+ex.Message;
                else {pendingAuto=false;status.Text="初始化失败："+ex.Message;}
            }
        }

        Label AddLabel(string text,int x,int y,int w,int h) {var l=new Label {Text=text};l.SetBounds(x,y,w,h);Controls.Add(l);return l;}
        void RunAction(Action action) {
            try {action();}
            catch(Exception ex) {
                string message=ex.Message;
                if(controller!=null && (controller.Active || guard.Armed.WaitOne(0))) {
                    try {controller.Restore();message+="；已发送恢复自动控制命令。";}
                    catch(Exception restore) {message+="；恢复失败："+restore.Message+"，保护进程将重试。";}
                }
                status.Text=message;Files.Log(message);UpdateControls();
            }
        }
        void HandlePowerChange(Microsoft.Win32.PowerModes mode) {
            if(closing || exitRequested)return;
            if(mode==Microsoft.Win32.PowerModes.Suspend) {
                if(suspended)return;
                suspended=true;powerGeneration++;timer.Stop();actualState.Clear();StopBoard(false);
                resumeAfterSleep=pendingAuto || gpuRecovery.ResumeRequested || battery.ResumeRequested || (controller!=null && (controller.Active || controller.ScheduledPaused));
                pendingAuto=false;gpuRecovery.Cancel();
                RunAction(()=> {
                    if(controller!=null)controller.Hardware.PauseGpu();
                    if(controller!=null && (controller.Active || controller.ScheduledPaused || guard.Armed.WaitOne(0)))controller.Restore();
                    Files.Log("SUSPEND: automatic control; resume intent="+resumeAfterSleep);
                });
                return;
            }
            if(mode==Microsoft.Win32.PowerModes.Resume && suspended) {
                suspended=false;powerGeneration++;
                pendingAuto=resumeAfterSleep;resumeAfterSleep=false;
                startupDeadline=DateTime.UtcNow.AddMinutes(2);
                Files.Log("WAKE: discard pre-sleep readings; reevaluate power and schedule.");
                timer.Start();
            }
            Poll();
        }
        bool CheckPower() {
            bool online=ReadPowerStatus()==PowerLineStatus.Online;
            bool wasPaused=battery.Paused;
            timer.Interval=online?(controller!=null && controller.Active && controller.Rate>600?1000:2000):3600000;
            bool allowed=false,success=false;
            RunAction(()=> {
                if(!online && boardMonitor!=null)StopBoard(false);
                allowed=battery.Check(online,pendingAuto || gpuRecovery.ResumeRequested || (controller!=null && (controller.Active || controller.ScheduledPaused)),()=> {
                    pendingAuto=false;gpuRecovery.Cancel();
                    if(controller!=null) {
                        controller.Hardware.PauseGpu();
                        if(controller.Active || controller.ScheduledPaused || guard.Armed.WaitOne(0) || File.Exists(Files.Marker))controller.Restore();
                        controller.Average.Clear();
                    } else if(File.Exists(Files.Marker)) {
                        TryInitialize();
                        if(controller==null)throw new Exception("电池模式自动恢复等待硬件接口就绪。");
                        controller.Restore();
                    }
                    Files.Log("BATTERY_PAUSE: firmware automatic; sensor polling stopped; hourly power fallback.");
                },()=> {
                    pendingAuto=true;startupDeadline=DateTime.UtcNow.AddMinutes(2);
                    Files.Log("AC_RESUME: saved control intent restored; fresh startup sampling pending.");
                });
                success=true;
            });
            if(wasPaused!=battery.Paused) {powerGeneration++;actualState.Clear();}
            if(battery.Paused) {
                readings.Text="电池供电／外接电源未确认：已停止温度与转速采样";
                targetText.Text=battery.Released?"目标：系统自动控制":"目标：等待确认恢复系统控制";
                if(success)status.Text=battery.ResumeRequested?"节电待机：接通电源后恢复曲线；电源事件检测，每小时兜底检查。":"节电待机：接通电源后恢复监控；电源事件检测，每小时兜底检查。";
            }
            UpdateControls();return allowed;
        }
        void Poll() {
            if(closing || suspended)return;
            if(exitRequested) {if(!busy)Close();return;}
            if(!CheckPower())return;
            // Check the schedule before polling, including while a previous read is pending.
            if(controller!=null && !gpuRecovery.Waiting)RunAction(()=> {controller.ApplySchedule();UpdateControls();if(controller.ScheduledPaused)status.Text=controller.Note;});
            if(busy)return;
            if(!gpuRecovery.Due(sensorClock.Elapsed.TotalSeconds))return;
            if(controller==null) {TryInitialize();if(controller==null)return;}
            if(controller.Hardware is Backend)StartBoard();
            busy=true;
            int sampleGeneration=powerGeneration;
            double requestedAt=sensorClock.Elapsed.TotalSeconds;
            // Hardware work stays off the UI thread. Only one poll exists at a time.
            ThreadPool.QueueUserWorkItem(_=> {
                Snapshot snapshot=null;Exception failure=null;
                try {snapshot=controller.Hardware.ReadSnapshot();}
                catch(Exception ex) {failure=ex;}
                try {
                    dispatcher.BeginInvoke((Action)(()=> {
                        busy=false;if(closing)return;
                        if(exitRequested) {Close();return;}
                        if(suspended || !CheckPower()) {controller.Hardware.PauseGpu();return;}
                        if(sampleGeneration!=powerGeneration)return;
                        // Never apply a delayed snapshot after a blocked WMI query or UI stall.
                        if(failure==null && sensorClock.Elapsed.TotalSeconds-requestedAt>5)
                            failure=new TimeoutException("传感器采样超时。");
                        if(failure!=null) {
                            HandleSensorFailure(failure);return;
                        }
                        snapshot.Board=ReadBoard();
                        if(gpuRecovery.Waiting) {
                            bool resume=gpuRecovery.ResumeRequested;
                            if(!gpuRecovery.Healthy(sensorClock.Elapsed.TotalSeconds)) {
                                readings.Text=String.Format("CPU {0}°C    GPU {1}°C（恢复确认 {2}/3）",snapshot.Cpu,snapshot.Gpu,gpuRecovery.HealthyCount);
                                status.Text="温度读取已恢复，等待连续 3 次有效读数后"+(resume?"重新接管。":"恢复监控。");
                                return;
                            }
                            gpuRecovery.Cancel();
                            pendingAuto=resume;startupDeadline=DateTime.UtcNow.AddMinutes(2);
                            Files.Log("SENSOR_RECOVERED: three valid snapshots; resume="+resume);
                        }
                        if(pendingAuto) {
                            if(DateTime.UtcNow>startupDeadline) {
                                pendingAuto=false;status.Text="登录自动接管超时，保持固件自动控制。";
                            } else {
                                pendingAuto=false;
                                RunAction(()=> {
                                    if(File.Exists(Files.Marker))controller.Restore();
                                    var c=ReadConfig();c.Validate();
                                    controller.Enable(c);controller.Tick(snapshot);ShowSnapshot(snapshot);
                                    Files.Log("CURVE_ENABLED: profile="+(c.Profile==null?"manual":"measured-balance")+" scheduledPause="+controller.ScheduledPaused);
                                });
                            }
                        } else RunAction(()=>{controller.Tick(snapshot);ShowSnapshot(snapshot);});
                        UpdateControls();
                    }));
                } catch {busy=false;}
            });
        }
        void HandleSensorFailure(Exception failure) {
            actualState.Clear();
            gpuRecovery.Fail(sensorClock.Elapsed.TotalSeconds,pendingAuto || (controller!=null && (controller.Active || controller.ScheduledPaused)));
            pendingAuto=false;
            bool released=false;
            RunAction(()=> {
                if(controller!=null) {
                    controller.Average.Clear();
                    if(controller.Active || guard.Armed.WaitOne(0) || File.Exists(Files.Marker))controller.Restore();
                }
                released=true;
            });
            int seconds=(int)Math.Ceiling(Math.Max(0,gpuRecovery.NextAttempt-sensorClock.Elapsed.TotalSeconds));
            readings.Text="温度读取暂不可用（未使用旧读数）";
            targetText.Text=released?"目标：系统自动控制":"目标：等待恢复系统控制";
            if(released)status.Text=String.Format("{0} {1} 秒后重试；连续 3 次有效读数后{2}。",failure.Message,seconds,gpuRecovery.ResumeRequested?"自动重新采样接管":"恢复监控");
            Files.Log((failure is GpuTemperatureException?"GPU_RETRY: ":"SENSOR_RETRY: ")+failure.Message+" retrySeconds="+seconds+" resume="+gpuRecovery.ResumeRequested+" released="+released);
            UpdateControls();
        }
        void ShowSnapshot(Snapshot s) {
            string observed=actualState.Add(s);
            DisplayBoard(s.Board,true);
            readings.Text=String.Format("CPU {0}°C     GPU {1}°C     风扇 1：{2} RPM     风扇 2：{3} RPM",s.Cpu,s.Gpu,s.Fan1,s.Fan2);
            if(controller.Active && controller.LastTarget!=null) {
                targetText.Text=String.Format("目标：{0} / {1} RPM    {2}：{3:F1}°C    更新：{4:T}",
                    controller.LastTarget[0],controller.LastTarget[1],controller.Config.Profile==null?"均温+偏移":"等效温度",controller.CurveTemperature,s.At);
                status.Text=controller.Note;
                if(controller.Goal!=null && !controller.FullSpeedDemand && controller.StartupProgress==null &&
                   (controller.Goal[0]!=controller.LastTarget[0] || controller.Goal[1]!=controller.LastTarget[1]))
                    status.Text+=" · 期望 "+controller.Goal[0]+"/"+controller.Goal[1]+"，限速 "+controller.Rate.ToString("F0")+" RPM/分钟";
            } else {
                string mode=controller.FirmwareCooling?"极端温度保护，固件调速":controller.SamplingFloorActive?"采样最低转速保护":controller.IsSampling?"启动采样，暂由固件调速":"固件自动";
                targetText.Text="目标："+mode+"    更新："+s.At.ToString("T");
                if(controller.Active || controller.ScheduledPaused || controller.Note.Contains("偏离"))status.Text=controller.Note;
            }
            targetText.Text+="    ·    "+observed;
            // Refresh only the progress label. Sensor reads and control writes stay on Poll.
            displayedProgress=controller.StartupProgress;
            progressTimer.Enabled=displayedProgress!=null;
            if(displayedProgress!=null)status.Text=displayedProgress;
        }
        void UpdateControls() {
            bool active=(controller!=null && (controller.Active || controller.ScheduledPaused)) || battery.ResumeRequested || pendingAuto || resumeAfterSleep || gpuRecovery.ResumeRequested;
            grid.Enabled=offset.Enabled=save.Enabled=!active;
            useBalance.Enabled=balancedConfig!=null && !active;
            boardToggle.Enabled=!active;
            start.Enabled=controller!=null && !suspended && !battery.Paused && !active && !File.Exists(Files.Marker);
            stop.Enabled=controller!=null || active;
        }
        CurveConfig ReadConfig() {
            grid.EndEdit();
            var c=new CurveConfig {Offset=(int)offset.Value,Points=new List<PointConfig>(),
                UseBoardFloor=boardToggle.Checked,Profile=useBalance.Checked?balancedConfig.Profile:null};
            foreach(DataGridViewRow row in grid.Rows) c.Points.Add(new PointConfig {
                Temperature=Convert.ToDouble(row.Cells[0].Value),
                Fan1=Convert.ToInt32(row.Cells[1].Value),Fan2=Convert.ToInt32(row.Cells[2].Value)});
            return c;
        }
        void LoadConfig() {
            customConfig=CurveConfig.Default();
            var json=new JavaScriptSerializer();
            if(File.Exists(Files.Config)) {
                try {
                    var c=json.Deserialize<CurveConfig>(File.ReadAllText(Files.Config));c.Validate();
                    if(c.Profile!=null)throw new Exception("自定义配置不可包含拟合模型。");
                    customConfig=c;savedConfigValid=true;
                }catch(Exception ex) {status.Text="自定义配置无效："+ex.Message;}
            }
            {
                try {
                    bool stored=File.Exists(Files.Balanced);
                    var c=json.Deserialize<CurveConfig>(stored?File.ReadAllText(Files.Balanced):Files.Preset());c.Validate();
                    if(c.Profile==null)throw new Exception("缺少拟合参数。");
                    if(!stored && savedConfigValid)c.Profile.Enabled=false;
                    balancedConfig=c;useBalance.Checked=c.Profile.Enabled;
                    if(useBalance.Checked)savedConfigValid=true;
                }catch(Exception ex) {savedConfigValid=false;status.Text="平衡配置无效，已取消自动接管："+ex.Message;}
            }
            useBalance.Visible=balancedConfig!=null;
            DisplayConfig(useBalance.Checked?balancedConfig:customConfig);
            start.Enabled=stop.Enabled=false;
        }
        void DisplayConfig(CurveConfig c) {
            grid.Rows.Clear();
            boardToggle.Checked=c.BoardEnabled;
            offset.Value=c.Offset;
            foreach(PointConfig p in c.Points) grid.Rows.Add(p.Temperature,p.Fan1,p.Fan2);
            notes.Text=(c.Profile==null?"3 分钟均温，取 CPU 和 GPU 中较高者。":"平衡模式实测 · CPU 82°C / GPU 74°C 渐进全速。")+
                "\n每扇日常 148，高温最高 2000 RPM/分钟。\nUTC+8 00:00–10:00 和电池供电由系统调速。";
            Plot(c);
        }
        static void SaveOne(string path,CurveConfig c) {
            c.Validate();string temporary=path+".tmp";
            File.WriteAllText(temporary,new JavaScriptSerializer().Serialize(c));
            if(File.Exists(path))File.Replace(temporary,path,null);
            else File.Move(temporary,path);
        }
        void SaveConfig(CurveConfig c) {
            bool enable=c.Profile!=null;
            if(!enable){SaveOne(Files.Config,c);customConfig=c;}
            if(enable || (balancedConfig!=null && balancedConfig.Profile.Enabled)) {
                var fit=enable?c:balancedConfig;
                bool previous=fit.Profile.Enabled;
                fit.Profile.Enabled=enable;
                try {SaveOne(Files.Balanced,fit);balancedConfig=fit;}
                catch {fit.Profile.Enabled=previous;throw;}
            }
            savedConfigValid=true;
        }
        void Plot(CurveConfig c) {
            chart.Series[0].Points.Clear();chart.Series[1].Points.Clear();
            var axis=chart.ChartAreas[0].AxisX;
            axis.Maximum=c.Profile==null?110:85;axis.Interval=c.Profile==null?10:5;
            axis.Title=c.Profile==null?"用于曲线的温度 (°C)":"等效温度 (°C) · 基础曲线";
            if(c.Profile==null) {
                foreach(PointConfig p in c.Points) {chart.Series[0].Points.AddXY(p.Temperature,p.Fan1);chart.Series[1].Points.AddXY(p.Temperature,p.Fan2);}
            } else {
                for(int fan=0;fan<2;fan++)for(double x=30;x<=82;x+=0.25) {
                    var series=chart.Series[fan];
                    int i=series.Points.AddXY(x,BalancedProfile.Interpolate(c.Points,x,fan));
                    if(!c.Points.Any(p=>p.Temperature==x))series.Points[i].MarkerStyle=MarkerStyle.None;
                }
            }
        }
    }
    static class Program {
        static void UseNormalScheduling() {
            // The Windows logon task can run below normal priority. Keep both
            // ends of the safety heartbeat at standard interactive priority.
            try {
                using(var self=Process.GetCurrentProcess()) {
                    var p=self.PriorityClass;
                    if(p==ProcessPriorityClass.Idle || p==ProcessPriorityClass.BelowNormal)
                        self.PriorityClass=ProcessPriorityClass.Normal;
                }
            } catch(Exception ex) {Files.Log("PRIORITY_UNCHANGED: "+ex.Message);}
        }
        [STAThread]
        static int Main(string[] args) {
            bool offline=args.Any(a=>a=="--self-test" || a=="--smoke" || a=="--startup-self-test" || a=="--startup-probe");
            if(!offline) {
                try {Files.UseUserStorage();}
                catch(Exception ex) {
                    if(!args.Contains("--watchdog"))MessageBox.Show("无法打开风扇配置目录。"+ex.Message);
                    return 4;
                }
            }
            if(args.Contains("--autostart") || args.Contains("--watchdog"))UseNormalScheduling();
            if(args.Length==3 && args[0]=="--watchdog") return Guard.Watch(int.Parse(args[1]),args[2]);
            if(args.Length>0 && args[0]=="--self-test") {
                var c=CurveConfig.Default();c.Validate();
                if(c.Target(54,47)[0]!=2800 || c.Target(54,47)[1]!=3100) return 1;
                if(c.Target(82,40)[0]!=4500 || c.Target(40,74)[1]!=4800) return 2;
                if(c.Target(10,10)[0]!=2000 || c.Target(100,90)[1]!=4800) return 3;
                var average=new TemperatureAverage();
                DateTime at=new DateTime(2000,1,1);
                for(int i=0;i<90;i++)average.Add(new Snapshot {Cpu=50,Gpu=40,At=at.AddSeconds(i*2)});
                int[] spike=average.Target(c,new Snapshot {Cpu=81,Gpu=40,At=at.AddSeconds(180)});
                if(average.Cpu>51 || spike[0]>=4000) return 5;
                if(average.Target(c,new Snapshot {Cpu=82,Gpu=40,At=at.AddSeconds(182)})[0]!=4500)return 6;
                for(int i=92;i<=182;i++)average.Add(new Snapshot {Cpu=70,Gpu=60,At=at.AddSeconds(i*2)});
                if(average.Cpu!=70 || average.Gpu!=60)return 7;
                average.Add(new Snapshot {Cpu=40,Gpu=45,At=at.AddSeconds(500)});
                if(average.Cpu!=40 || average.Gpu!=45)return 12;
                average.Clear();
                if(average.Target(c,new Snapshot {Cpu=40,Gpu=74,At=at})[1]!=4800)return 13;
                c.Offset=0;
                if(c.Target(81,40)[0]>=4500 || c.Target(40,73)[1]>=4800)return 14;
                if(c.Target(70,40)[0]>=4500 || c.Target(40,70)[1]>=4800)return 15;
                var cold=new TemperatureAverage();
                for(int i=0;i<90;i++)cold.Add(new Snapshot {Cpu=50,Gpu=40,At=at.AddSeconds(i*2)});
                if(cold.Target(c,new Snapshot {Cpu=81,Gpu=73,At=at.AddSeconds(180)})[0]>=4500)return 16;
                if(cold.Target(c,new Snapshot {Cpu=50,Gpu=74,At=at.AddSeconds(182)})[1]!=4800)return 17;
                if(c.Points.Count!=9 || c.Points[8].Temperature!=110)return 18;
                var invalid=CurveConfig.Default();invalid.Points.RemoveAt(4);
                bool missingRejected=false;try {invalid.Validate();}catch {missingRejected=true;}if(!missingRejected)return 19;
                invalid=CurveConfig.Default();invalid.Points[7].Fan1=4400;
                bool maxRejected=false;try {invalid.Validate();}catch {maxRejected=true;}if(!maxRejected)return 20;
                bool rejected=false;try {c.Points[2].Temperature=40;c.Validate();} catch {rejected=true;}
                if(!rejected)return 4;
                File.WriteAllText(Path.Combine(Files.Dir,"curve-self-test.txt"),"PASS: interpolation, positive offset, emergency maximum, endpoint clamp, invalid curve rejection, rolling 180-second window, boost smoothing, CPU82/GPU74 instantaneous override and below-threshold boundaries, 9 fixed nodes 30-110, startup and gap reset. No hardware access.");
                return 0;
            }
            if(args.Length>0 && (args[0]=="--hardware-test" || args[0]=="--watchdog-test")) {
                Backend.CheckMachine();
                bool testOwned;
                using(var testLock=new Mutex(true,@"Local\FanCurve21LE.Single",out testOwned)) {
                    if(!testOwned || File.Exists(Files.Marker)) return 8;
                    try {
                        using(var guard=new Guard(@"Local\FanCurve21LE."+Guid.NewGuid().ToString("N"))) {
                            guard.Start(); var backend=new Backend(); var initial=backend.ReadSnapshot();
                            if(initial.Cpu>80 || initial.Gpu>75 || initial.Fan1>3500 || initial.Fan2>3800) return 9;
                            if(args[0]=="--watchdog-test") {
                                Files.Mark();guard.Pulse.Set();guard.Armed.Set();
                                backend.Write(Backend.Fan1Id,3500);backend.Write(Backend.Fan2Id,3800);
                                Files.Log("WATCHDOG TEST: waiting without heartbeats.");
                                if(!guard.Fault.WaitOne(18000)) {backend.Auto();guard.Armed.Reset();Files.Clear();return 10;}
                                var wait=Stopwatch.StartNew();
                                while(File.Exists(Files.Marker) && wait.ElapsedMilliseconds<6000) Thread.Sleep(200);
                                if(File.Exists(Files.Marker)) {backend.Auto();guard.Armed.Reset();Files.Clear();return 11;}
                                File.WriteAllText(Path.Combine(Files.Dir,"curve-watchdog-test.txt"),"PASS: heartbeat loss triggered independent recovery; manual marker removed.");
                                return 0;
                            }
                            var controller=new Controller(backend,guard);
                            try {
                                var config=CurveConfig.Default(); controller.Enable(config); controller.Tick(initial);
                                // Exercise the same 30s sampling and 60s transition as the actual app.
                                var startupWait=Stopwatch.StartNew();
                                while(startupWait.Elapsed.TotalSeconds<94) {Thread.Sleep(2000);controller.Tick(backend.ReadSnapshot());}
                                int[] expected=(int[])controller.LastTarget.Clone();
                                Snapshot after=null;
                                for(int i=0;i<5;i++) {Thread.Sleep(2000); after=backend.ReadSnapshot();guard.Pulse.Set();}
                                if(Math.Abs(after.Fan1-expected[0])>500 || Math.Abs(after.Fan2-expected[1])>500)
                                    throw new Exception("RPM readback did not converge.");
                                File.WriteAllText(Path.Combine(Files.Dir,"curve-hardware-test.json"),
                                    new JavaScriptSerializer().Serialize(new {Before=initial,Target=expected,After=after}));
                            } finally {controller.Restore();}
                            return 0;
                        }
                    } finally {testLock.ReleaseMutex();}
                }
            }
            if(args.Length>0 && args[0]=="--startup-self-test") {
                try {return LoginStartup.SelfTest()?0:1;}
                catch(Exception ex) {File.WriteAllText(Path.Combine(Files.Dir,"startup-self-test.txt"),ex.ToString());return 1;}
            }
            bool smoke=args.Length>0 && args[0]=="--smoke";
            if(smoke) Application.ThreadException+=(sender,error)=> {File.WriteAllText(Path.Combine(Files.Dir,"curve-layout-error.txt"),error.Exception.ToString());Environment.Exit(1);};
            if(args.Length>0 && args[0]=="--restore-auto") {
                try {bool acquired; using(var lockout=new Mutex(true,@"Local\FanCurve21LE.Single",out acquired)) {
                    if(!acquired) {MessageBox.Show("请在正在运行的曲线窗口中点击恢复自动。"); return 2;}
                    try {Backend.CheckMachine();new Backend().Auto();Files.Clear();Files.Log("CLI restore commands sent.");return 0;}
                    finally {lockout.ReleaseMutex();}
                }}
                catch(Exception ex) {Files.Log(ex.ToString());return 1;}
            }
            bool owned;
            bool trayLaunch=args.Contains("--autostart") || args.Contains("--tray");
            using(var single=new Mutex(true,@"Local\FanCurve21LE.Single",out owned)) {
                if(!owned) {if(trayLaunch)return 0;MessageBox.Show("曲线程序已在运行。");return 1;}
                try {
                    if(!offline) {
                        try {Files.ImportPrevious(Files.Dir);}
                        catch(Exception ex){Files.Log("PROFILE_IMPORT_FAILED "+ex.Message);MessageBox.Show("旧配置读取失败，已取消启动。"+ex.Message);return 4;}
                    }
                    Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                    using(var form=new MainForm(smoke,args.Contains("--autostart"))) {
                        if(trayLaunch) {
                            using(var context=new TrayApplicationContext(form))Application.Run(context);
                        } else Application.Run(form);
                    }
                    return 0;
                } finally {single.ReleaseMutex();}
            }
        }
    }
}
