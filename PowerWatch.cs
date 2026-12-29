using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using FanACPolicy;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace ThinkBookFanCurve {
    // The existing hardware watchdog has two builds. An optional, separately
    // installed companion can also hold the OEM policy. The normal in-image
    // watchdog is always available and does not modify power settings.
    internal static class PolicyPair {
        internal static bool Matches(Stream candidate) {
            using(var digest=Assembly.GetExecutingAssembly().GetManifestResourceStream("FanCurve.PolicyDigest")) {
                if(digest==null)return false;
                using(var text=new StreamReader(digest))
                using(var sha=SHA256.Create()) {
                    string actual=BitConverter.ToString(sha.ComputeHash(candidate)).Replace("-","");
                    return String.Equals(actual,text.ReadToEnd().Trim(),StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        internal static FileStream OpenInstalled() {
            FileStream file=null;
            try {
                // Hardware safety is independent of permission to manage AC power.
                // A matching separate EXE survives termination by FanCurve image name.
                // PowerWatch still checks both opt-in and driver compatibility.
                var folder=new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                if(folder.Parent==null)return null;
                var info=new FileInfo(Path.Combine(folder.Parent.FullName,"FanACPolicy","FanACPolicy.exe"));
                if(!info.Exists || info.Length>1024*1024 || (info.Attributes&FileAttributes.ReparsePoint)!=0 ||
                    (info.Directory.Attributes&FileAttributes.ReparsePoint)!=0 || File.Exists(info.FullName+".config"))
                    return null;
                file=info.Open(FileMode.Open,FileAccess.Read,FileShare.Read);
                if(Matches(file))return file;
            } catch(Exception ex){Files.Log("AC_POLICY package unavailable "+ex.GetType().Name);}
            if(file!=null)file.Dispose();
            return null;
        }
    }

    // Runs in the independent hardware watchdog, using the original parent
    // process handle and a separate pulse sent ONLY by successful full ticks.
    // Power API latency must never block the watchdog's EC recovery loop.
    internal sealed class PowerWatch:IDisposable {
        readonly ManualResetEvent quit=new ManualResetEvent(false);
        readonly Guard guard;
        readonly Process parent;
        readonly Thread worker;
        internal PowerWatch(Guard g,Process owner) {
            guard=g;parent=owner;
            worker=new Thread(Run){IsBackground=true,Name="AC policy owner"};
            worker.Start();
        }
        static void Release(Lease lease) {
            if(!lease.Owned)return;
            Settings.Exclusive(()=>lease.Release());
            Files.Log("AC_POLICY restored OEM control");
        }
        internal static bool AwaitBoard(string platform) {
            // In intelligent mode, table 2 can hide the CPU VR temperature.
            // Leave the Dispatcher free to exit that state before pausing it.
            return ModeLink.FromIts(platform)==0 && PlatformState.FanTable(platform)==2;
        }
        void Run() {
            Lease lease=null;
            PowerNotice live=null;
            var clock=Stopwatch.StartNew();
            var health=new HealthyOwner();
            double retry=0,heldSince=0;
            try {
                lease=new Lease(new WindowsPolicy(),Settings.Home,guard.EventBase.Substring(guard.EventBase.LastIndexOf('.')+1));
                WaitHandle[] handles={quit,guard.Stop,guard.PolicyBeat};
                while(true) {
                    int signal=WaitHandle.WaitAny(handles,500);
                    if(signal<2 || parent.HasExited)break;
                    double now=clock.Elapsed.TotalSeconds;
                    // During a rescue only verified, independent tach pairs
                    // renew an existing lease. A fault cannot acquire a new one.
                    bool control=guard.Armed.WaitOne(0) && !guard.Stop.WaitOne(0);
                    bool healthy=health.Update(now,signal==2,control,true,
                        control && SystemInformation.PowerStatus.PowerLineStatus==PowerLineStatus.Online);
                    try {
                        if(!healthy || !Settings.OptedIn) {
                            Release(lease);
                            if(live!=null){live.Dispose();live=null;}
                            continue;
                        }
                        if(lease.Owned) {
                            if(live!=null && live.Value!=0 && now-heldSince>2) {
                                Release(lease);retry=now+10;
                                Files.Log("AC_POLICY Windows reloaded its plan");
                            }
                            continue;
                        }
                        if(now<retry || signal!=2 || guard.Fault.WaitOne(0))continue;
                        if(AwaitBoard(PlatformState.Read()))continue;
                        retry=now+30;
                        if(!Settings.Compatible())continue;
                        if(live==null)live=new PowerNotice();
                        if(!SpinWait.SpinUntil(()=>live.Value>=0,1000) || live.Value!=1)continue;
                        Settings.Exclusive(()=>{
                            if(parent.HasExited || guard.Stop.WaitOne(0) || quit.WaitOne(0) ||
                               AwaitBoard(PlatformState.Read()) ||
                               !guard.Armed.WaitOne(0) || guard.Fault.WaitOne(0) ||
                               clock.Elapsed.TotalSeconds-now>=4 || !Settings.OptedIn)return;
                            if(!lease.Take())return;
                            heldSince=clock.Elapsed.TotalSeconds;
                            if(!SpinWait.SpinUntil(()=>live.Value==0,1300)) {
                                lease.Release();
                                throw new InvalidOperationException("No live power notification");
                            }
                            retry=0;
                            Files.Log("AC_POLICY suspended Dispatcher for active control");
                        });
                    } catch(Exception e) {
                        retry=now+30;
                        Files.Log("AC_POLICY unavailable "+e.GetType().Name);
                        Release(lease);
                    }
                }
            } catch(Exception e) {Files.Log("AC_POLICY fallback "+e.GetType().Name);}
            finally {
                if(lease!=null)for(int i=0;i<3;i++) {
                    try{Release(lease);break;}
                    catch(Exception e){Files.Log("AC_POLICY restore retry "+e.GetType().Name);Thread.Sleep(200);}
                }
                if(live!=null)live.Dispose();
            }
        }
        public void Dispose() {
            quit.Set();
            if(worker.Join(4500))quit.Dispose();
        }
        internal static void Recover() {
            try{Settings.Recover();}
            catch(Exception ex){Files.Log("AC_POLICY recovery pending "+ex.GetType().Name);}
        }
    }
}
