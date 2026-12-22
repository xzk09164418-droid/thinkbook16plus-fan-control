using System;
using System.Drawing;
using System.Windows.Forms;
using System.Globalization;

namespace ThinkBookFanCurve {
    // Changes are staged in the editor; the controller sees a validated copy on Save.
    internal sealed class ForceEditor : Form {
        readonly TextBox[] values=new TextBox[11];
        readonly Label error=new Label();
        internal CustomOptions Result {get;private set;}
        internal ForceEditor(CustomOptions existing) {
            Font=new Font("Microsoft YaHei UI",10);
            Text="自定义选项 · 强制档与过渡";
            BackColor=Color.FromArgb(245,248,250);ShowInTaskbar=false;
            FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=MinimizeBox=false;
            StartPosition=FormStartPosition.CenterParent;ClientSize=new Size(652,490);
            var panel=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=8,Padding=new Padding(20),AutoScroll=true};
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for(int r=0;r<8;r++)panel.RowStyles.Add(new RowStyle(r==6?SizeType.Percent:SizeType.AutoSize,r==6?100:0));
            Controls.Add(panel);
            panel.Controls.Add(Heading("强制档温度  ·  °C"),0,0);
            panel.Controls.Add(Description("仅对白天自定义生效。任一路原始温度达到设定值即触发。空白表示不监测该路的强制条件。"),0,1);
            var c=existing??new CustomOptions();
            panel.Controls.Add(Fields(0,new[]{"CPU","GPU 核心","EC 独显","GPU 供电","5V 区","CPU 供电"},c.Thresholds()),0,2);
            panel.Controls.Add(Heading("转速与时间"),0,3);
            panel.Controls.Add(Fields(6,new[]{"强制扇 1 RPM","强制扇 2 RPM","常规过渡 秒","强制过渡 秒","解除温差 °C"},
                new int?[]{c.First,c.Second,c.Seconds,c.ForcedSeconds,c.Hysteresis}),0,4);
            panel.Controls.Add(Description("强制转速留空按 4500 / 4800 RPM，只提高目标。可填 1500–4500 与 1900–4800，步长 100。"+
                "\n过渡留空或填 0 时直接换档，最长 600 秒。解除温差默认 2°C，可填 1–30。"),0,5);
            error.AutoSize=true;error.ForeColor=Color.Maroon;error.Dock=DockStyle.Fill;error.Margin=new Padding(0,6,0,6);
            panel.Controls.Add(error,0,6);
            var row=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,Margin=new Padding(0),WrapContents=false};
            var blank=ButtonFor("清空选项");var ok=ButtonFor("确认");var cancel=ButtonFor("取消");
            blank.Click+=(s,e)=>{foreach(var v in values)v.Text="";error.Text="";};
            ok.Click+=(s,e)=> {
                try {Result=ReadOptions();DialogResult=DialogResult.OK;}
                catch(Exception ex){error.Text=ex.Message;}
            };
            row.Controls.Add(blank);row.Controls.Add(ok);row.Controls.Add(cancel);
            panel.Controls.Add(row,0,7);CancelButton=cancel;cancel.DialogResult=DialogResult.Cancel;AcceptButton=ok;
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            Shown+=(s,e)=>{var a=Screen.FromControl(this).WorkingArea;
                Size=new Size(Math.Min(Width,a.Width-20),Math.Min(Height,a.Height-20));};
        }
        Label Heading(string t) {
            return new Label{Text=t,AutoSize=true,ForeColor=Color.FromArgb(0,95,90),
                Font=new Font(Font.FontFamily,12,FontStyle.Bold),Margin=new Padding(0,0,0,7)};
        }
        Label Description(string t) {
            return new Label{Text=t,Dock=DockStyle.Fill,AutoSize=true,ForeColor=Color.FromArgb(62,83,103),Margin=new Padding(0,0,0,9)};
        }
        Button ButtonFor(string text) {
            return new Button {Text=text,Size=new Size(110,37),UseVisualStyleBackColor=true,Margin=new Padding(0,0,9,0)};
        }
        TableLayoutPanel Fields(int first,string[] labels,int?[] taken) {
            int rows=(labels.Length+1)/2;
            var p=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,ColumnCount=4,RowCount=rows,Margin=new Padding(0,2,0,11)};
            for(int c=0;c<4;c++)p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,c%2==0?28:22));
            for(int r=0;r<rows;r++)p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            for(int i=0;i<labels.Length;i++) {
                var title=new Label{Text=labels[i],AutoSize=true,Anchor=AnchorStyles.Left,Margin=new Padding(0,4,0,4)};
                var field=values[first+i]=new TextBox{Text=taken[i].HasValue?taken[i].Value.ToString():"",
                    MaxLength=4,Dock=DockStyle.Fill,Margin=new Padding(0,4,18,5)};
                p.Controls.Add(title,i%2*2,i/2);p.Controls.Add(field,i%2*2+1,i/2);
            }
            return p;
        }
        internal CustomOptions ReadOptions() {
            int?[] parsed=new int?[values.Length];
            bool any=false;
            for(int i=0;i<values.Length;i++) {
                string value=values[i].Text.Trim();
                if(value=="")continue;
                int number;
                if(!int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out number)) {
                    values[i].Focus();throw new InvalidOperationException("请填写非负整数或留空。");
                }
                parsed[i]=number;any=true;
            }
            if(!any)return null;
            var c=new CustomOptions {Cpu=parsed[0],Gpu=parsed[1],Sktc=parsed[2],
                GraphicsPower=parsed[3],Rail=parsed[4],CpuPower=parsed[5],
                First=parsed[6],Second=parsed[7],Seconds=parsed[8],
                ForcedSeconds=parsed[9],Hysteresis=parsed[10]};
            c.Validate();return c;
        }
    }
}
