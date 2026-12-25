using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;


namespace FanACPolicy {
    // Policy overlay for one signed OEM package. No driver or service changes.
    internal struct State {
        internal Guid Scheme,AcMode,DcMode;
        internal uint Ac,Dc;
        internal bool Online;
        internal bool SameSettings(State b) {
            return Scheme==b.Scheme && AcMode==b.AcMode && DcMode==b.DcMode && Dc==b.Dc;
        }
        public override string ToString() {
            return "Lenovo Dispatcher AC="+Ac+" DC="+Dc+"   "+(Online?"AC":"DC / unknown")+
                Environment.NewLine+"Windows AC="+AcMode+" DC="+DcMode;
        }
    }
    internal interface IBackend {
        State Read();
        void WriteAc(uint value);
        void Apply();
    }
    internal sealed class WindowsPolicy:IBackend {
        internal static readonly Guid Balanced=new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        static readonly Guid Group=new Guid("e73a048d-bf27-4f12-9731-8b2076e8891f");
        internal static readonly Guid Setting=new Guid("6475d9c7-367e-4832-bce2-4c28b9d7e126");
        const string Lib="powrprof.dll";
        [DllImport(Lib), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PowerGetActiveScheme(IntPtr root,out IntPtr p);
        [DllImport(Lib), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PowerSetActiveScheme(IntPtr root,ref Guid id);
        [DllImport(Lib), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PowerReadACValueIndex(IntPtr root,ref Guid id,ref Guid sub,ref Guid setting,out uint value);
        [DllImport(Lib), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PowerReadDCValueIndex(IntPtr root,ref Guid id,ref Guid sub,ref Guid setting,out uint value);
        [DllImport(Lib), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PowerWriteACValueIndex(IntPtr root,ref Guid id,ref Guid sub,ref Guid setting,uint value);
        [DllImport(Lib), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PowerGetUserConfiguredACPowerMode(out Guid mode);
        [DllImport(Lib), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PowerGetUserConfiguredDCPowerMode(out Guid mode);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
        static void Check(uint rc) {if(rc!=0)throw new Win32Exception((int)rc);}
        static Guid Current() {
            IntPtr p;
            Check(PowerGetActiveScheme(IntPtr.Zero,out p));
            if(p==IntPtr.Zero)throw new InvalidOperationException("无法读取电源计划。");
            try {return (Guid)Marshal.PtrToStructure(p,typeof(Guid));} finally {LocalFree(p);}
        }
        static bool Matches(string query,Func<ManagementBaseObject,bool> valid) {
            using(var search=new ManagementObjectSearcher(query))
            using(var list=search.Get()) {
                foreach(ManagementBaseObject obj in list)using(obj) {if(valid(obj))return true;}
            }
            return false;
        }
        internal static void CheckMachine(bool install) {
            if(!Environment.Is64BitProcess ||
               !Matches("SELECT Name FROM Win32_ComputerSystemProduct",x=>Convert.ToString(x["Name"]).StartsWith("21LE",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("仅适用于 ThinkBook 21LE。");
            if(!Matches("SELECT SMBIOSBIOSVersion FROM Win32_BIOS",x=>Convert.ToString(x["SMBIOSBIOSVersion"])=="NJCN66WW") ||
               (install && !Matches("SELECT DriverProviderName,DriverVersion,IsSigned FROM Win32_PnPSignedDriver WHERE DeviceName='Lenovo Dispatcher'",
                x=>Convert.ToString(x["DriverProviderName"])=="Lenovo" && Convert.ToString(x["DriverVersion"])=="3.2.0.37" && Convert.ToBoolean(x["IsSigned"]))))
                throw new InvalidOperationException("需要 NJCN66WW 和已签名的 Lenovo Dispatcher 3.2.0.37。");
        }
        public State Read() {
            var s=new State {Scheme=Current(),Online=SystemInformation.PowerStatus.PowerLineStatus==PowerLineStatus.Online};
            var id=Balanced;var sub=Group;var setting=Setting;
            Check(PowerReadACValueIndex(IntPtr.Zero,ref id,ref sub,ref setting,out s.Ac));
            Check(PowerReadDCValueIndex(IntPtr.Zero,ref id,ref sub,ref setting,out s.Dc));
            Check(PowerGetUserConfiguredACPowerMode(out s.AcMode));
            Check(PowerGetUserConfiguredDCPowerMode(out s.DcMode));
            return s;
        }
        public void WriteAc(uint value) {
            var id=Balanced;var sub=Group;var setting=Setting;
            Check(PowerWriteACValueIndex(IntPtr.Zero,ref id,ref sub,ref setting,value));
        }
        public void Apply() {
            if(Current()!=Balanced)throw new InvalidOperationException("当前电源计划已变化。");
            var id=Balanced;
            Check(PowerSetActiveScheme(IntPtr.Zero,ref id));

        }
    }

    // A separate process owns this setting until a release, timeout or exit.
    // Restoring the saved index early would let unrelated plan refreshes
    // re-enable the Dispatcher while Fan is still in control.
    internal sealed class Lease {
        readonly IBackend api;
        readonly string marker,tag;
        internal Lease(IBackend backend,string directory,string owner=null) {
            tag=owner;
            api=backend;marker=Path.Combine(directory,"ac-policy-active.txt");
        }
        internal bool Owned {get{return File.Exists(marker) && (tag==null || File.ReadAllText(marker)==tag);}}
        internal bool Take() {
            var s=api.Read();
            if(!s.Online || s.Scheme!=WindowsPolicy.Balanced || s.Ac!=1 || Owned)return false;
            // Record recovery intent before changing the sole setting we manage.
            using(var f=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.Read)) {
                byte[] data=System.Text.Encoding.ASCII.GetBytes(tag??"default");
                f.Write(data,0,data.Length);f.Flush(true);
            }
            try {
                api.WriteAc(0);
                var staged=api.Read();
                if(!staged.Online || staged.Ac!=0 || !staged.SameSettings(s))
                    throw new InvalidOperationException("AC policy precondition changed");
                api.Apply();
                var saved=api.Read();
                if(!saved.Online || saved.Ac!=0 || !saved.SameSettings(s))
                    throw new InvalidOperationException("AC policy verification failed");
                return true;
            } catch {
                Release();throw;
            }
        }
        internal void Release() {
            if(!Owned)return;
            var s=api.Read();
            if(s.Ac!=1)api.WriteAc(1);
            if(s.Scheme==WindowsPolicy.Balanced)api.Apply();
            if(api.Read().Ac!=1)throw new InvalidOperationException("无法还原接电动态调度。");
            File.Delete(marker);
        }
    }

    internal sealed class PowerNotice:IDisposable {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate uint Handler(IntPtr context,uint message,IntPtr data);
        [StructLayout(LayoutKind.Sequential)]
        struct Subscription {internal IntPtr Callback,Context;}
        readonly Handler handler;
        IntPtr registration;
        internal volatile int Value=-1;
        [DllImport("powrprof.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint PowerSettingRegisterNotification(ref Guid id,uint flags,ref Subscription data,out IntPtr handle);
        [DllImport("powrprof.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint PowerSettingUnregisterNotification(IntPtr handle);
        internal PowerNotice() {
            handler=Receive;
            var data=new Subscription {Callback=Marshal.GetFunctionPointerForDelegate(handler)};
            Guid id=WindowsPolicy.Setting;
            uint rc=PowerSettingRegisterNotification(ref id,2,ref data,out registration);
            if(rc!=0)throw new Win32Exception((int)rc);
        }
        uint Receive(IntPtr context,uint message,IntPtr data) {
            try {
                if(message==0x8013 && data!=IntPtr.Zero && Marshal.ReadInt32(data,16)==4 &&
                    WindowsPolicy.Setting.Equals(Marshal.PtrToStructure(data,typeof(Guid))))
                    Value=Marshal.ReadInt32(data,20);
            } catch {}
            return 0;
        }
        public void Dispose() {
            if(registration!=IntPtr.Zero)PowerSettingUnregisterNotification(registration);
            registration=IntPtr.Zero;
            GC.KeepAlive(handler);
        }
    }

    internal sealed class HealthyOwner {
        double last=double.NegativeInfinity;
        internal bool Update(double now,bool pulse,bool armed,bool alive,bool online) {
            if(!armed || !alive || !online || now<last){last=double.NegativeInfinity;return false;}
            if(pulse)last=now;
            return now-last<5;
        }
    }
    internal static class Settings {
        internal const string Driver="3.2.0.37";
        internal static string Home {
            get {
                string app=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if(String.IsNullOrEmpty(app))throw new IOException("无法打开本地配置目录。");
                return Path.Combine(app,"ThinkBookFanCurve","21LE");
            }
        }
        internal static string Flag {get{return Path.Combine(Home,"ac-policy-enabled.txt");}}
        internal static bool OptedIn {get{return File.Exists(Flag) && File.ReadAllText(Flag).Trim()==Driver;}}
        internal static bool Compatible() {
            try {
                string path=Convert.ToString(Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\LenovoProcessManagement","ImagePath",""));
                path=Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim('"')));
                string root=Path.Combine(Environment.SystemDirectory,"DriverStore","FileRepository")+Path.DirectorySeparatorChar;
                return path.StartsWith(root,StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(Path.GetFileName(path),"LNVDispatcherService.exe",StringComparison.OrdinalIgnoreCase) &&
                    FileVersionInfo.GetVersionInfo(path).FileVersion==Driver;
            } catch{return false;}
        }
        internal static void Exclusive(Action action) {
            using(var gate=new Mutex(false,@"Local\FanCurve21LE.PowerSetting")) {
                bool acquired;
                try {acquired=gate.WaitOne(3500);}catch(AbandonedMutexException){acquired=true;}
                if(!acquired)throw new TimeoutException("电源策略正在切换。");
                try{action();}finally{gate.ReleaseMutex();}
            }
        }
        internal static void Install(bool enabled) {
            Exclusive(()=>{
                if(enabled) {
                    if(!Compatible())throw new InvalidOperationException("联想调度组件版本不匹配。");
                    Directory.CreateDirectory(Home);
                    File.WriteAllText(Flag,Driver);
                } else {
                    if(File.Exists(Flag))File.Delete(Flag);
                    new Lease(new WindowsPolicy(),Home).Release();
                }
            });
        }
        internal static void Recover() {
            var lease=new Lease(new WindowsPolicy(),Home);
            if(lease.Owned)Exclusive(()=>lease.Release());
        }
    }
}
