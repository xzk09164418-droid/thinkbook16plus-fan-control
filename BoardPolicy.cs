using System;

namespace ThinkBookFanCurve {
    // Stable request levels derived for the balanced, discrete-GPU 21LE only.
    // Coalesce adjacent equal requests. These are not thermal trip limits.
    // We approximate the steady hysteresis, not EC update timing or PWM.
    internal sealed class BoardPolicy {
        sealed class Steps {
            readonly int[] up,down,fan1,fan2;
            internal Steps(int[] up,int[] down,int[] fan1,int[] fan2) {
                this.up=up;this.down=down;this.fan1=fan1;this.fan2=fan2;
            }
            internal int Select(int old,double temperature) {
                while(old>0 && temperature<=down[old-1])old--;
                while(old<up.Length && temperature>=up[old])old++;
                return old;
            }
            internal int First(int level){return level==0?0:fan1[level-1];}
            internal int Second(int level){return level==0?0:fan2[level-1];}
        }
        static readonly Steps graphics=new Steps(
            new[]{80,85,90},new[]{70,75,80},new[]{2200,3100,3400},new[]{2500,3400,3700});
        static readonly Steps[] curves={
            graphics,graphics,
            new Steps(new[]{45,50,55},new[]{35,40,45},new[]{2200,3100,3400},new[]{2500,3400,3700}),
            new Steps(new[]{48,50,53,64,66,68},new[]{46,48,51,60,63,65},
                      new[]{1500,1800,1900,2200,2800,3400},new[]{1900,2100,2200,2500,3100,3700})
        };
        readonly int[] levels=new int[4];
        internal int First {get;private set;}
        internal int Second {get;private set;}
        internal int FirstSource {get;private set;}
        internal int SecondSource {get;private set;}
        internal bool Raised {get;private set;}
        internal BoardPolicy(){Reset();}
        internal void Reset() {
            Array.Clear(levels,0,levels.Length);
            ClearOutput();
        }
        void ClearOutput() {
            First=Second=0;
            FirstSource=SecondSource=-1;
            Raised=false;
        }
        internal void Update(BoardFrame frame,bool enabled) {
            if(!enabled || frame==null){Reset();return;}
            ClearOutput();
            for(int i=0;i<curves.Length;i++) {
                double? reading=frame.Values[i],age=frame.Age[i];
                if(!reading.HasValue || !BoardCache.Plausible(i,reading.Value) || !age.HasValue ||
                   !(age>=0 && age<=(i==0?BoardCache.EcMaxAge:BoardCache.DriverMaxAge))) {
                    levels[i]=0;
                    continue;
                }
                Steps curve=curves[i];
                levels[i]=curve.Select(levels[i],reading.Value);
                int x=curve.First(levels[i]),y=curve.Second(levels[i]);
                if(x>First) {First=x;FirstSource=i;}
                if(y>Second) {Second=y;SecondSource=i;}
            }
        }
        internal void Raise(int[] demand) {
            Raised=First>demand[0] || Second>demand[1];
            demand[0]=Math.Max(First,demand[0]);demand[1]=Math.Max(Second,demand[1]);
        }
        internal string Describe() {
            if(FirstSource<0 || SecondSource<0)return "";
            string label=BoardFrame.Labels[FirstSource];
            if(SecondSource!=FirstSource)label+=" / "+BoardFrame.Labels[SecondSource];
            return label+"  "+First+" / "+Second+" RPM";
        }
    }
}
