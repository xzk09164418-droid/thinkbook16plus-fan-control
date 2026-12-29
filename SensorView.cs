using System;
using System.Drawing;
using System.Windows.Forms;

namespace ThinkBookFanCurve {
    public sealed partial class MainForm {
        readonly Label boardText=new Label {AutoSize=true,Margin=new Padding(0,4,0,6),
            ForeColor=Color.FromArgb(0,99,94),Text="正在等待原厂温度读数…"};
        readonly Button boardButton=new Button();
        readonly System.Windows.Forms.Timer boardTimer=new System.Windows.Forms.Timer {Interval=1000};
        readonly ToolTip boardTip=new ToolTip();
        BoardMonitor boardMonitor;
        TemperatureWindow details;
        double startBoardAfter;
        double nextBoardLog;
        void AddSensorControls(TableLayoutPanel root,FlowLayoutPanel title) {
            StyleButton(boardButton,"全部温度",98);
            boardButton.Margin=new Padding(12,0,0,0);
            title.Controls.Add(boardButton);
            root.Controls.Add(boardText,0,1);
            boardTip.SetToolTip(boardButton,"查看各路温度、传感器名称与距上次更新的时间。");
            boardTip.SetToolTip(boardText,"EC 独显来自联想 WMI，其余优先读 Intel IPF，备用为 DTT 事件。过期、异常或占位值显示为 —。");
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
                boardText.Text="补充温度暂不可用 · 将使用其余有效通道";
            }
        }
        BoardFrame ReadBoard() {
            try {return boardMonitor==null?null:boardMonitor.Read();}
            catch {return null;}
        }
        void StopBoard(bool exiting) {
            boardTimer.Stop();
            var old=boardMonitor;boardMonitor=null;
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
            bool running=controller!=null && controller.Active;
            var selected=running?controller.Selected:null;
            string mode=running && controller.Emergency?"紧急满速 · 4500 / 4800 RPM":selected==null?"当前仅监测":Schedule.Label(selected.Mode)+" · "+selected.Describe();
            string text=data==null?"补充温度采样已暂停":data.Summary();
            boardText.ForeColor=data!=null && !data.HasControlInputs?Color.FromArgb(147,79,0):Color.FromArgb(0,99,94);
            if(boardText.Text!=text)boardText.Text=text;
            if(details!=null && !details.IsDisposed)details.Display(data,running,mode);
            if(recorded && data!=null && sensorClock.Elapsed.TotalSeconds>=nextBoardLog) {
                Files.Log("BOARD "+data.Diagnostics()+" Valid="+data.ValidCount+" IPF="+data.PublicCount+
                    (selected==null?"":" mode="+selected.Mode+" slots="+selected.Bank.Slots(0)+
                      " request="+selected.Bank.Fans[0].Target+"/"+selected.Bank.Fans[1].Target+
                      " goal="+selected.Target[0]+"/"+selected.Target[1]));
                nextBoardLog=sensorClock.Elapsed.TotalSeconds+30;
            }
        }
    }
}
