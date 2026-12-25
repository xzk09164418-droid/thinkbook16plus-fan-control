using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace ThinkBookFanCurve {
    public enum FanMode {Factory,Custom,Balance,Quiet,Performance,Geek,Linked}

    public static class Schedule {
        internal static readonly string[] Keys={"factory","custom","balance","quiet","performance","geek","linked"};
        internal static readonly string[] Labels={"原厂平衡原表","自定义","智能平衡","静音节能","高性能","极客","自动联动"};
        internal static bool Padded(FanMode mode) {
            return mode==FanMode.Quiet || mode==FanMode.Balance || mode==FanMode.Performance || mode==FanMode.Geek;
        }
        public static bool AtNight(DateTimeOffset time) {
            return time.ToOffset(TimeSpan.FromHours(8)).Hour<10;
        }
        public static FanMode Pick(DateTimeOffset time,FanPlan plan) {
            // Format 1 is retained for legacy replay. New sessions use a
            // persisted midnight edge in ModeLink rather than a time lock.
            if(plan.Version==1 && AtNight(time))return FanMode.Balance;
            return plan.DayMode==FanMode.Linked?FanMode.Balance:plan.DayMode;
        }
        public static string Label(FanMode mode) {
            return Labels[(int)mode];
        }
    }

    public sealed class FanStep {
        // Entry is compared to the next row's upper threshold; leave belongs
        // to the current row. Row zero is the base request.
        public int Enter {get;set;}
        public int Leave {get;set;}
        public int First {get;set;}
        public int Second {get;set;}
        public int? VrEnter {get;set;}
        public int? VrLeave {get;set;}
        public int Rising(bool vr) {return vr?VrEnter??Enter:Enter;}
        public int Falling(bool vr) {return vr?VrLeave??Leave:Leave;}
        public int Rpm(int fan) {return fan==0?First:Second;}
        public FanStep Copy() {return (FanStep)MemberwiseClone();}
    }

    public sealed class FanPlan {
        public int Version {get;set;}
        public string Day {get;set;}
        public int Offset {get;set;}
        public FanStep[][] Groups {get;set;}
        public CustomOptions Override {get;set;}
        internal FanMode DayMode {get{return (FanMode)Array.IndexOf(Schedule.Keys,Day);}}
        internal static readonly string[] Labels={"CPU","独显与显卡供电","5V 区","CPU 供电"};
        internal static readonly string[] Inputs={"CPU","EC 独显","GPU 供电","5V 区","CPU 供电"};
        internal static int Group(int input){return input<2?input:input-1;}
        // The embedded resource contains all ten ordinary balance slots. It
        // never contains a private user plan. Each caller gets a detached copy.
        internal static FanStep[][] Reference() {return BalanceTemplate().Groups;}
        static FanPlan BalanceTemplate() {
            var plan=new JavaScriptSerializer().Deserialize<FanPlan>(Files.Preset());
            if(plan==null || plan.Day!="factory" || plan.Offset!=0 || plan.Override!=null)
                throw new InvalidDataException("内置档位损坏。");
            plan.Validate();
            if(plan.Groups.Any(group=>group.Length!=10))throw new InvalidDataException("内置曲线每路必须有十档。");
            return plan;
        }
        // 0xE0 board slots. Preserve repeated slots and hysteresis. Apply
        // the 3200 minimum once, to each initial custom RPM independently.
        static FanStep[] PowerDefaults(int[,] slots) {
            var rows=new FanStep[slots.GetLength(0)];
            for(int i=0;i<rows.Length;i++)
                rows[i]=new FanStep {Enter=slots[i,0],Leave=slots[i,1],
                    First=Math.Max(3200,slots[i,2]),Second=Math.Max(3200,slots[i,3])};
            return rows;
        }
        internal static FanPlan New() {
            var plan=BalanceTemplate();
            plan.Groups[2]=PowerDefaults(new int[,] {
                { 0, 0,   0,   0},{45,35,2200,2500},{45,35,2200,2500},{45,35,2200,2500},
                {50,40,3100,3400},{50,40,3100,3400},{50,40,3100,3400},
                {55,45,4500,4800},{55,50,4500,4800},{80,70,4500,4800}});
            plan.Groups[3]=PowerDefaults(new int[,] {
                { 0, 0,   0,   0},{48,46,1500,1900},{50,48,1900,2200},{52,50,2200,2500},
                {54,52,2800,3100},{56,54,3400,3700},{58,56,3800,4100},{60,58,4100,4300},
                {62,60,4500,4800},{90,82,4500,4800}});
            plan.Validate();return plan;
        }
        internal FanPlan Copy() {
            return new FanPlan {Version=Version,Day=Day,Offset=Offset,Override=Override==null?null:Override.Copy(),
                Groups=Groups.Select(rows=>rows.Select(row=>row.Copy()).ToArray()).ToArray()};
        }
        internal void Validate() {
            if((Version!=1 && Version!=2) || (Version==1 && Day!="custom" && Day!="factory") ||
                !Schedule.Keys.Contains(Day) || Offset<0 || Offset>15 || Groups==null || Groups.Length!=4)
                throw new InvalidDataException("需要四组曲线、有效的白天模式和 0–15°C 偏移。");
            if(Override!=null)Override.Validate();
            for(int g=0;g<4;g++) {
                var rows=Groups[g];
                if(rows==null || rows.Length<2 || rows.Length>10)
                    throw new InvalidDataException(Labels[g]+" 需包含 2–10 档。");
                for(int i=0;i<rows.Length;i++) {
                    var row=rows[i];
                    string where=Labels[g]+" 第 "+i+" 档";
                    if(row==null || (g!=1 && (row.VrEnter.HasValue || row.VrLeave.HasValue)) ||
                        (row.VrEnter.HasValue!=row.VrLeave.HasValue))throw new InvalidDataException(where+" 参数缺失或通道不符。");
                    if(row.First%100!=0 || row.Second%100!=0 || row.First<0 || row.Second<0 ||
                       (row.First!=0 && row.First<1500) || row.First>4500 ||
                       (row.Second!=0 && row.Second<1900) || row.Second>4800 ||
                       (i>0 && (row.First<rows[i-1].First || row.Second<rows[i-1].Second)))
                        throw new InvalidDataException(where+" 目标需递增或相同，按 100 RPM 填写。0 表示该路不请求。");
                    for(int lane=0;lane<(g==1?2:1);lane++) {
                        bool v=lane==1;
                        int up=row.Rising(v),down=row.Falling(v);
                        if((i==0 && (up!=0 || down!=0)) || (i!=0 && (down<1 || up>125 || down>=up ||
                             up<rows[i-1].Rising(v) || down<rows[i-1].Falling(v))))
                            throw new InvalidDataException((v?"GPU 供电":Labels[g])+" 第 "+i+" 档需满足降档温度低于升档温度，且各列不能递减。");
                    }
                }
            }
        }
        public sealed class LegacyPoint {
            public int Temperature {get;set;}
            public int Fan1 {get;set;}
            public int Fan2 {get;set;}
        }
        public sealed class Legacy {
            public int Offset {get;set;}
            public List<LegacyPoint> Points {get;set;}
            public object Profile {get;set;}
        }
        internal static FanPlan FromLegacy(string text) {
            var legacy=new JavaScriptSerializer().Deserialize<Legacy>(text);
            if(legacy==null || legacy.Profile!=null || legacy.Points==null || legacy.Points.Count!=9)
                throw new InvalidDataException("旧版个人曲线需要 9 个节点。");
            var result=New();result.Day="custom";result.Offset=legacy.Offset;
            var rows=new FanStep[9];
            for(int i=0;i<9;i++) {
                var p=legacy.Points[i];
                if(p==null || p.Temperature!=30+10*i || p.Fan1<1500 || p.Fan2<1900 || p.Fan1>4500 || p.Fan2>4800)
                    throw new InvalidDataException("旧版个人曲线节点无效。");
                rows[i]=new FanStep {Enter=i==0?0:p.Temperature,Leave=i==0?0:p.Temperature-5,
                    First=Round(p.Fan1),Second=Round(p.Fan2)};
            }
            result.Groups[0]=rows;
            result.Groups[1]=rows.Select(row=>row.Copy()).ToArray();
            foreach(var row in result.Groups[1]) {row.VrEnter=row.Enter;row.VrLeave=row.Leave;}
            result.Validate();return result;
        }
        public static int Round(int value){return (int)Math.Round(value/100.0,MidpointRounding.AwayFromZero)*100;}
        internal static FanPlan Parse(string text) {
            var json=new JavaScriptSerializer();
            var fields=json.Deserialize<Dictionary<string,object>>(text);
            if(fields!=null && fields.ContainsKey("Points"))return FromLegacy(text);
            var plan=json.Deserialize<FanPlan>(text);
            if(plan==null)throw new InvalidDataException("调速配置为空。");
            plan.Validate();return plan;
        }
        internal static FanPlan Load(string file,string legacy) {
            if(File.Exists(file))return Parse(File.ReadAllText(file));
            if(!File.Exists(legacy)){
                var fresh=New();fresh.Version=2;fresh.Day="linked";return fresh;
            }
            var migrated=FromLegacy(File.ReadAllText(legacy));
            migrated.Save(file);
            return migrated;
        }
        internal void Save(string file) {
            Validate();
            string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            File.WriteAllText(tmp,new JavaScriptSerializer().Serialize(this));
            if(File.Exists(file))File.Replace(tmp,file,null);else File.Move(tmp,file);
        }
    }
}
