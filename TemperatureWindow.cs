using System;
using System.Drawing;
using System.Windows.Forms;

namespace ThinkBookFanCurve {
    // Read-only view of exactly the samples the controller has access to.
    internal sealed class TemperatureWindow : Form {
        readonly DataGridView table=new DataGridView();
        readonly Label subtitle=new Label(),footer=new Label();
        readonly Color ink=Color.FromArgb(28,49,67),teal=Color.FromArgb(0,103,99),muted=Color.FromArgb(86,104,119);
        readonly Font bold;
        internal TemperatureWindow() {
            Font=new Font("Microsoft YaHei UI",10);
            bold=new Font(Font,FontStyle.Bold);
            Text="硬件温度 · 21LE / NJCN66WW";
            ShowInTaskbar=false;StartPosition=FormStartPosition.CenterParent;
            ClientSize=new Size(815,648);MinimumSize=new Size(620,440);
            BackColor=Color.FromArgb(246,249,251);
            var body=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(18)};
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            body.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(body);
            var title=new Label {Text="原厂温度传感器",AutoSize=true,Font=new Font(Font.FontFamily,15,FontStyle.Bold),
                ForeColor=ink,Margin=new Padding(0,0,0,3)};
            body.Controls.Add(title,0,0);
            subtitle.ForeColor=teal;subtitle.AutoSize=true;subtitle.Dock=DockStyle.Fill;
            subtitle.Margin=new Padding(0,0,0,12);body.Controls.Add(subtitle,0,1);
            table.Dock=DockStyle.Fill;
            table.Margin=new Padding(0);table.BackgroundColor=Color.White;
            table.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal;
            table.BorderStyle=BorderStyle.None;table.ReadOnly=true;table.AllowUserToAddRows=false;
            table.AllowUserToDeleteRows=false;table.AllowUserToResizeRows=false;table.RowHeadersVisible=false;
            table.MultiSelect=false;table.SelectionMode=DataGridViewSelectionMode.FullRowSelect;
            table.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
            table.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            table.AutoSizeRowsMode=DataGridViewAutoSizeRowsMode.AllCells;
            table.GridColor=Color.FromArgb(224,231,235);
            table.EnableHeadersVisualStyles=false;
            table.ColumnHeadersDefaultCellStyle.BackColor=Color.FromArgb(225,235,239);
            table.ColumnHeadersDefaultCellStyle.ForeColor=ink;
            table.ColumnHeadersDefaultCellStyle.Padding=new Padding(5);
            table.DefaultCellStyle.Padding=new Padding(5,3,3,3);table.DefaultCellStyle.ForeColor=ink;
            table.DefaultCellStyle.SelectionForeColor=ink;table.DefaultCellStyle.SelectionBackColor=Color.FromArgb(219,241,236);
            string[] columns={"硬件区域","温度","距今","原厂通道","用途"};
            int[] weights={22,14,14,27,23};
            for(int i=0;i<columns.Length;i++) {
                table.Columns.Add("c"+i,columns[i]);table.Columns[i].FillWeight=weights[i];
                table.Columns[i].SortMode=DataGridViewColumnSortMode.NotSortable;
            }
            table.Columns[1].DefaultCellStyle.Font=bold;
            for(int i=0;i<BoardFrame.Count;i++) {
                table.Rows.Add(BoardFrame.Labels[i],"—","—",(i==0?"联想 WMI · ":"Intel DTT · ")+BoardFrame.Names[i],"");
                if(i<4)table.Rows[i].DefaultCellStyle.BackColor=Color.FromArgb(240,249,247);
            }
            table.ClearSelection();
            body.Controls.Add(table,0,2);
            footer.ForeColor=muted;footer.AutoSize=true;footer.Dock=DockStyle.Fill;
            footer.Margin=new Padding(0,12,0,0);body.Controls.Add(footer,0,3);
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            Shown+=(s,e)=> {
                var area=Screen.FromControl(this).WorkingArea;
                Size=new Size(Math.Min(Width,area.Width-16),Math.Min(Height,area.Height-16));
                Location=new Point(area.Left+(area.Width-Width)/2,area.Top+(area.Height-Height)/2);
                table.ClearSelection();
            };
        }
        internal void Display(BoardFrame data,bool enabled,string mode) {
            int count=data==null?0:data.ValidCount;
            subtitle.Text="有效读数 "+count+" / "+BoardFrame.Count+"     ·     "+mode;
            bool driver=false;
            for(int i=0;i<BoardFrame.Count;i++) {
                var row=table.Rows[i];
                bool valid=data!=null && data.Values[i].HasValue;
                bool rejected=data!=null && data.Rejected[i];
                if(valid && i!=0)driver=true;
                row.Cells[1].Value=valid?data.Number(i):"—";
                row.Cells[1].Style.ForeColor=valid?teal:muted;
                row.Cells[2].Value=data==null || !data.Age[i].HasValue?"—":
                    data.Age[i].Value>data.MaxAge(i)?"已过期":
                    Math.Floor(data.Age[i].Value).ToString("0")+" 秒";
                row.Cells[3].Value=(i==0?"联想 WMI · ":data!=null && data.Direct[i]?"Intel IPF · ":"Intel DTT · ")+BoardFrame.Names[i];
                row.Cells[4].Value=(!valid?(rejected?"无效或占位值":data==null?"已暂停":"未取得有效值"):
                    i<4 && enabled?"独立判档":
                    enabled && (i==(int)ThermalInput.Processor || i==(int)ThermalInput.Nvidia) &&
                    data.Age[i]>=0 && data.Age[i]<=3?"高温复核":"仅显示");
            }
            footer.Text=(driver?"EC 独显和三路 IPF 调速温度约 2 秒更新，超过 6 秒失效。":
                data==null?"采样已暂停。":data.TraceStatus+"。")+
                "\n补充处理器与独显读数只在 3 秒内参与高温复核。空缺值不参与调速。";
        }
        protected override void Dispose(bool disposing) {
            if(disposing)bold.Dispose();
            base.Dispose(disposing);
        }
    }
}
