using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ThinkBookFanCurve {
    // Blank trigger = disabled. No special speed, time or threshold is
    // borrowed from the old CPU/GPU software override.
    public sealed class CustomOptions {
        public int? Cpu {get;set;}
        public int? Gpu {get;set;}
        public int? Sktc {get;set;}
        public int? GraphicsPower {get;set;}
        public int? Rail {get;set;}
        public int? CpuPower {get;set;}
        public int? First {get;set;}
        public int? Second {get;set;}
        public int? Seconds {get;set;}
        public int? ForcedSeconds {get;set;}
        public int? Hysteresis {get;set;}
        internal CustomOptions Copy(){return (CustomOptions)MemberwiseClone();}
        internal int?[] Thresholds(){return new[]{Cpu,Gpu,Sktc,GraphicsPower,Rail,CpuPower};}
        internal void Validate() {
            int j=0;
            int[] ceiling={110,105,125,125,125,125};
            foreach(int? t in Thresholds()) {
                if(t.HasValue && (t<10 || t>ceiling[j] || t<=(Hysteresis??2)))
                    throw new InvalidDataException("请检查各路强制温度与解除温差。");
                j++;
            }
            if((First.HasValue && (First<1500 || First>4500 || First%100!=0)) ||
               (Second.HasValue && (Second<1900 || Second>4800 || Second%100!=0)))
                throw new InvalidDataException("强制转速需按 100 RPM 填写，扇 1 为 1500–4500，扇 2 为 1900–4800。");
            if(Seconds<0 || Seconds>600 || ForcedSeconds<0 || ForcedSeconds>600 || Hysteresis<1 || Hysteresis>30)
                throw new InvalidDataException("过渡可填 0–600 秒，解除温差可填 1–30°C。");
        }
    }

    internal sealed class OverrideState {
        readonly bool[] active=new bool[6];
        internal string Cause {get;private set;}
        internal void Reset() {Array.Clear(active,0,active.Length);Cause=null;}
        internal bool Apply(CustomOptions options,int?[] values,int nvml,int[] pair) {
            if(options==null){Reset();return false;}
            var thresholds=options.Thresholds();
            Cause=null;
            for(int i=0;i<active.Length;i++) {
                int? t=i==0?values[0]:i==1?(int?)nvml:values[i-1];
                int? high=thresholds[i];
                if(!high.HasValue || !t.HasValue)active[i]=false;
                else if(t>=high)active[i]=true;
                else if(t<=high-(options.Hysteresis??2))active[i]=false;
                if(active[i] && Cause==null)Cause=i==0?"CPU":i==1?"GPU 核心":FanPlan.Inputs[i-1];
            }
            if(Cause==null)return false;
            pair[0]=Math.Max(pair[0],options.First??4500);
            pair[1]=Math.Max(pair[1],options.Second??4800);
            return true;
        }
    }

    internal static class StepTable {
        // Down comparison is inclusive. The subsequent up comparison uses the
        // possibly lowered slot. A dispatch can only move one slot at a time.
        internal static int Next(FanStep[] steps,bool vr,int slot,int degrees) {
            if(slot>0 && degrees<=steps[slot].Falling(vr))slot--;
            if(slot+1<steps.Length && degrees>=steps[slot+1].Rising(vr))slot++;
            return slot;
        }
        internal static int[] At(FanStep[] rows,bool vr,int t,bool descending,int floor) {
            int slot=descending?rows.Length-1:0;
            for(int i=0;i<rows.Length;i++) {
                int next=Next(rows,vr,slot,t);
                if(next==slot)break;
                slot=next;
            }
            return new[]{Math.Max(rows[slot].First,floor),Math.Max(rows[slot].Second,floor)};
        }
        internal static int?[] Inputs(Snapshot s) {
            int?[] result={s.Cpu,null,null,null,null};
            BoardFrame data=s.Board;
            if(data==null)return result;
            for(int i=0;i<4;i++) {
                var value=data.Values[i];var age=data.Age[i];
                if(value.HasValue && BoardCache.Plausible(i,value.Value) && age.HasValue &&
                    age>=0 && age<=data.MaxAge(i))
                    result[i+1]=(int)Math.Floor(value.Value);
            }
            return result;
        }
    }

    // Independent per-fan accumulator, slot history and winner. Only new
    // WMI conversions are integrated, even if the UI refreshes more often.
    internal sealed class FanState {
        internal readonly int[] Levels=new int[5];
        internal readonly int[] RawLevels=new int[2];
        internal readonly int[] Filtered=new int[2];
        internal readonly int[] Requests=new int[5];
        internal readonly int?[] ControlTemps=new int?[5];
        readonly int[] count=new int[2];
        readonly int fan;
        bool ready;
        double lastEc=double.NaN;
        long lastCpu=Int64.MinValue;
        internal int Winner {get;private set;}
        internal int Target {get;private set;}
        readonly int filterLimit;
        internal FanState(int index,FanMode mode=FanMode.Factory) {
            fan=index;Winner=-1;filterLimit=StockProfiles.FilterLimit(mode,index);
        }
        void Integrate(FanStep[] curve,int channel,int raw) {
            int x=Filtered[channel],slot=Levels[channel];
            if(ready) {
                x+=20*(raw-x/100);
                int threshold=filterLimit;
                if(slot>0 && curve[slot].Rpm(fan)>=threshold &&
                    (curve[slot-1].Rpm(fan)>=threshold || raw>=curve[slot].Leave))x=100*raw;
            } else {
                x+=20*raw;
                if(count[channel]==4)ready=true;
                count[channel]=Math.Min(4,count[channel]+1);
            }
            Filtered[channel]=x;
        }
        internal void Visit(FanStep[][] tables,int offset,Snapshot sample,int?[] values) {
            Winner=-1;Target=0;
            for(int channel=0;channel<5;channel++) {
                if(!values[channel].HasValue) {
                    Levels[channel]=Requests[channel]=0;ControlTemps[channel]=null;
                    if(channel==1) {
                        lastEc=double.NaN;RawLevels[1]=Filtered[1]=count[1]=0;
                    }
                    continue;
                }
                var rows=tables[FanPlan.Group(channel)];
                bool vr=channel==2;
                int raw=values[channel].Value;
                int temp=raw;
                if(channel==0) {
                    long key=sample.At.Ticks;
                    if(key!=lastCpu){Integrate(rows,0,raw);lastCpu=key;}
                    temp=Filtered[0]/100;
                } else if(channel==1) {
                    double key=sample.Board.SampleTime[0]??sample.At.Ticks;
                    if(key!=lastEc){Integrate(rows,1,raw);lastEc=key;}
                    temp=Filtered[1]/100;
                }
                int bias=channel<=2?offset:0;
                temp+=bias;
                ControlTemps[channel]=temp;
                Levels[channel]=StepTable.Next(rows,vr,Levels[channel],temp);
                Requests[channel]=rows[Levels[channel]].Rpm(fan);
                if(channel<2) {
                    int from=channel==0 && fan==1?Levels[0]:RawLevels[channel];
                    RawLevels[channel]=StepTable.Next(rows,false,from,raw+bias);
                }
                if(Winner<0 || Requests[channel]>Target){Winner=channel;Target=Requests[channel];}
            }
        }
    }

    internal sealed class ThermalBank {
        internal readonly FanState[] Fans;
        internal FanStep[][] Tables {get;private set;}
        int offset;
        internal ThermalBank(FanStep[][] groups,int bias,FanMode mode=FanMode.Factory){
            Tables=groups;offset=bias;
            Fans=new[]{new FanState(0,mode),new FanState(1,mode)};
        }
        internal void Reconfigure(FanStep[][] groups,int bias) {
            // Editing one row must not clear a warm accumulator or drop the
            // other four active slots back to their startup levels.
            Tables=groups;offset=bias;
            foreach(var fan in Fans)for(int input=0;input<fan.Levels.Length;input++) {
                int highest=groups[FanPlan.Group(input)].Length-1;
                fan.Levels[input]=Math.Min(fan.Levels[input],highest);
                if(input<2)fan.RawLevels[input]=Math.Min(fan.RawLevels[input],highest);
            }
        }
        internal void Visit(Snapshot snap,int?[] raw) {
            foreach(var fan in Fans)fan.Visit(Tables,offset,snap,raw);
        }
        internal int[] Target(int firstMin,int secondMin) {
            return new[]{Math.Max(firstMin,Fans[0].Target),Math.Max(secondMin,Fans[1].Target)};
        }
        internal string Source(int i,int floor) {
            var fan=Fans[i];
            return fan.Target<floor || fan.Winner<0?"保底":FanPlan.Inputs[fan.Winner]+" "+fan.Levels[fan.Winner]+" 档";
        }
        internal string Slots(int fan){return String.Join("/",Fans[fan].Levels);}
    }

    internal sealed class Decision {
        internal FanMode Mode;
        internal ThermalBank Bank;
        internal int[] Target;
        internal int?[] Inputs;
        internal string Trigger;
        internal int Transition;
        internal string Describe() {
            if(Trigger!=null)return "强制档 · "+Trigger;
            var a=Bank.Source(0,Schedule.Padded(Mode)?2200:1500);
            var b=Bank.Source(1,Schedule.Padded(Mode)?2200:1900);
            return a==b?a:"扇 1 "+a+" · 扇 2 "+b;
        }
    }

    internal sealed class Dispatch {
        readonly FanStep[][] reference=FanPlan.Reference();
        readonly OverrideState forced=new OverrideState();
        ThermalBank stock,custom,quiet,performance,geek;
        FanPlan plan;
        double last=double.NaN;
        FanMode? previous;
        internal ThermalBank Factory {get{return stock;}}
        internal ThermalBank Custom {get{return custom;}}
        internal Dispatch(FanPlan settings) {plan=settings;Reset();}
        internal void Reset() {
            stock=new ThermalBank(reference,0);
            quiet=new ThermalBank(StockProfiles.For(FanMode.Quiet),0,FanMode.Quiet);
            performance=new ThermalBank(StockProfiles.For(FanMode.Performance),0,FanMode.Performance);
            geek=new ThermalBank(StockProfiles.For(FanMode.Geek),0,FanMode.Geek);
            custom=new ThermalBank(plan.Groups,plan.Offset);
            forced.Reset();last=double.NaN;previous=null;
        }
        internal void Configure(FanPlan settings,bool geometryChanged) {
            var before=plan.Override;
            var after=settings.Override;
            if(before==null || after==null || before.Hysteresis!=after.Hysteresis ||
                !before.Thresholds().SequenceEqual(after.Thresholds()))forced.Reset();
            plan=settings;
            if(geometryChanged)custom.Reconfigure(plan.Groups,plan.Offset);
        }
        internal Decision Visit(Snapshot s,FanMode mode,double now) {
            if(now<last || now-last>6)Reset();
            last=now;
            var raw=StepTable.Inputs(s);
            // Every mode keeps its own hysteresis and input history across a switch.
            stock.Visit(s,raw);custom.Visit(s,raw);
            quiet.Visit(s,raw);performance.Visit(s,raw);geek.Visit(s,raw);
            if(previous!=mode)forced.Reset();
            previous=mode;
            if(mode==FanMode.Linked)throw new InvalidOperationException("联动策略尚未解析。");
            var bank=mode==FanMode.Custom?custom:mode==FanMode.Quiet?quiet:
                mode==FanMode.Performance?performance:mode==FanMode.Geek?geek:stock;
            var pair=Schedule.Padded(mode)?bank.Target(2200,2200):bank.Target(1500,1900);
            var decision=new Decision {Target=pair,Bank=bank,Mode=mode,Inputs=raw};
            if(mode==FanMode.Custom && plan.Override!=null) {
                var options=plan.Override;
                if(forced.Apply(options,raw,s.Gpu,pair)) {
                    decision.Trigger=forced.Cause;
                    decision.Transition=options.ForcedSeconds??0;
                } else decision.Transition=options.Seconds??0;
            } else forced.Reset();
            return decision;
        }
    }

    internal sealed class OptionalTransition {
        int from,to,duration;
        double started;
        internal int Next(double now,int previous,int goal,int seconds) {
            if(seconds<=0 || previous==goal){to=goal;duration=0;return goal;}
            if(goal!=to || seconds!=duration || now<started) {
                started=now;from=previous;to=goal;duration=seconds;
            }
            double fraction=Math.Min(1,(now-started)/duration);
            int result=from+Math.Sign(to-from)*100*(int)Math.Floor(Math.Abs(to-from)*fraction/100.0+1e-8);
            return fraction>=1?to:result;
        }
    }
}
