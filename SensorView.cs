using System;
using System.Drawing;
using System.Windows.Forms;

namespace ThinkBookFanCurve {
    public sealed partial class MainForm {
        readonly Label boardText=new Label {AutoSize=true,Margin=new Padding(0,4,0,6),
            ForeColor=Color.FromArgb(0,99,94),Text="正在等待原厂温度读数…"};
        readonly CheckBox boardToggle=new CheckBox {Text="原厂板温下限",AutoSize=true,Margin=new Padding(18,8,0,0)};
        readonly Button boardButton=new Button();
        readonly System.Windows.Forms.Timer boardTimer=new System.Windows.Forms.Timer {Interval=1000};
        readonly ToolTip boardTip=new ToolTip();
        BoardMonitor boardMonitor;
        TemperatureWindow details;
        double startBoardAfter;
        double nextBoardLog;
        bool lastRaised;

        void AddSensorControls(TableLayoutPanel root,FlowLayoutPanel title) {
            StyleButton(boardButton,"全部温度",106);
            boardButton.Margin=new Padding(20,0,0,0);
            title.Controls.Add(boardToggle);title.Controls.Add(boardButton);
            root.Controls.Add(boardText,0,1);
            boardTip.SetToolTip(boardToggle,"按独显、GPU 供电、5V 和 CPU 供电各自的升降档位提高最低目标，仍按原有限速调节。恢复自动后可更改。");
            boardTip.SetToolTip(boardButton,"查看各路温度、传感器名称与距上次更新的时间。");
            boardTip.SetToolTip(boardText,"EC 独显来自联想 WMI，其余来自 Intel DTT。过期、异常或占位值显示为 —。");
            boardButton.Click+=(s,e)=>ShowTemperatures();
            boardTimer.Tick+=(s,e)=>DisplayBoard(ReadBoard(),false);
        }
        void ShowTemperatures() {
            if(details==null || details.IsDisposed) {
                details=new TemperatureWindow {Icon=Icon};
                DisplayBoard(ReadBoard(),false);
                details.Show(this);
            } else {
                details.WindowState=FormWindowState.Normal;details.Activate();
            }
        }
        void StartBoard() {
            double when=sensorClock.Elapsed.TotalSeconds;
            if(boardMonitor!=null || when<startBoardAfter || suspended || battery.Paused || closing)return;
            try {
                boardMonitor=new BoardMonitor();
                nextBoardLog=when+2;
                boardTimer.Start();
            } catch {
                boardMonitor=null;startBoardAfter=when+30;
                boardText.Text="补充温度暂不可用 · CPU / GPU 主曲线不受影响";
            }
        }
        BoardFrame ReadBoard() {
            try {return boardMonitor==null?null:boardMonitor.Read();}
            catch {return null;}
        }
        void StopBoard(bool exiting) {
            boardTimer.Stop();
            var old=boardMonitor;boardMonitor=null;lastRaised=false;
            if(old!=null) {
                old.Dispose();
                if(exiting)old.Join(1800);
            }
            if(exiting) {
                boardTimer.Dispose();boardTip.Dispose();
                if(details!=null && !details.IsDisposed)details.Dispose();
            } else DisplayBoard(null,false);
        }
        void DisplayBoard(BoardFrame data,bool recorded) {
            if(closing)return;
            bool running=controller!=null && controller.Active && !controller.FirmwareCooling && !controller.IsSampling;
            bool enabled=running && controller.Config!=null && controller.Config.BoardEnabled;
            bool raised=enabled && controller.Board.Raised && data!=null;
            string mode=!running?"当前仅监测":!enabled?"已关闭原厂板温下限":
                raised?"已提高目标 · "+controller.Board.Describe():
                controller.Board.First>0?"已启用下限 · "+controller.Board.Describe():"已启用下限 · 暂无额外转速请求";
            string text=data==null?"补充温度采样已暂停":data.Summary();
            if(raised)text+="    ·    下限 "+controller.Board.First+"/"+controller.Board.Second+" RPM";
            if(boardText.Text!=text)boardText.Text=text;
            if(details!=null && !details.IsDisposed)details.Display(data,enabled,mode);
            if(recorded && data!=null && (sensorClock.Elapsed.TotalSeconds>=nextBoardLog || raised!=lastRaised)) {
                Files.Log("BOARD "+data.Diagnostics()+" Floor="+(enabled?controller.Board.First:0)+"/"+
                    (enabled?controller.Board.Second:0)+" Raised="+raised+" Valid="+data.ValidCount);
                nextBoardLog=sensorClock.Elapsed.TotalSeconds+30;lastRaised=raised;
            }
        }
    }
}
