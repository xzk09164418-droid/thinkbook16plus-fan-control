using System;
using System.IO;
using System.IO.MemoryMappedFiles;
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

#if !POLICY_PACKAGE
[assembly:System.Reflection.AssemblyTitle("FanCurve")]
[assembly:System.Reflection.AssemblyVersion("0.5.2.0")]
[assembly:System.Reflection.AssemblyFileVersion("0.5.2.0")]
#endif

namespace ThinkBookFanCurve {
    public sealed class Snapshot {
        internal BoardFrame Board;
        internal string PlatformMode;
        internal int WindowsChoice=-1;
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
            if(s.Fan1==0 || s.Fan2==0)return "存在零转速回读";
            if(s.Fan1<1000 || s.Fan2<1000)return "存在低转速回读";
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
                    if(!p.WaitForExit(1250)) {try {p.Kill();}catch{}throw new GpuTemperatureException("GPU 温度读取超时。");}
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
        // Leave time in the 2.5 s end-to-end snapshot budget for WMI.
        const int GpuBudgetMs=1900;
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
        public void Fail(double now,bool wantsControl,bool protecting=false) {
            Waiting=true;ResumeRequested|=wantsControl;HealthyCount=0;lastHealthy=double.NaN;
            failures=Math.Min(failures+1,4);NextAttempt=now+(protecting?1:Math.Min(60,10*Math.Pow(2,failures-1)));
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
    public sealed class Backend : IFanHardware,ISafetyDevice {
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
        public int Read(uint id) {return Read(id,TimeSpan.FromSeconds(3));}
        int Read(uint id,TimeSpan limit) {
            lock(sync) {
            using(var input=device.GetMethodParameters("GetFeatureValue")) {
                input["IDs"]=id;
                using(var output=device.InvokeMethod("GetFeatureValue",input,new InvokeMethodOptions {Timeout=limit})) {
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
                Submit(()=>device.InvokeMethod("SetFeatureValue",input,new InvokeMethodOptions {Timeout=TimeSpan.FromSeconds(3)}));
            }
        }
        }
        internal static void Submit(Func<IDisposable> invoke) {
            // NJCN66WW's SetFeatureValue has no out parameters. The provider
            // can apply the command and return null for BOTH manual and Auto.
            // Propagate invocation errors, dispose optional output, and use
            // actual tach readings to assess motion.
            using(var optional=invoke()) {}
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
            // Avoid clearing the shared PWM a second time on success.
            try {Write(Fan1Id,0);}
            catch {
                try {Write(Fan2Id,0);}
                catch(Exception ex){throw new Exception("两个自动恢复命令均失败。",ex);}
            }
        }
        internal TachReading ReadTach() {
            var limit=TimeSpan.FromMilliseconds(140);
            return new TachReading(Read(Fan1Id,limit),Read(Fan2Id,limit),PlatformState.Read());
        }
        public Snapshot ReadSnapshot(){return ReadSnapshot(null);}
        internal Snapshot ReadSnapshot(Action hot) {
            return Collect(Read,gpuReader.Read,hot);
        }
        internal static Snapshot Collect(Func<uint,int> read,Func<int> gpuReader,Action hot) {
            // Tell a live guard about a valid high temperature as soon as it
            // arrives, even if the other sensor or the UI never responds.
            int cpu=read(CpuId);
            if(hot!=null && EmergencyCooling.CriticalCpu(cpu))hot();
            int gpu=gpuReader();
            if(hot!=null && EmergencyCooling.CriticalGpu(gpu))hot();
            int fan1=read(Fan1Id), fan2=read(Fan2Id);
            if(cpu<10 || cpu>110 || gpu<10 || gpu>105 || fan1<0 || fan1>6500 || fan2<0 || fan2>6500)
                throw new Exception("温度或转速读数超出合理范围。");
            return new Snapshot {Cpu=cpu,Gpu=gpu,Fan1=fan1,Fan2=fan2,PlatformMode=PlatformState.Read(),
                WindowsChoice=ModeLink.WindowsChoice(),At=DateTime.Now};
        }
        public void Dispose() {PauseGpu();lock(sync) {if(device!=null) {device.Dispose();device=null;}}}
    }
    public static class Files {
        public static readonly string Dir=AppDomain.CurrentDomain.BaseDirectory;
        static string state=Dir;
        public static string Marker {get{return Path.Combine(state,"curve-recovery.json");}}
        public static string Config {get{return Path.Combine(state,"curve-settings.json");}}
        public static string Balanced {get{return Path.Combine(state,"curve-balance.json");}}
        public static string Plan {get{return Path.Combine(state,"curve-groups.json");}}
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
        public static void Mark(string owner=null) {
            Guid id;
            string token=owner!=null && Guid.TryParseExact(owner.Substring(owner.LastIndexOf('.')+1),"N",out id)?
                ",\"Session\":\""+id.ToString("N")+"\"":"";
            File.WriteAllText(Marker,"{\"Model\":\"21LE\",\"BIOS\":\"NJCN66WW\",\"ManualControlMayBeActive\":true"+token+"}");
        }
        internal static bool Owns(string owner) {
            if(!File.Exists(Marker))return true;
            string key=owner.Substring(owner.LastIndexOf('.')+1);
            string saved=File.ReadAllText(Marker);
            return !saved.Contains("\"Session\"") || saved.Contains("\"Session\":\""+key+"\"");
        }
        public static void Clear() {
            if(File.Exists(Marker))File.Delete(Marker);
            var old=Path.Combine(Dir,"curve-recovery.json");
            if(!String.Equals(old,Marker,StringComparison.OrdinalIgnoreCase) && File.Exists(old))File.Delete(old);
        }
    }
    public sealed class Guard : IDisposable {
        public readonly EventWaitHandle Pulse, Armed, Fault, Ready, Stop, PolicyBeat;
        internal readonly EventWaitHandle Wake,Resume;
        readonly MemoryMappedFile clock;
        readonly MemoryMappedViewAccessor stamp;
        // The x64 owner publishes one aligned monotonic timestamp. If both
        // processes were starved, a queued pulse is not proof of a fresh tick.
        internal int AgeMs {
            get {
                long elapsed=Stopwatch.GetTimestamp()-stamp.ReadInt64(0);
                return elapsed<0?Int32.MaxValue:(int)Math.Min(Int32.MaxValue,elapsed*1000.0/Stopwatch.Frequency);
            }
        }
        internal void Progress(bool policy) {
            stamp.Write(0,Stopwatch.GetTimestamp());
            Pulse.Set();if(policy)PolicyBeat.Set();
        }
        internal void RequestBackup() {
            if(!Armed.WaitOne(0) || Stop.WaitOne(0))return;
            Resume.Reset();Fault.Set();Wake.Set();
        }
        public readonly Mutex Gate;
        public Process Child;
        readonly string name;
        internal string EventBase {get{return name;}}
        internal bool Paired {get;private set;}
        public Guard(string eventBase):this(eventBase,@"Global\FanCurve21LE.Hardware") {}
        internal Guard(string eventBase,string gateName) {
            name=eventBase;
            Pulse=new EventWaitHandle(false,EventResetMode.AutoReset,name+".pulse");
            PolicyBeat=new EventWaitHandle(false,EventResetMode.AutoReset,name+".policy");
            Armed=new EventWaitHandle(false,EventResetMode.ManualReset,name+".armed");
            Fault=new EventWaitHandle(false,EventResetMode.ManualReset,name+".fault");
            Ready=new EventWaitHandle(false,EventResetMode.ManualReset,name+".ready");
            Stop=new EventWaitHandle(false,EventResetMode.ManualReset,name+".stop");
            Wake=new EventWaitHandle(false,EventResetMode.AutoReset,name+".wake");
            Resume=new EventWaitHandle(false,EventResetMode.AutoReset,name+".resume");
            clock=MemoryMappedFile.CreateOrOpen(name+".stamp",8);
            stamp=clock.CreateViewAccessor(0,8);
            Gate=new Mutex(false,gateName);
        }
        public bool Lock(int milliseconds) {
            try {return Gate.WaitOne(milliseconds);} catch(AbandonedMutexException) {return true;}
        }
        void Launch(string exe,bool paired) {
            Ready.Reset();Stop.Reset();PolicyBeat.Reset();Resume.Reset();Wake.Reset();
            Paired=paired;
            using(var me=Process.GetCurrentProcess())
                Child=Process.Start(new ProcessStartInfo(exe,"--watchdog "+me.Id+" "+name) {
                    UseShellExecute=false,CreateNoWindow=true
                });
            var start=Stopwatch.StartNew();
            while(Alive && start.ElapsedMilliseconds<5000) {
                if(Ready.WaitOne(50) && Alive) {
                    Files.Log("WATCHDOG_READY version="+typeof(Guard).Assembly.GetName().Version+
                        " paired="+paired+" timeoutMs="+EmergencyCooling.TimeoutMs);
                    return;
                }
            }
            if(Alive && !Armed.WaitOne(0))Stop.Set();
            throw new Exception("异常退出保护进程未能启动。");
        }
        public void Start() {
            if(Alive)throw new InvalidOperationException("已有看护进程。");
            if(Child!=null){Child.Dispose();Child=null;}
            using(var companion=PolicyPair.OpenInstalled()){
                if(companion!=null) {
                    try{Launch(companion.Name,true);return;}
                    catch(Exception e) {
                        // Never launch a competing guard after a slow handshake.
                        if(Alive)throw;
                        Files.Log("WATCHDOG_PAIR_FAILED "+e.GetType().Name);
                        if(Child!=null){Child.Dispose();Child=null;}
                    }
                }
            }
            Launch(Application.ExecutablePath,false);
        }
        public bool Alive {get {return Child!=null && !Child.HasExited;}}
        internal void StopReleased() {
            if(Child==null)return;
            Stop.Set();
            if(!Child.WaitForExit(4500))throw new TimeoutException("正在等待看护完成还原，请稍后重试。");
            Child.Dispose();Child=null;Paired=false;
        }
        public static int Watch(int parentId,string eventBase,bool policy=false) {
            const string prefix=@"Local\FanCurve21LE.";
            Guid session;
            if(!eventBase.StartsWith(prefix,StringComparison.Ordinal) ||
               !Guid.TryParseExact(eventBase.Substring(prefix.Length),"N",out session))return 2;
            try{Thread.CurrentThread.Priority=ThreadPriority.AboveNormal;}catch{}
            try{using(var me=Process.GetCurrentProcess())me.PriorityClass=ProcessPriorityClass.AboveNormal;}catch{}
            try {return WatchWithGate(parentId,eventBase,@"Global\FanCurve21LE.Hardware",policy);}
            finally {OemTrace.CleanAfterExit();}
        }
        internal static int WatchWithGate(int parentId,string eventBase,string gateName,bool policy=false) {
            // A late child must not recreate a new, permanently idle session
            // after its parent has abandoned the 5 s startup handshake. Keep
            // the original stop event open across the construction race.
            EventWaitHandle ownerStop;
            try {ownerStop=EventWaitHandle.OpenExisting(eventBase+".stop");}
            catch(WaitHandleCannotBeOpenedException){return 0;}
            using(ownerStop) {
                if(ownerStop.WaitOne(0))return 0;
                return WatchSession(parentId,eventBase,gateName,policy);
            }
        }
        static int WatchSession(int parentId,string eventBase,string gateName,bool policy) {
            using(var guard=new Guard(eventBase,gateName)) {
                Process parent;
                try {parent=Process.GetProcessById(parentId);} catch {return 1;}
                bool paired=false;
                if(policy)try {
                    var owner=new FileInfo(parent.MainModule.FileName);
                    using(var me=Process.GetCurrentProcess())
                        paired=parent.Id!=me.Id && parent.SessionId==me.SessionId &&
                            owner.Name.Equals("FanCurve.exe",StringComparison.OrdinalIgnoreCase) &&
                            FileVersionInfo.GetVersionInfo(owner.FullName).FileVersion==typeof(Guard).Assembly.GetName().Version.ToString() &&
                            owner.Directory.Parent.FullName.Equals(new DirectoryInfo(
                                AppDomain.CurrentDomain.BaseDirectory).Parent.FullName,StringComparison.OrdinalIgnoreCase);
                } catch {}
                if(policy && !paired){parent.Dispose();return 2;}
                if(!policy && gateName==@"Global\FanCurve21LE.Hardware") {
                    try {
                        using(var me=Process.GetCurrentProcess())
                            if(parent.Id==me.Id || parent.SessionId!=me.SessionId ||
                               !String.Equals(parent.MainModule.FileName,me.MainModule.FileName,StringComparison.OrdinalIgnoreCase)) {
                                parent.Dispose();return 2;
                            }
                    }catch{parent.Dispose();return 2;}
                }
                using(var ac=paired && FanACPolicy.Settings.OptedIn?new PowerWatch(guard,parent):null)
                using(var parentExited=new EventWaitHandle(false,EventResetMode.ManualReset)) {
                parentExited.SafeWaitHandle=new Microsoft.Win32.SafeHandles.SafeWaitHandle(parent.Handle,false);
                new SafetyWatch(guard,()=>new Backend(),EmergencyCooling.Online,
                    ()=>parentExited.WaitOne(0),SafetyWatch.Warn).Run(parentExited);
                }
                parent.Dispose();
            }
            return 0;
        }
        public void Dispose() {
            if(Child!=null)Stop.Set();
            Pulse.Dispose();PolicyBeat.Dispose();Armed.Dispose();Fault.Dispose();Ready.Dispose();
            Wake.Dispose();Resume.Dispose();stamp.Dispose();clock.Dispose();
            Stop.Dispose();Gate.Dispose();if(Child!=null)Child.Dispose();
        }
    }
    public sealed class RpmDeviationMonitor {
        // A mode change alone is not evidence that a manual target was lost.
        // Count observations and rate-limit repairs independently for each fan.
        sealed class Fan {
            internal int Count;
            internal double Duration;
            internal bool Due;
            internal string Reason {get{return !Due?"-":band==2?"zero":band==1?"slow":"low";}}
            double first,last=double.NaN,lastRepair=double.NegativeInfinity,healthySince=double.NaN,weakSince;
            int target,band=-1,repairs,weakCount;
            void ClearRun() {Count=weakCount=0;Duration=0;Due=false;band=-1;}
            public void Reset() {
                ClearRun();target=repairs=0;last=healthySince=double.NaN;
                lastRepair=double.NegativeInfinity;
            }
            public void Written(double now,bool correction) {
                ClearRun();healthySince=double.NaN;
                if(correction) {
                    lastRepair=now;repairs=Math.Min(4,repairs+1);
                }
            }
            public void Observe(double now,double age,int requested,int actual,bool tableHandoff=false) {
                Due=false;
                if(now<last)Reset();
                if(now==last)return;
                if(target!=requested || now-last>6 || (band>0 && now-last>2.5)) {
                    ClearRun();healthySince=double.NaN;
                }
                target=requested;last=now;
                if(actual<0 || actual>6500 || requested<=0 || age<0) {
                    ClearRun();healthySince=double.NaN;return;
                }
                if(requested-actual<300) {
                    ClearRun();
                    // Overspeed is not a reason to fight an EC protection boost.
                    if(Math.Abs(requested-actual)>=300)healthySince=double.NaN;
                    else {
                        if(double.IsNaN(healthySince))healthySince=now;
                        if(now-healthySince>=6){repairs=0;lastRepair=double.NegativeInfinity;}
                    }
                    return;
                }
                healthySince=double.NaN;
                // A zero tach sample may be a stale EC cache entry. It cannot
                // inherit the time spent in a nonzero underspeed run.
                int current=actual==0?2:actual<1000?1:0;
                if(current==0 && age<10){ClearRun();return;}
                if(band!=current) {
                    Count=0;Duration=0;
                    if(current==0 || band<=0)weakCount=0;
                }
                band=current;
                if(Count==0)first=now;
                Count++;Duration=now-first;
                if(band>0 && weakCount++==0)weakSince=now;
                // Allow spin-up and ignore near-duplicate zero readings.
                // A full or interleaved sample can confirm a sustained stop.
                bool stopped=band==2 && Count>=2 && Duration>=(tableHandoff?0.12:0.45) && age>=3;
                // A rotor can coast below 1000 without reporting exactly zero
                // on every poll. Require three samples for that mixed case.
                bool slow=band>0 && weakCount>=3 && now-weakSince>=1.8 && age>=4;
                bool sustained=stopped || slow || (band==0 && Count>=3 && Duration>=3.5);
                double retry=band>0?Math.Min(30,4*(1<<Math.Max(0,repairs-1))):
                    Math.Min(60,12*(1<<Math.Max(0,repairs-1)));
                Due=sustained && now-lastRepair>=retry;
            }
            public void ObserveTach(double now,double age,int requested,int actual,bool tableHandoff) {
                Due=false;
                // Extra samples can clear a false alarm. They only qualify a
                // repair for a confirmed stop, never for ordinary underspeed.
                if(actual==0 || requested-actual<300)Observe(now,age,requested,actual,tableHandoff);
                else if(band>0 && actual>0) {
                    if(actual<1000)Observe(now,age,requested,actual);
                    else ClearRun();
                }
                if(actual!=0)Due=false;
            }
        }
        readonly Fan first=new Fan(),second=new Fan();
        public int Count {get {return Math.Max(first.Count,second.Count);}}
        public double Duration {get {return Math.Max(first.Duration,second.Duration);}}
        public bool Fan1Due {get {return first.Due;}}
        public bool Fan2Due {get {return second.Due;}}
        internal string Reason1 {get{return first.Reason;}}
        internal string Reason2 {get{return second.Reason;}}
        public void Reset() {first.Reset();second.Reset();}
        public bool Observe(double now,double age,int target1,int target2,int actual1,int actual2) {
            return Observe(now,age,age,target1,target2,actual1,actual2);
        }
        public bool Observe(double now,double age1,double age2,int target1,int target2,int actual1,int actual2) {
            return Observe(now,age1,age2,target1,target2,actual1,actual2,false);
        }
        internal bool Observe(double now,double age1,double age2,int target1,int target2,int actual1,int actual2,bool tableHandoff) {
            first.Observe(now,age1,target1,actual1,tableHandoff);
            second.Observe(now,age2,target2,actual2,tableHandoff);
            return Fan1Due || Fan2Due;
        }
        public void Wrote(bool fan1,bool fan2) {if(fan1)first.Reset();if(fan2)second.Reset();}
        internal void ObserveTach(double now,double age1,double age2,int[] target,TachReading t,bool tableHandoff=false) {
            first.ObserveTach(now,age1,target[0],t.First,tableHandoff);
            second.ObserveTach(now,age2,target[1],t.Second,tableHandoff);
        }
        internal void Wrote(double now,bool fan1,bool fan2,bool repair1,bool repair2) {
            if(fan1)first.Written(now,repair1);
            if(fan2)second.Written(now,repair2);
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
        readonly Label notes=new Label {AutoSize=true,Dock=DockStyle.Fill,Margin=new Padding(0,0,10,0)};
        readonly DataGridView grid=new DataGridView();
        readonly NumericUpDown offset=new NumericUpDown();
        readonly Button start=new Button(), stop=new Button(), save=new Button(), registerStartup=new Button(), removeStartup=new Button();
        readonly Label startupStatus=new Label();
        bool pendingAuto,savedConfigValid; readonly bool loginLaunch; DateTime startupDeadline;
        string lastInitError;
        readonly Chart chart=new Chart();
        readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer();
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
        void RequestExit() {
            exitRequested=true;
            if(guard!=null && guard.Armed.WaitOne(0))guard.Stop.Set();
            if(!busy)Close();
        }
        Microsoft.Win32.PowerModeChangedEventHandler powerHandler;
        public MainForm(bool smoke, bool autostart) {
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

            BuildEditor();
            LoadConfig();
            RefreshStartupStatus();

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
                reviewTimer.Tick+=(s,e)=>ReviewStep();
                tableWatch=new FanTableWatch(()=> {
                    double at=sensorClock.Elapsed.TotalSeconds;
                    dispatcher.BeginInvoke((Action)(()=> {
                        if(sensorClock.Elapsed.TotalSeconds-at<=0.5)RequestReview(true);
                    }));
                });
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
            FormClosed+=(s,e)=> {
                if(tableWatch!=null)tableWatch.Dispose();
                reviewTimer.Stop();reviewTimer.Dispose();StopBoard(true);
                if(powerHandler!=null)Microsoft.Win32.SystemEvents.PowerModeChanged-=powerHandler;
                timer.Dispose();tray.Dispose();trayMenu.Dispose();dispatcher.Dispose();
                if(guard!=null)guard.Dispose();
                if(controller!=null && !busy)controller.Hardware.Dispose();
            };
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
                newGuard=new Guard(@"Local\FanCurve21LE."+Guid.NewGuid().ToString("N"));
                controller=new Controller(backend,newGuard);guard=newGuard;
                lastInitError=null;
                status.Text=pendingAuto?"登录启动：等待有效温度后接管。":
                    (loginLaunch && !savedConfigValid?"自动接管已取消：没有有效的已保存曲线，请保存后重新注册。":
                    (File.Exists(Files.Marker)?"检测到未恢复记录，请先点击恢复自动。":"当前为监控状态，点击「开始接管」后调速。"));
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
                if(controller!=null && controller.Active && !suspended && !closing &&
                   !exitRequested && !battery.Paused && ReadPowerStatus()==PowerLineStatus.Online &&
                   !guard.Stop.WaitOne(0)) {
                    try {controller.Protect();message+=" 看护已收到满速请求，等待双扇回读。";}
                    catch(Exception backup) {message+=" 满速保护未确认，请停止高负载并检查散热。"+backup.Message;}
                } else if(controller!=null && (controller.Active || guard.Armed.WaitOne(0))) {
                    try {controller.Restore();message+=" 已发送恢复自动控制命令。";}
                    catch(Exception restore) {message+=" 恢复未完成。"+restore.Message;}
                }
                status.Text=message;Files.Log(message);UpdateControls();
            }
        }
        void HandlePowerChange(Microsoft.Win32.PowerModes mode) {
            if(closing || exitRequested)return;
            if(mode==Microsoft.Win32.PowerModes.Suspend) {
                if(suspended)return;
                suspended=true;powerGeneration++;timer.Stop();reviewTimer.Stop();cadence.CancelReview();actualState.Clear();StopBoard(false);
                resumeAfterSleep=pendingAuto || gpuRecovery.ResumeRequested || battery.ResumeRequested || (controller!=null && controller.Active);
                pendingAuto=false;gpuRecovery.Cancel();
                RunAction(()=> {
                    if(controller!=null)controller.Hardware.PauseGpu();
                    if(controller!=null && (controller.Active || guard.Armed.WaitOne(0)))controller.Restore();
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
            if(online && !wasPaused && controller!=null && controller.Active &&
               guard.Stop.WaitOne(0) && !closing && !exitRequested && !suspended) {
                // The guard can observe an unplug and release while the UI
                // is stalled across both power events. Discard that poll.
                powerGeneration++;actualState.Clear();gpuRecovery.Cancel();
                pendingAuto=true;startupDeadline=DateTime.UtcNow.AddMinutes(2);
                RunAction(()=>controller.Restore());
                Files.Log("AC_RECHECK guard released during missed power change");
            }
            timer.Interval=online?(controller!=null && controller.Active?500:2000):3600000;
            bool allowed=false,success=false;
            RunAction(()=> {
                if(!online && boardMonitor!=null)StopBoard(false);
                allowed=battery.Check(online,pendingAuto || gpuRecovery.ResumeRequested || (controller!=null && controller.Active),()=> {
                    pendingAuto=false;gpuRecovery.Cancel();
                    if(controller!=null) {
                        controller.Hardware.PauseGpu();
                        if(controller.Active || guard.Armed.WaitOne(0) || File.Exists(Files.Marker))controller.Restore();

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
            if(wasPaused!=battery.Paused) {powerGeneration++;reviewTimer.Stop();cadence.CancelReview();actualState.Clear();}
            if(battery.Paused) {
                readings.Text="电池供电／外接电源未确认：已停止温度与转速采样";
                targetText.Text=battery.Released?"目标：系统自动控制":"目标：等待确认恢复系统控制";
                if(success)status.Text=battery.ResumeRequested?"节电待机：接通电源后恢复曲线；电源事件检测，每小时兜底检查。":"节电待机：接通电源后恢复监控；电源事件检测，每小时兜底检查。";
            }
            UpdateControls();return allowed;
        }
        readonly PollCadence cadence=new PollCadence();
        readonly StartupReadiness startupReadiness=new StartupReadiness();
        readonly System.Windows.Forms.Timer reviewTimer=new System.Windows.Forms.Timer {Interval=160};
        FanTableWatch tableWatch;
        void RequestReview(bool tableChanged) {
            if(closing || suspended || exitRequested || battery.Paused || pendingAuto ||
               gpuRecovery.Waiting || controller==null || !controller.Active ||
               !(controller.Hardware is Backend) || controller.Emergency || controller.IsTransition)return;
            if(!cadence.RequestReview(sensorClock.Elapsed.TotalSeconds))return;
            Files.Log("TACH_REVIEW reason="+(tableChanged?"table":"zero"));
            reviewTimer.Start();
            if(tableChanged)ReviewStep();
        }
        void ReviewStep() {
            if(closing || suspended || exitRequested || battery.Paused || pendingAuto || gpuRecovery.Waiting ||
               controller==null || !controller.Active || !cadence.Reviewing(sensorClock.Elapsed.TotalSeconds)) {
                reviewTimer.Stop();cadence.CancelReview();return;
            }
            if(!busy)PollCore(true);
        }
        void Poll() {PollCore(false);}
        void HotStartup(int generation) {
            if(generation!=powerGeneration || closing || suspended || exitRequested ||
               !pendingAuto || !savedConfigValid || battery.Paused || controller==null ||
               controller.Active || ReadPowerStatus()!=PowerLineStatus.Online ||
               DateTime.UtcNow>startupDeadline)return;
            RunAction(()=>{
                controller.Enable(savedPlan.Copy(),explicitStart,true);
                explicitStart=pendingAuto=false;controller.Protect();
                targetText.Text="高温启动 · 看护请求 4500 / 4800 RPM，等待双扇回读";
                Files.Log("HOT_START pending full snapshot");
            });
        }
        void PollCore(bool review) {
            if(closing || suspended)return;
            if(exitRequested) {if(!busy)Close();return;}
            if(!CheckPower())return;
            // Re-evaluate the clock immediately before dispatching a fresh reading.
            // A schedule transition never releases control or changes the power mode.
            if(busy)return;
            if(!gpuRecovery.Due(sensorClock.Elapsed.TotalSeconds))return;
            if(controller==null) {TryInitialize();if(controller==null)return;}
            if(pendingAuto && !controller.Active && File.Exists(Files.Marker)) {
                // Re-arm before reading the sensors. A recovery file alone
                // cannot tell us the current temperature or fan speed.
                RunAction(()=>{
                    controller.Enable(savedPlan.Copy(),explicitStart,true);explicitStart=false;
                    pendingAuto=false;controller.ClaimRecovery();
                });
            }
            if(controller.Hardware is Backend)StartBoard();
            int sampleGeneration=powerGeneration;
            double requestedAt=sensorClock.Elapsed.TotalSeconds;
            var backend=controller.Hardware as Backend;
            bool active=controller.Active && !pendingAuto && !gpuRecovery.Waiting;
            bool eligible=backend!=null && controller.CanSampleTach;
            var job=review?cadence.Review(requestedAt,sampleGeneration,active,eligible):
                cadence.Select(requestedAt,sampleGeneration,active,eligible);
            if(job==PollJob.Skip)return;
            busy=true;
            // A per-poll capability cannot address a later guard session.
            var watch=guard;
            bool earlyAlarm=active && !controller.Emergency && watch!=null && watch.Armed.WaitOne(0);
            bool starting=pendingAuto && !controller.Active;
            bool measuredHot=false;
            // Hardware work stays off the UI thread. Only one poll exists at a time.
            ThreadPool.QueueUserWorkItem(_=> {
                Snapshot snapshot=null;Exception failure=null;TachReading tach=null;
                try {
                    if(job==PollJob.Tach)tach=backend.ReadTach();
                    else if(backend!=null)snapshot=backend.ReadSnapshot(()=>{
                        if(measuredHot)return;
                        measuredHot=true;
                        if(earlyAlarm && sampleGeneration==Volatile.Read(ref powerGeneration) &&
                           EmergencyCooling.Online())watch.RequestBackup();
                        else if(starting)dispatcher.BeginInvoke((Action)(()=>HotStartup(sampleGeneration)));
                    });
                    else snapshot=controller.Hardware.ReadSnapshot();
                }
                catch(Exception ex) {failure=ex;}
                try {
                    dispatcher.BeginInvoke((Action)(()=> {
                        busy=false;if(closing)return;
                        if(exitRequested) {Close();return;}
                        if(suspended || !CheckPower()) {controller.Hardware.PauseGpu();return;}
                        if(sampleGeneration!=powerGeneration)return;
                        if(job==PollJob.Tach) {
                            double now=sensorClock.Elapsed.TotalSeconds;
                            if(failure!=null || tach==null || now-requestedAt>0.30) {
                                cadence.SkipTachFor(now,30);
                                Files.Log("TACH_SKIP slow or unavailable optional reading");
                            } else if(!pendingAuto && !gpuRecovery.Waiting) {
                                RunAction(()=>controller.InspectTach(tach));
                                if(!review && (tach.First==0 || tach.Second==0))RequestReview(false);
                            }
                            return;
                        }
                        // Never apply a delayed snapshot after a blocked WMI query or UI stall.
                        if(failure==null && sensorClock.Elapsed.TotalSeconds-requestedAt>2.5)
                            failure=new TimeoutException("传感器采样超时。");
                        if(failure!=null) {
                            if(measuredHot && starting)HotStartup(sampleGeneration);
                            HandleSensorFailure(failure);return;
                        }
                        snapshot.Board=ReadBoard();
                        if(gpuRecovery.Waiting) {
                            bool resume=gpuRecovery.ResumeRequested;
                            bool healthy=gpuRecovery.Healthy(sensorClock.Elapsed.TotalSeconds);
                            if(controller.Active) {
                                if(healthy) {
                                    gpuRecovery.Cancel();
                                    Files.Log("SENSOR_RECOVERED active emergency monitoring retained");
                                }
                                RunAction(()=>{controller.Tick(snapshot);ShowSnapshot(snapshot);});
                                UpdateControls();return;
                            }
                            if(!healthy && !(resume && EmergencyCooling.Hot(snapshot))) {
                                readings.Text=String.Format("CPU {0}°C    GPU {1}°C（恢复确认 {2}/3）",snapshot.Cpu,snapshot.Gpu,gpuRecovery.HealthyCount);
                                status.Text="温度读取已恢复，等待连续 3 次有效读数后"+(resume?"重新接管。":"恢复监控。");
                                return;
                            }
                            gpuRecovery.Cancel();
                            pendingAuto=resume;startupDeadline=DateTime.UtcNow.AddMinutes(2);
                            Files.Log("SENSOR_RECOVERED confirmed="+healthy+" resume="+resume);
                        }
                        if(pendingAuto) {
                            if(DateTime.UtcNow>startupDeadline) {
                                pendingAuto=false;status.Text="登录自动接管超时，保持固件自动控制。";
                            } else if(backend!=null && !EmergencyCooling.Hot(snapshot) && !File.Exists(Files.Marker) &&
                                startupReadiness.Wait(sensorClock.Elapsed.TotalSeconds,sampleGeneration,snapshot)) {
                                status.Text="风扇正在运转，等待首组板温后接管。";
                                timer.Interval=500;
                            } else {
                                pendingAuto=false;
                                RunAction(()=> {
                                    var c=savedPlan.Copy();c.Validate();
                                    controller.Enable(c,explicitStart,EmergencyCooling.Hot(snapshot));explicitStart=false;
                                    controller.Tick(snapshot);ShowSnapshot(snapshot);
                                    Files.Log("CURVE_ENABLED mode="+controller.Mode+" day="+c.Day);
                                });
                            }
                        } else {
                            RunAction(()=>{controller.Tick(snapshot);ShowSnapshot(snapshot);});
                            if(snapshot.Fan1==0 || snapshot.Fan2==0)RequestReview(false);
                        }
                        UpdateControls();
                    }));
                } catch {busy=false;}
            });
        }
        void HandleSensorFailure(Exception failure) {
            actualState.Clear();
            bool active=controller!=null && controller.Active;
            gpuRecovery.Fail(sensorClock.Elapsed.TotalSeconds,pendingAuto || active,active);
            pendingAuto=false;
            bool requested=false;
            if(active) {
                try{controller.Protect();requested=guard.Fault.WaitOne(0);}
                catch(Exception e){Files.Log("BACKUP_FAILED "+e.GetType().Name);}
            }
            int seconds=(int)Math.Ceiling(Math.Max(0,gpuRecovery.NextAttempt-sensorClock.Elapsed.TotalSeconds));
            readings.Text="温度读取暂不可用（未使用旧读数）";
            targetText.Text=requested?"看护已收到 4500 / 4800 RPM 请求，等待实测":
                active?"散热未确认，请停止高负载并检查风扇":"当前未接管";
            status.Text=failure.Message+" "+seconds+" 秒后重试，连续 3 次有效读数后复核。";
            Files.Log((failure is GpuTemperatureException?"GPU_RETRY: ":"SENSOR_RETRY: ")+failure.Message+
                " retrySeconds="+seconds+" resume="+gpuRecovery.ResumeRequested+" backup="+requested);
            UpdateControls();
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
            if(args.Length==1 && args[0]=="--ipf-reader")return IpfReader.MainReader();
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
                try {
                    PlanSelfCheck.Verify();
                    File.WriteAllText(Path.Combine(Files.Dir,"curve-self-test.txt"),
                        "PASS: four groups, five inputs, day/night modes, thermal hysteresis, target floors and custom trigger. No hardware access.");
                    return 0;
                } catch(Exception e) {
                    File.WriteAllText(Path.Combine(Files.Dir,"curve-self-test.txt"),e.ToString());return 1;
                }
            }
            if(args.Length>0 && args[0]=="--startup-self-test") {
                try {return LoginStartup.SelfTest()?0:1;}
                catch(Exception ex) {File.WriteAllText(Path.Combine(Files.Dir,"startup-self-test.txt"),ex.ToString());return 1;}
            }
            bool controlsHardware=!args.Contains("--smoke");
            bool primary;
            using(var exclusive=new Mutex(true,controlsHardware?@"Global\FanCurve21LE.Single":null,out primary)) {
                if(!primary) {
                    if(!args.Contains("--autostart") && !args.Contains("--tray"))MessageBox.Show("FanCurve 正在运行，请从托盘打开。");
                    return args.Contains("--autostart") || args.Contains("--tray")?0:2;
                }
                try {
                    if(!offline)PowerWatch.Recover();
                    return Run(args);
                }finally{exclusive.ReleaseMutex();}
            }
        }
        static int Run(string[] args) {
            bool offline=args.Contains("--smoke") || args.Contains("--startup-probe");
            // Fault injection belongs in the isolated regression executable.
            // Do not starve a live hardware watchdog as a diagnostic.
            if(args.Contains("--hardware-test") || args.Contains("--watchdog-test"))return 2;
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
