using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace ThinkBookFanCurve {
    // Follow explicit preferences only. The Dispatcher fan table, scene,
    // effective power overlay and power slider are not user mode selections.
    internal sealed class ModeLink {
        [DllImport("powrprof.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint PowerGetUserConfiguredACPowerMode(out Guid value);
        static readonly Guid efficiency=new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
        static readonly Guid performance=new Guid("ded574b5-45a0-4f42-8737-46345c09c238");
        internal static int FromWindows(Guid value) {
            return value==Guid.Empty?0:value==efficiency?1:value==performance?3:-1;
        }
        internal static int WindowsChoice() {
            try {
                Guid value;
                return PowerGetUserConfiguredACPowerMode(out value)==0?FromWindows(value):-1;
            } catch(EntryPointNotFoundException){return -1;}
            catch(DllNotFoundException){return -1;}
        }
        internal static int FromIts(string platform) {
            int id;
            if(String.IsNullOrEmpty(platform))return -1;
            int sep=platform.IndexOf('/');
            if(sep<1 || !int.TryParse(platform.Substring(0,sep),NumberStyles.None,CultureInfo.InvariantCulture,out id))return -1;
            return Valid(id)?id:-1;
        }
        static bool Valid(int v){return v==0 || v==1 || v==3 || v==4;}
        static FanMode Profile(int v) {
            return v==1?FanMode.Quiet:v==3?FanMode.Performance:v==4?FanMode.Geek:FanMode.Balance;
        }
        static int DateKey(DateTimeOffset time) {
            var local=time.ToOffset(TimeSpan.FromHours(8));
            return local.Year*10000+local.Month*100+local.Day;
        }
        readonly string statePath;
        int recorded,requested=-1,its=-1,win=-1;
        FanMode current=FanMode.Balance;
        string lastSaved;
        internal string Reason {get;private set;}
        internal ModeLink(string path) {
            statePath=path;
            if(path==null || !File.Exists(path))return;
            try {
                var line=File.ReadAllText(path);
                var a=Array.ConvertAll(line.Split(','),v=>Int32.Parse(v,CultureInfo.InvariantCulture));
                if(a.Length!=5 || a[0]<1 || a[1]<0 || a[1]>(int)FanMode.Linked ||
                   a[2]<0 || a[2]>=(int)FanMode.Linked || (a[2]!=a[1] && a[2]!=(int)FanMode.Balance &&
                   (a[1]!=(int)FanMode.Linked || !Schedule.Padded((FanMode)a[2]))) ||
                   (a[3]!=-1 && !Valid(a[3])) || (a[4]!=-1 && (!Valid(a[4]) || a[4]==4)))return;
                recorded=a[0];requested=a[1];current=(FanMode)a[2];its=a[3];win=a[4];lastSaved=line;
            } catch {Files.Log("MODE_STATE ignored invalid local preference");}
        }
        void Save() {
            if(statePath==null)return;
            string data=String.Join(",",new[]{recorded,requested,(int)current,its,win});
            if(data==lastSaved)return;
            string tmp=statePath+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                File.WriteAllText(tmp,data);
                if(File.Exists(statePath))File.Replace(tmp,statePath,null);else File.Move(tmp,statePath);
                lastSaved=data;
            } catch {
                if(File.Exists(tmp))try{File.Delete(tmp);}catch{}
                Files.Log("MODE_STATE could not save local preference");
                lastSaved=data;
            }
        }
        internal bool DayChanged(DateTimeOffset now){return recorded!=0 && DateKey(now)>recorded;}
        internal FanMode Initial(DateTimeOffset now,FanPlan plan) {
            return plan.Version==2 && requested==(int)plan.DayMode && DateKey(now)==recorded?
                current:Schedule.Pick(now,plan);
        }
        internal FanMode Choose(DateTimeOffset now,FanPlan plan,Snapshot snapshot,bool user) {
            if(plan.Version==1)return Schedule.Pick(now,plan);
            int day=DateKey(now);
            int newIts=snapshot==null?-1:FromIts(snapshot.PlatformMode);
            int newWin=snapshot==null?-1:snapshot.WindowsChoice;
            if(!Valid(newWin) || newWin==4)newWin=-1;
            bool init=requested<0 || day<recorded;
            bool midnight=DayChanged(now) || (init && Schedule.AtNight(now));
            bool configChanged=requested!=(int)plan.DayMode;
            bool changeIts=newIts!=-1 && its!=-1 && its!=newIts;
            bool changeWin=newWin!=-1 && win!=-1 && win!=newWin;
            bool firstInput=its==-1 && win==-1;
            if(newIts!=-1)its=newIts;
            if(newWin!=-1)win=newWin;
            if(!user && midnight) {
                current=FanMode.Balance;Reason="midnight";
            } else if(user || init || configChanged) {
                current=plan.DayMode==FanMode.Linked?
                    Profile(its==4?4:win>0?win:its>=0?its:win):plan.DayMode;
                Reason=user?"selection":"start";
            } else if(plan.DayMode==FanMode.Linked) {
                if(changeWin) {
                    current=Profile(newWin==3 && newIts==4?4:newWin);Reason="windows";
                } else if(changeIts) {
                    current=Profile(newIts);Reason="lenovo";
                } else if(firstInput && !Schedule.AtNight(now)) {
                    current=Profile(its==4?4:win>0?win:its>=0?its:win);Reason="available";
                }
            }
            recorded=day;requested=(int)plan.DayMode;Save();
            return current;
        }
    }
}
