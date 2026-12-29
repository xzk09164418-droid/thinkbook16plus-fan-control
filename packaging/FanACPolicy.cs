using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

[assembly:System.Reflection.AssemblyTitle("Fan AC Policy")]
[assembly:System.Reflection.AssemblyProduct("ThinkBookFanCurve AC Policy")]
[assembly:System.Reflection.AssemblyVersion("0.5.1.0")]
[assembly:System.Reflection.AssemblyFileVersion("0.5.1.0")]

namespace FanACPolicy {
    // This installer only grants the local Fan watchdog permission to manage
    // the AC Dispatcher setting. It never disables the Dispatcher by itself.
    internal static class Program {
        const string title="Fan AC Policy · 21LE";
        sealed class Fake:IBackend {
            internal State S=new State{Scheme=WindowsPolicy.Balanced,Ac=1,Dc=1,Online=true};
            internal int Writes,Applies;
            internal uint Effective=1;
            internal bool Fail;
            public State Read(){return S;}
            public void WriteAc(uint v){Writes++;S.Ac=v;}
            public void Apply(){Applies++;Effective=S.Ac;if(Fail){Fail=false;throw new Exception("test");}}
        }
        static int Test() {
            string path=Path.Combine(Path.GetTempPath(),"FanPolicy-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            try {
                var p=new Fake();var lease=new Lease(p,path);
                if(!lease.Take() || lease.Take() || p.Writes!=1 || p.Effective!=0 ||
                   p.S.Ac!=0 || p.S.Dc!=1 || !lease.Owned)return 3;
                new Lease(p,path).Release();
                if(lease.Owned || p.Effective!=1 || p.S.Ac!=1 || p.S.Dc!=1)return 4;
                p.Fail=true;
                try{lease.Take();return 5;}catch(Exception){}
                if(lease.Owned || p.Effective!=1 || p.S.Ac!=1 || p.S.Dc!=1 || p.Writes!=4)return 6;
                p.S.Online=false;if(lease.Take())return 7;
                p.S.Online=true;p.S.Ac=0;if(lease.Take())return 8;
                p.S.Ac=1;p.S.Scheme=Guid.NewGuid();if(lease.Take())return 9;
                if(p.Writes!=4)return 10;
                Console.WriteLine("PASS: AC lease, recovery, rollback, battery, ownership and scheme checks.");
                return 0;
            } finally {
                if(Directory.GetFileSystemEntries(path).Length==0)Directory.Delete(path);
            }
        }
        static string Status() {
            var p=new WindowsPolicy();
            var s=p.Read();
            string result="已安装 / Installed = "+Settings.OptedIn+
                "\nFan 接管电源策略 / Held = "+new Lease(p,Settings.Home).Owned+
                "\n保存设置 / Saved "+s;
            using(var listener=new PowerNotice()) {
                SpinWait.SpinUntil(()=>listener.Value>=0,1200);
                return result+"\n当前调度开关 / Live = "+listener.Value;
            }
        }
        [STAThread] static int Main(string[] args) {
            bool gui=args.Length==0;
            try {
                if(args.Length==3 && args[0]=="--watchdog") {
                    const string prefix=@"Local\FanCurve21LE.";
                    Guid key;
                    if(!args[2].StartsWith(prefix,StringComparison.Ordinal) ||
                        !Guid.TryParseExact(args[2].Substring(prefix.Length),"N",out key))return 11;
                    ThinkBookFanCurve.Files.UseUserStorage();
                    return ThinkBookFanCurve.Guard.Watch(Int32.Parse(args[1]),args[2],true);
                }
                if(args.Length==1 && args[0]=="--self-test")return Test();
                if(!gui && (args.Length!=1 || (args[0]!="--status" && args[0]!="--install" && args[0]!="--restore"))) {
                    Console.Error.WriteLine("FanACPolicy.exe [--status | --install | --restore | --self-test]");
                    return 2;
                }
                if(!gui && args[0]=="--status"){Console.WriteLine(Status());return 0;}
                bool install=gui?!Settings.OptedIn:args[0]=="--install";
                if(gui && MessageBox.Show((install?"安装":"移除")+" Fan 接电策略？\n\n"+
                    "启用后，仅在接电、平衡电源计划且 Fan 健康接管时，暂停联想 Dispatcher 的动态调度。"+
                    "这会影响自动功耗和风扇切换。退出、使用电池或持续失去有效反馈时恢复原厂调度。"+
                    "不修改驱动文件或 Windows 电源模式。再次运行可以还原。\n\n"+
                    "请配合同版 FanCurve 使用。独立硬件看护无需授权修改电源设置。",title,MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return 0;
                if(install)WindowsPolicy.CheckMachine(true);
                Settings.Install(install);
                if(Settings.OptedIn!=install)throw new IOException("本地设置未保存。");
                string msg=install?"已安装。仅在 Fan 正常接管时生效。":"已移除。由联想管理动态电源调度。";
                if(gui)MessageBox.Show(msg,title);else Console.WriteLine(msg);
                return 0;
            }catch(Exception e){
                if(gui)MessageBox.Show(e.Message,title,MessageBoxButtons.OK,MessageBoxIcon.Warning);
                else Console.Error.WriteLine(e.Message);
                return 1;
            }
        }
    }
}
