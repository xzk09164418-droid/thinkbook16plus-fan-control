using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;

namespace ThinkBookFanCurve {
    public sealed partial class MainForm {
        readonly ComboBox dayChoice=ListBoxFor(146),preview=ListBoxFor(138),group=ListBoxFor(154),gpuLane=ListBoxFor(108);
        static readonly FanMode[] Choices={FanMode.Linked,FanMode.Quiet,FanMode.Balance,
            FanMode.Performance,FanMode.Geek,FanMode.Custom,FanMode.Factory};
        readonly Label editNotice=new Label(),planLabel=new Label();
        readonly Button special=new Button();
        readonly FanStep[][][] presets={FanPlan.Reference(),null,FanPlan.Reference(),
            StockProfiles.For(FanMode.Quiet),StockProfiles.For(FanMode.Performance),StockProfiles.For(FanMode.Geek)};
        FanPlan savedPlan,draft;
        int groupIndex,viewIndex,laneIndex;
        int highlighted=-1,secondHighlight=-1;
        bool binding,dirty,explicitStart;
        FanMode? lastMode;
        static ComboBox ListBoxFor(int width) {
            return new ComboBox{Width=width,DropDownStyle=ComboBoxStyle.DropDownList,Margin=new Padding(0,5,10,4)};
        }
        static Label Caption(string text) {
            return new Label{AutoSize=true,Text=text,Margin=new Padding(0,8,6,0),ForeColor=Color.FromArgb(46,70,87)};
        }
        static FlowLayoutPanel Horizontal() {
            return new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Fill,WrapContents=true,Margin=new Padding(0)};
        }
        void BuildEditor() {
            Font=new Font("Microsoft YaHei UI",10);
            Text="Fan Curve · ThinkBook 16+ 2024";ClientSize=new Size(1030,730);
            StartPosition=FormStartPosition.CenterScreen;MinimumSize=new Size(780,560);
            BackColor=Color.FromArgb(245,248,250);DoubleBuffered=true;
            var viewport=new Panel {Dock=DockStyle.Fill,AutoScroll=true};
            var root=new TableLayoutPanel {Dock=DockStyle.Top,ColumnCount=1,RowCount=11,Padding=new Padding(17),MinimumSize=new Size(0,682)};
            for(int i=0;i<11;i++)root.RowStyles.Add(new RowStyle(i==5?SizeType.Percent:SizeType.AutoSize,i==5?100:0));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));viewport.Controls.Add(root);
            viewport.ClientSizeChanged+=(s,e)=>root.Height=Math.Max(root.MinimumSize.Height,viewport.ClientSize.Height);
            Controls.Add(viewport);
            var title=Horizontal();
            title.Controls.Add(new Label{Text="风扇调速",AutoSize=true,Font=new Font(Font.FontFamily,16,FontStyle.Bold),
                ForeColor=Color.FromArgb(24,45,64),Margin=new Padding(0,0,22,4)});
            title.Controls.Add(Caption("接电策略"));
            dayChoice.Items.AddRange(Choices.Select(m=>(object)Schedule.Label(m)).ToArray());
            title.Controls.Add(dayChoice);
            title.Controls.Add(Caption("Fn+Q / Windows · 零点回平衡一次 · 电池交回原厂"));
            AddSensorControls(root,title);root.Controls.Add(title,0,0);
            readings.AutoSize=true;readings.Font=new Font(Font.FontFamily,11,FontStyle.Bold);
            readings.Margin=new Padding(0,0,0,5);root.Controls.Add(readings,0,2);
            targetText.AutoSize=true;targetText.Margin=new Padding(0,0,0,7);root.Controls.Add(targetText,0,3);
            var toolbar=Horizontal();toolbar.MinimumSize=new Size(0,38);
            preview.Items.AddRange(Schedule.Labels.Take((int)FanMode.Linked).Cast<object>().ToArray());
            group.Items.AddRange(FanPlan.Labels);
            gpuLane.Items.AddRange(new object[]{"EC 独显","GPU 供电"});
            toolbar.Controls.Add(Caption("查看曲线"));toolbar.Controls.Add(preview);
            toolbar.Controls.Add(Caption("感温区"));toolbar.Controls.Add(group);toolbar.Controls.Add(gpuLane);
            planLabel.AutoSize=true;planLabel.Margin=new Padding(4,8,0,0);
            planLabel.ForeColor=Color.FromArgb(0,101,95);
            toolbar.Controls.Add(planLabel);toolbar.Margin=new Padding(0,2,0,5);root.Controls.Add(toolbar,0,4);
            var middle=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=new Padding(0)};
            middle.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,53));
            middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,47));
            root.Controls.Add(middle,0,5);
            chart.Dock=DockStyle.Fill;chart.BackColor=Color.White;chart.Margin=new Padding(0,0,12,0);
            var a=new ChartArea("curve");
            a.AxisX.Title="判档温度 (°C)";a.AxisY.Title="转速请求 (RPM)";
            a.AxisY.Minimum=0;a.AxisY.Maximum=5000;a.AxisY.Interval=1000;
            a.AxisX.MajorGrid.LineColor=a.AxisY.MajorGrid.LineColor=Color.FromArgb(226,234,239);
            a.AxisX.LabelStyle.ForeColor=a.AxisY.LabelStyle.ForeColor=Color.FromArgb(54,73,87);
            a.AxisX.LineColor=a.AxisY.LineColor=Color.FromArgb(147,168,179);
            a.AxisX.IsMarginVisible=false;chart.ChartAreas.Add(a);
            chart.Legends.Add(new Legend {Docking=Docking.Top,Alignment=StringAlignment.Center,IsTextAutoFit=true});
            for(int i=0;i<4;i++) {
                var line=new Series("扇 "+(i%2+1)+(i<2?" 升温":" 降温")){ChartType=SeriesChartType.Line,
                    BorderWidth=i<2?3:2,BorderDashStyle=i<2?ChartDashStyle.Solid:ChartDashStyle.Dash,
                    Color=i%2==0?Color.FromArgb(0,123,117):Color.FromArgb(128,83,205)};
                line.ToolTip="#VALX °C   #VALY RPM";chart.Series.Add(line);
            }
            middle.Controls.Add(chart,0,0);
            grid.Dock=DockStyle.Fill;grid.Margin=new Padding(0);
            grid.AllowUserToAddRows=false;grid.AllowUserToDeleteRows=false;grid.AllowUserToResizeRows=false;
            grid.RowHeadersVisible=false;grid.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
            grid.EnableHeadersVisualStyles=false;grid.BorderStyle=BorderStyle.None;grid.BackgroundColor=Color.White;
            grid.ColumnHeadersDefaultCellStyle.BackColor=Color.FromArgb(218,232,237);
            grid.ColumnHeadersDefaultCellStyle.ForeColor=Color.FromArgb(30,52,65);
            grid.GridColor=Color.FromArgb(219,230,235);
            grid.DefaultCellStyle.SelectionBackColor=Color.FromArgb(205,236,233);
            grid.DefaultCellStyle.SelectionForeColor=Color.FromArgb(17,66,71);
            grid.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.AllCells;
            grid.DefaultCellStyle.Padding=new Padding(2);grid.ColumnHeadersDefaultCellStyle.Padding=new Padding(2,5,1,5);
            string[] labels={"档","升至 °C","降至 °C","扇 1 RPM","扇 2 RPM"};
            int[] weights={10,21,21,24,24};
            for(int i=0;i<labels.Length;i++){
                grid.Columns.Add("c"+i,labels[i]);grid.Columns[i].FillWeight=weights[i];
                grid.Columns[i].SortMode=DataGridViewColumnSortMode.NotSortable;
            }
            grid.Columns[0].ReadOnly=true;
            middle.Controls.Add(grid,1,0);
            var editor=Horizontal();editor.Margin=new Padding(0,7,0,2);
            editor.Controls.Add(Caption("核心组偏移 °C"));
            offset.Width=56;offset.Minimum=0;offset.Maximum=15;offset.Margin=new Padding(0,5,12,0);
            editor.Controls.Add(offset);
            StyleButton(special,"强制档与过渡",122);editor.Controls.Add(special);
            StyleButton(save,"保存并应用",116);editor.Controls.Add(save);
            StyleButton(start,"开始接管",102);StyleButton(stop,"恢复自动",102);
            editor.Controls.Add(start);editor.Controls.Add(stop);root.Controls.Add(editor,0,6);
            notes.ForeColor=Color.FromArgb(57,78,94);notes.Margin=new Padding(0,4,0,7);root.Controls.Add(notes,0,7);
            var login=Horizontal();StyleButton(registerStartup,"注册/更新登录启动",169);StyleButton(removeStartup,"删除登录启动",138);
            login.Controls.Add(registerStartup);login.Controls.Add(removeStartup);
            startupStatus.AutoSize=true;startupStatus.Margin=new Padding(3,8,0,0);login.Controls.Add(startupStatus);
            root.Controls.Add(login,0,8);
            editNotice.AutoSize=true;editNotice.ForeColor=Color.FromArgb(0,105,98);
            editNotice.Margin=new Padding(0,4,0,2);root.Controls.Add(editNotice,0,9);
            status.AutoSize=true;status.Dock=DockStyle.Fill;status.MinimumSize=new Size(0,28);status.Margin=new Padding(0,3,0,0);
            root.Controls.Add(status,0,10);
            boardTip.SetToolTip(dayChoice,"自动联动跟随 Fn+Q、联想电源档和 Windows 接电偏好。也可选择固定策略。保存并应用后生效。");
            boardTip.SetToolTip(preview,"仅切换预览。四种联动策略的低温下限均为双扇 2200 RPM。");
            boardTip.SetToolTip(offset,"仅调整自定义 CPU、EC 独显及 GPU 供电判档温度，不改变强制触发温度。");
            boardTip.SetToolTip(gpuLane,"两路独立判档，可分别设置升降温度，双扇转速列共用。");
            dayChoice.SelectedIndexChanged+=(s,e)=>{
                if(binding)return;
                if(dayChoice.SelectedIndex<0)return;
                var m=Choices[dayChoice.SelectedIndex];
                draft.Version=2;draft.Day=Schedule.Keys[(int)m];
                MarkEdited();
                preview.SelectedIndex=(int)(m==FanMode.Linked?(lastMode??FanMode.Balance):m);
            };
            preview.SelectedIndexChanged+=(s,e)=>ChangeView();
            group.SelectedIndexChanged+=(s,e)=>ChangeView();
            gpuLane.SelectedIndexChanged+=(s,e)=>ChangeView();
            offset.ValueChanged+=(s,e)=>{if(!binding){draft.Offset=(int)offset.Value;MarkEdited();Plot();}};
            grid.CellEndEdit+=(s,e)=>{
                if(binding || viewIndex!=1)return;
                MarkEdited();
                try {CaptureRows();Plot();}catch(Exception ex){EditMessage(ex.Message,true);}
            };
            special.Click+=(s,e)=>{
                try {
                    CaptureRows();
                    using(var form=new ForceEditor(draft.Override){Icon=Icon}) {
                        if(form.ShowDialog(this)!=DialogResult.OK)return;
                        draft.Override=form.Result;MarkEdited();RefreshNotes();
                    }
                }catch(Exception ex){EditMessage(ex.Message,true);}
            };
            save.Click+=(s,e)=>CommitDraft();
            start.Click+=(s,e)=>{
                if(!CheckPower() || !CommitDraft())return;
                gpuRecovery.Cancel();pendingAuto=true;explicitStart=true;powerGeneration++;
                startupDeadline=DateTime.UtcNow.AddMinutes(2);UpdateControls();Poll();
            };
            stop.Click+=(s,e)=>RunAction(()=>{
                pendingAuto=false;resumeAfterSleep=false;explicitStart=false;gpuRecovery.Cancel();battery.CancelResume();
                if(controller!=null && (!battery.Paused || !battery.Released))controller.Restore();
                UpdateControls();targetText.Text="当前 · 固件自动调速";
                status.Text=battery.Paused?"电池供电，已取消接电后接管。":controller==null?"已取消接管。":controller.Note;
            });
            registerStartup.Click+=(s,e)=>{
                if(!CommitDraft())return;
                StartupAction(()=>{LoginStartup.Register(LoginStartup.TaskName,Application.ExecutablePath,true,"--autostart");
                    EditMessage("接电策略已保存，登录后按电源状态接管。",false);});
            };
            removeStartup.Click+=(s,e)=>StartupAction(()=>{
                LoginStartup.Remove(LoginStartup.TaskName);EditMessage("已移除登录启动，当前运行状态不变。",false);
            });
        }
        void LoadConfig() {
            try {
                savedPlan=FanPlan.Load(Files.Plan,Files.Config);savedConfigValid=true;
            } catch(Exception e) {
                savedConfigValid=false;savedPlan=FanPlan.New();
                EditMessage("读取配置失败，自动接管已取消。"+e.Message,true);
            }
            savedPlan.Version=2;
            draft=savedPlan.Copy();binding=true;
            dayChoice.SelectedIndex=Array.IndexOf(Choices,draft.DayMode);
            group.SelectedIndex=gpuLane.SelectedIndex=0;
            viewIndex=(int)Schedule.Pick(DateTimeOffset.UtcNow,draft);
            preview.SelectedIndex=viewIndex;
            groupIndex=laneIndex=0;offset.Value=draft.Offset;binding=false;
            BindRows();UpdateControls();
            if(savedConfigValid)EditMessage("自动联动跟随 Fn+Q 和 Windows 接电模式。预览不改变调速，恢复自动后由原厂接管。",false);
        }
        void MarkEdited() {
            dirty=true;ShowSlot(null);EditMessage("有未保存的更改。点击「保存并应用」后生效。",false);
        }
        void EditMessage(string text,bool error) {
            editNotice.ForeColor=error?Color.FromArgb(151,59,22):Color.FromArgb(0,94,89);
            editNotice.Text=text;
        }
        bool CommitDraft() {
            try {
                grid.EndEdit();CaptureRows();draft.Validate();
                draft.Version=2;draft.Day=Schedule.Keys[(int)Choices[dayChoice.SelectedIndex]];
                draft.Save(Files.Plan);
                savedPlan=draft.Copy();savedConfigValid=true;dirty=false;
                if(controller!=null && controller.Active)controller.Configure(savedPlan);
                EditMessage("已保存 · 接电 "+Schedule.Label(savedPlan.DayMode)+" · 北京时间零点回平衡一次"+
                    (controller!=null && controller.Active?"，下一次有效采样应用。":"。"),false);
                RefreshNotes();return true;
            } catch(Exception e) {
                EditMessage("未应用，原有控制保持不变。"+e.Message,true);return false;
            }
        }
        void ChangeView() {
            if(binding || draft==null)return;
            try {
                grid.EndEdit();CaptureRows();
                groupIndex=group.SelectedIndex;viewIndex=preview.SelectedIndex;laneIndex=gpuLane.SelectedIndex;
                BindRows();
            } catch(Exception e) {
                binding=true;group.SelectedIndex=groupIndex;preview.SelectedIndex=viewIndex;gpuLane.SelectedIndex=laneIndex;
                binding=false;EditMessage(e.Message,true);
            }
        }
        bool Vr {get{return groupIndex==1 && laneIndex==1;}}
        FanStep[] ShownRows {get{return viewIndex==1?draft.Groups[groupIndex]:presets[viewIndex][groupIndex];}}
        void BindRows() {
            binding=true;
            try {
                gpuLane.Visible=groupIndex==1;
                var rows=ShownRows;
                highlighted=secondHighlight=-1;grid.Rows.Clear();grid.ReadOnly=false;
                int floor=Schedule.Padded((FanMode)viewIndex)?2200:0;
                for(int i=0;i<rows.Length;i++) {
                    var s=rows[i];
                    int id=grid.Rows.Add(i,i==0?"基础":s.Rising(Vr).ToString(),
                        i==0?"—":s.Falling(Vr).ToString(),Math.Max(floor,s.First),Math.Max(floor,s.Second));
                    if(i==0){grid.Rows[id].Cells[1].ReadOnly=true;grid.Rows[id].Cells[2].ReadOnly=true;}
                }
                grid.ReadOnly=viewIndex!=1;grid.Columns[0].ReadOnly=true;grid.ClearSelection();
                grid.Rows[0].Cells[1].ReadOnly=grid.Rows[0].Cells[2].ReadOnly=true;
                RefreshNotes();UpdateControls();Plot();
                ShowSlot(controller==null?null:controller.Selected);
            } finally {binding=false;}
        }
        int Cell(int r,int c) {
            int n;
            if(!int.TryParse(Convert.ToString(grid.Rows[r].Cells[c].Value).Trim(),
                NumberStyles.None,CultureInfo.InvariantCulture,out n))throw new InvalidDataException(
                    "第 "+r+" 档「"+grid.Columns[c].HeaderText+"」请填非负整数。");
            return n;
        }
        void CaptureRows() {
            if(binding || viewIndex!=1 || grid.RowCount==0)return;
            var next=draft.Copy();
            var rows=next.Groups[groupIndex];
            if(grid.RowCount!=rows.Length)throw new InvalidDataException("档位数与配置不符。");
            for(int i=0;i<rows.Length;i++) {
                if(i!=0) {
                    if(Vr){rows[i].VrEnter=Cell(i,1);rows[i].VrLeave=Cell(i,2);}
                    else {rows[i].Enter=Cell(i,1);rows[i].Leave=Cell(i,2);}
                }
                rows[i].First=Cell(i,3);rows[i].Second=Cell(i,4);
            }
            next.Validate();draft=next;
        }
        void RefreshNotes() {
            bool specialEnabled=draft.Override!=null && draft.Override.Thresholds().Any(t=>t.HasValue);
            planLabel.Text=viewIndex==1?(specialEnabled?"可编辑 · 已设强制档":"可编辑 · "+(draft.Override!=null && draft.Override.Seconds>0?"已设过渡":"直接换档")):
                Schedule.Padded((FanMode)viewIndex)?"只读 · 最低 2200 RPM":"只读 · 原厂原表";
            notes.Text=(groupIndex==1?"EC 独显和 GPU 供电独立判档，分别编辑阈值，共用转速。":"实线为升温，虚线为降温。每次判档最多移动一档，双扇分别取最大请求。")+
                "\n"+(Schedule.Padded((FanMode)viewIndex)?"低温时双扇至少 2200 RPM。高温按对应原厂表判档，电池供电时交回固件。":
                viewIndex==1 && groupIndex>=2?"初始值采用极客档位，低温逐扇补至 3200 RPM。上表可编辑，不改变联想性能模式。":
                "0 代表该路不请求。手动接管最低为 1500 / 1900 RPM，电池供电时由固件控制。");
        }
        void Plot() {
            var rows=ShownRows;
            var a=chart.ChartAreas[0];
            int x0=Math.Min(20,(rows[1].Falling(Vr)/10)*10);
            int x1=Math.Max(groupIndex==2?90:110,rows[rows.Length-1].Rising(Vr)+5);
            x1=Math.Min(130,((x1+9)/10)*10);
            a.AxisX.Minimum=x0;a.AxisX.Maximum=x1;a.AxisX.Interval=10;
            a.AxisX.Title=(groupIndex==1?(Vr?"GPU 供电":"EC 独显"):FanPlan.Labels[groupIndex])+" 判档温度 (°C)";
            int floor=Schedule.Padded((FanMode)viewIndex)?2200:0;
            for(int k=0;k<4;k++){
                var series=chart.Series[k];series.Points.Clear();int last=-1;
                for(int t=x0;t<=x1;t++){
                    int rpm=StepTable.At(rows,Vr,t,k>=2,floor)[k%2];
                    if(last>=0 && last!=rpm) {
                        int boundary=k>=2?t-1:t;
                        series.Points.AddXY(boundary,last);
                        series.Points.AddXY(boundary,rpm);
                    }
                    if(t==x0 || t==x1)series.Points.AddXY(t,rpm);
                    last=rpm;
                }
            }
        }
        void ShowSlot(Decision selected) {
            int next=-1,other=-1;
            int input=groupIndex==0?0:groupIndex==1?(Vr?2:1):groupIndex+1;
            if(!dirty && selected!=null && viewIndex==(int)selected.Mode && selected.Inputs[input].HasValue) {
                next=selected.Bank.Fans[0].Levels[input];
                other=selected.Bank.Fans[1].Levels[input];
            }
            if(next>=grid.RowCount || other>=grid.RowCount)next=other=-1;
            if(highlighted==next && secondHighlight==other)return;
            foreach(int old in new[]{highlighted,secondHighlight})if(old>=0 && old<grid.RowCount)
                grid.Rows[old].DefaultCellStyle.BackColor=Color.Empty;
            highlighted=next;secondHighlight=other;
            if(next>=0) {
                grid.Rows[next].DefaultCellStyle.BackColor=Color.FromArgb(214,244,235);
                if(other!=next)grid.Rows[other].DefaultCellStyle.BackColor=Color.FromArgb(238,230,251);
                planLabel.Text=next==other?"当前 "+next+" 档"+(viewIndex==1?" · 可编辑":" · 只读"):
                    "扇 1 第 "+next+" 档 · 扇 2 第 "+other+" 档";
            } else RefreshNotes();
        }
        void ShowSnapshot(Snapshot s) {
            targetText.ForeColor=controller.CoolingAlarm?Color.Firebrick:SystemColors.ControlText;
            string observed=actualState.Add(s);DisplayBoard(s.Board,true);ShowSlot(controller.Selected);
            readings.Text=String.Format("CPU {0}°C   GPU {1}°C    风扇 1   {2} RPM    风扇 2   {3} RPM",s.Cpu,s.Gpu,s.Fan1,s.Fan2);
            if(controller.Active && controller.LastTarget!=null){
                var m=controller.Mode;
                if(m!=lastMode && !dirty && !grid.IsCurrentCellInEditMode &&
                    (!lastMode.HasValue || viewIndex==(int)lastMode.Value))preview.SelectedIndex=(int)m;
                lastMode=m;
                targetText.Text=String.Format("Fan 接管 · {0}    指令 {1} / {2} RPM   ·   {3}   ·   {4:T}",
                    controller.Emergency?"紧急满速":Schedule.Label(m),controller.LastTarget[0],controller.LastTarget[1],observed,s.At);
                string policy="";
                if(controller.Hardware is Backend)try {
                    if(FanACPolicy.Settings.OptedIn)
                        policy=!guard.Paired?" · 请核对策略包版本并重新接管":
                            File.Exists(Path.Combine(FanACPolicy.Settings.Home,"ac-policy-active.txt"))?
                            " · 已暂停联想动态调度":" · 联想调度待命";
                } catch {}
                status.Text=controller.Note+policy;
            } else {
                targetText.Text="当前 · 固件自动调速"+"    ·    "+observed;
                if(controller.Active)status.Text=controller.Note;
            }
        }
        void UpdateControls() {
            bool waiting=pendingAuto || resumeAfterSleep || gpuRecovery.ResumeRequested;
            bool active=controller!=null && controller.Active;
            grid.Enabled=!waiting;
            if(!active || suspended || battery.Paused)ShowSlot(null);
            offset.Enabled=special.Enabled=viewIndex==1 && !waiting;
            dayChoice.Enabled=save.Enabled=!waiting;
            start.Enabled=controller!=null && !suspended && !battery.Paused && !active && !waiting && !File.Exists(Files.Marker);
            stop.Enabled=controller!=null || waiting || battery.ResumeRequested;
        }
    }
}
