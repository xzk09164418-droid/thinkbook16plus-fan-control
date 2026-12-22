using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using ThinkBookFanCurve;
static class RegressionTests {
 static void VerifyRecommendedPreset() {
  var path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"..","profiles","quiet-2200.json");
  var json=new System.Web.Script.Serialization.JavaScriptSerializer();
  var c=json.Deserialize<CurveConfig>(File.ReadAllText(path));
  c.Validate();
  if(c.Profile==null || !c.Profile.Enabled || c.Profile.Kind!="max" || c.Profile.Lead!=8 ||
     c.Profile.Pre!=3 || c.Profile.Up!=15 || c.Profile.Down!=20 || c.Offset!=0)
   throw new Exception("Recommended temperature policy changed");
  int[] x={30,65,72,73,74,76,78,80,82};
  int[] first={2200,2200,2200,2200,2300,3100,3800,4300,4400};
  int[] second={2200,2200,2200,2300,2600,3400,4100,4600,4700};
  for(int i=0;i<x.Length;i++){
   var p=c.Points[i];
   if(p.Temperature!=x[i] || p.Fan1!=first[i] || p.Fan2!=second[i])
    throw new Exception("Unexpected preset node");
  }
  for(int cpu=30;cpu<=85;cpu++)for(int gpu=25;gpu<=76;gpu++){
   var y=c.Target(cpu,gpu);
   if(cpu<=72 && gpu<=64 && (y[0]!=2200 || y[1]!=2200))throw new Exception("Quiet plateau");
   if((cpu>=82 || gpu>=74)!=(y[0]==4500 && y[1]==4800))throw new Exception("Full-speed override");
  }
  var m=new MeasuredControl();
  m.Observe(0,new Snapshot{Cpu=60,Gpu=45},c,new TemperatureAverage());
  int[] held=m.Demand(c,null,new[]{2100,2300});
  if(held[0]!=2100 || held[1]!=2300)throw new Exception("Last-step deadband");
  Console.WriteLine("PASS: recommended preset, 2200 RPM plateau, quantized deadband and thermal override.");
 }
 static CurveConfig ExampleProfile() {
  var profile=new BalancedProfile {Enabled=true,Version=1,Kind="max",Lead=8,Pre=5,Up=8,Down=35,Weight=1};
  var c=new CurveConfig {Offset=0,Profile=profile,Points=new System.Collections.Generic.List<PointConfig>()};
  int[] nodes={30,52,57,62,66,71,75,79,82};
  int[] speeds={1500,1500,1600,1900,2000,2400,3000,3900,4400};
  for(int i=0;i<9;i++)c.Points.Add(new PointConfig {Temperature=nodes[i],Fan1=speeds[i],Fan2=Math.Max(1900,speeds[i]+300)});
  c.Validate();return c;
 }
 static void VerifyProfile() {
  var config=ExampleProfile();
  for(int fan=0;fan<2;fan++) {
   double last=0;
   for(int i=0;i<=6000;i++){
    double t=26+0.01*i;
    double v=BalancedProfile.Interpolate(config.Points,t,fan);
    if(double.IsNaN(v) || v<last-1e-6 || v<(fan==0?1500:1900) || v>(fan==0?4400:4700))
        throw new Exception("PCHIP overshoot or monotonicity");
    last=v;
   }
   foreach(var p in config.Points)if(BalancedProfile.Interpolate(config.Points,p.Temperature,fan)!=(fan==0?p.Fan1:p.Fan2))
        throw new Exception("PCHIP missed a node");
  }
  double bad=config.Profile.Up;config.Profile.Up=double.NaN;
  bool rejected=false;try {config.Validate();}catch{rejected=true;}
  if(!rejected)throw new Exception("Nonfinite profile accepted");
  config.Profile.Up=bad;
  if(config.Target(40,74)[0]!=4500 || config.Target(82,50)[1]!=4800)throw new Exception("Emergency outside model failed");
  var state=new MeasuredControl();var avg=new TemperatureAverage();
  state.Observe(0,new Snapshot {Cpu=55,Gpu=40},config,avg);
  state.Observe(2,new Snapshot {Cpu=70,Gpu=45},config,avg);
  if(state.Index<=55 || state.Index>=60)throw new Exception("Heat response not damped");
  state.Observe(12,new Snapshot {Cpu=60,Gpu=60},config,avg);
  if(state.Index!=68)throw new Exception("A gap must reset the equivalent temperature");
  var falling=state.Demand(config,null,new[]{4500,4800});
  if(falling[0]>=4500 || falling[1]>=4800)throw new Exception("Cold demand should move away from max");
  state.Reset();
  state.Observe(0,new Snapshot {Cpu=81,Gpu=48},config,avg);
  var rise=state.Demand(config,new[]{1500,1900},new[]{1500,1900});
  if(rise[0]!=4400 || rise[1]!=4700 || !state.Protecting)throw new Exception("Fast branch suppressed during ramp");
  state.Reset();
  state.Observe(0,new Snapshot {Cpu=55,Gpu=73},config,avg);
  if(state.Demand(config,null,new[]{1500,1900})[0]!=4400)throw new Exception("GPU rise not protected");
  var monitor=new RpmDeviationMonitor();
  monitor.Observe(20,20,20,2400,2700,2400,2200);
  monitor.Observe(22,22,22,2400,2700,2400,2200);
  monitor.Wrote(true,false);
  if(!monitor.Observe(24,2,24,2500,2700,2500,2200) || !monitor.Fan2Due || monitor.Fan1Due)
      throw new Exception("Fan 1 writes masked fan 2 feedback");
 }
 sealed class FakeFans : IFanHardware {
  public int Releases,Pauses;
  public readonly System.Collections.Generic.List<string> Commands=new System.Collections.Generic.List<string>();
  public void Write(uint id,int value) {
   if((id!=Backend.Fan1Id && id!=Backend.Fan2Id) || value<=0 || value%100!=0)throw new Exception("Unexpected command");
   Commands.Add((id==Backend.Fan1Id?"1:":"2:")+value);
  }
  public void Auto(){Releases++;}
  public void PauseGpu(){Pauses++;}
  public Snapshot ReadSnapshot(){throw new Exception("No real sensor access in tests");}
  public void Dispose(){}
 }
 static void VerifyControl() {
  var hardware=new FakeFans();
  var name=@"Local\FanCurveSimulation."+Guid.NewGuid().ToString("N");
  using(var guard=new Guard(name,name+".gate")) {
   guard.Child=System.Diagnostics.Process.GetCurrentProcess();
   double clock=0;
   var time=new DateTimeOffset(2000,1,10,14,0,0,TimeSpan.FromHours(8));
   var c=new Controller(hardware,guard,()=>clock,()=>time.AddSeconds(clock));
   var cfg=CurveConfig.Default();cfg.Offset=0;
   foreach(var point in cfg.Points)if(point.Temperature<80){point.Fan1=2900;point.Fan2=3000;}
   Action<double,int,int,int,int> tick=(at,f1,f2,cpu,gpu)=>{
    clock=at;c.Tick(new Snapshot {At=time.AddSeconds(at).DateTime,Cpu=cpu,Gpu=gpu,Fan1=f1,Fan2=f2});
   };
   try {
    c.Enable(cfg);
    for(int s=0;s<=90;s+=2)tick(s,2900,3000,60,50);
    if(c.StartupProgress!=null || !guard.Armed.WaitOne(0) || !File.Exists(Files.Marker))throw new Exception("Startup did not finish armed");
    hardware.Commands.Clear();
    for(int s=92;s<=110;s+=2)tick(s,3700,4000,60,50);
    if(hardware.Commands.Count!=0 || hardware.Releases!=0)throw new Exception("Fought firmware speed-up");
    tick(112,1900,2200,64,54);tick(114,1900,2200,65,54);
    if(hardware.Commands.Count!=0)throw new Exception("Early speed correction");
    tick(116,1900,2200,65,54);
    if(String.Join(",",hardware.Commands)!="1:2900,2:3000" || hardware.Releases!=0 ||
       !c.Active || c.StartupProgress!=null || !File.Exists(Files.Marker) || !guard.Armed.WaitOne(0) ||
       c.Average.Cpu>=61 || c.Average.Cpu<=60)throw new Exception("Reassertion restarted curve, released or lost history");
    hardware.Commands.Clear();
    for(int s=118;s<=124;s+=2)tick(s,1900,2200,64,54);
    tick(126,2900,3000,60,50);
    if(hardware.Commands.Count!=0 || c.Note.Contains("等待反馈"))throw new Exception("Settling/confirmation failed");
    tick(128,2900,2500,62,54);tick(130,2900,2500,62,54);tick(132,2900,2500,62,54);
    if(String.Join(",",hardware.Commands)!="2:3000" || hardware.Releases!=0)throw new Exception("Single fan correction failed");
    hardware.Commands.Clear();
    tick(138,0,0,53,46);tick(140,0,0,53,46);
    if(String.Join(",",hardware.Commands)!="1:2900,2:3000" || hardware.Releases!=0)throw new Exception("Both fans stopped");
    hardware.Commands.Clear();
    tick(142,2900,3000,82,52);tick(144,3000,3100,83,52);tick(148,3000,3100,83,52);
    if(c.Goal[0]!=4500 || c.Goal[1]!=4800 || c.Rate!=2000 || c.LastTarget[0]>3100 || c.LastTarget[1]>3200 ||
       c.LastTarget[0]<=2900 || c.LastTarget[1]<=3000 || hardware.Releases!=0)
        throw new Exception("Unbounded thermal jump or no acceleration");
    hardware.Commands.Clear();
    time=time.AddHours(10);
    tick(150,4500,4800,86,74);
    if(c.Active || !c.ScheduledPaused || hardware.Releases!=1 || guard.Armed.WaitOne(0) || File.Exists(Files.Marker))
        throw new Exception("Midnight release failed");
    tick(152,1700,2100,85,74);
    if(hardware.Commands.Count!=0 || hardware.Releases!=1)throw new Exception("Quiet hours wrote a target");
    time=time.AddHours(10);
    tick(154,1800,2100,60,52);
    if(!c.Active || c.ScheduledPaused || c.StartupProgress==null)throw new Exception("Morning restart failed");
    c.Restore();tick(156,0,0,90,80);
    if(c.Active || hardware.Commands.Count!=0 || hardware.Releases!=2)throw new Exception("Manual release lost");
    c.Enable(ExampleProfile());
    for(int i=156;i<186;i+=2)tick(i,1900,2200,77,61);
    tick(186,1900,2200,77,61);
    if(c.LastTarget==null || c.LastTarget[0]!=1900 || c.LastTarget[1]!=2200)
        throw new Exception("Warm entry not based on measured RPM");
    for(int i=187;i<=287;i++){
        int f1=c.LastTarget[0],f2=c.LastTarget[1];
        tick(i,f1,f2,82,62);
        if(Math.Abs(f1-c.LastTarget[0])>100 || Math.Abs(f2-c.LastTarget[1])>100 || c.StartupProgress!=null)
            throw new Exception("Full speed bypassed the ramp");
    }
    if(c.LastTarget[0]!=4500 || c.LastTarget[1]!=4800 || hardware.Releases!=2)throw new Exception("Full speed never reached");
    for(int i=288;i<=390;i+=2) {
        int f1=c.LastTarget[0],f2=c.LastTarget[1];
        tick(i,f1,f2,60,53);
        if(f1-c.LastTarget[0]>100 || f2-c.LastTarget[1]>100)throw new Exception("Thermal cooldown jumped");
    }
    if(c.LastTarget[0]>=4500 || hardware.Releases!=2)throw new Exception("Thermal cooldown failed");
    tick(392,1900,2100,96,75);tick(394,1900,2100,96,75);tick(396,1900,2100,96,75);
    if(c.FirmwareCooling)throw new Exception("Transient release");
    tick(398,1900,2100,96,75);
    if(!c.FirmwareCooling || c.LastTarget!=null || hardware.Releases!=3 || guard.Armed.WaitOne(0))throw new Exception("Critical release");
    hardware.Commands.Clear();
    for(int t=400;t<=428;t+=2)tick(t,3500,3700,70,60);
    if(!c.FirmwareCooling || hardware.Commands.Count>0)throw new Exception("Cooling state wrote a target");
    tick(430,2900,3200,70,60);
    if(c.FirmwareCooling || !c.Active || !c.IsSampling)throw new Exception("Critical recovery");
    c.Restore();
    c.Enable(ExampleProfile());tick(432,2100,2400,70,74);
    if(c.LastTarget[0]!=2100 || c.LastTarget[1]!=2400 || c.Goal[0]!=4500 || !guard.Armed.WaitOne(0))throw new Exception("GPU startup skipped first anchor or watchdog");
    tick(434,2000,2000,100,74);if(!c.FirmwareCooling)throw new Exception("Immediate critical handoff");
    c.Restore();tick(500,3100,3200,60,58);
    if(c.Active || c.FirmwareCooling)throw new Exception("Manual cancellation lost after emergency release");
   } finally {c.Dispose();Files.Clear();}
  }
 }
 static void VerifyRates(){
  var fb=new FeedbackWindow();var start=DateTime.Today;string grade="";
  for(int i=0;i<=30;i+=2)grade=fb.Add(new Snapshot {At=start.AddSeconds(i),Cpu=68,Gpu=56,Fan1=1900,Fan2=2200});
  if(grade!="温度和转速稳定")throw new Exception("Steady telemetry");
  for(int i=32;i<=52;i+=2)grade=fb.Add(new Snapshot {At=start.AddSeconds(i),Cpu=78,Gpu=69,Fan1=1900,Fan2=2200});
  if(grade!="转速稳定")throw new Exception("RPM plateau confused with temperature equilibrium");
  grade=fb.Add(new Snapshot {At=start.AddSeconds(54),Cpu=78,Gpu=69,Fan1=2000,Fan2=2300});
  if(grade!="转速变化中")throw new Exception("Missed transition");
  if(fb.Add(new Snapshot {At=start.AddSeconds(73),Cpu=78,Gpu=69,Fan1=2000,Fan2=2300})!="观察中")
     throw new Exception("Stale state after sensor gap");
  if(FanRamp.Speed(60,44)!=148 || FanRamp.Speed(74,66)!=148 || FanRamp.Speed(82,60)!=2000 || FanRamp.Speed(53,74)!=2000)
    throw new Exception("Wrong speed endpoints");
  double speed=0;
  for(int i=0;i<=200;i++) {
   double x=70+i/10.0,next=FanRamp.Speed(x,40);
   if(next<speed || next<148 || next>2000 || next!=FanRamp.Speed(40,x-8))throw new Exception("Non-monotone ramp function");
   speed=next;
  }
  var ramp=new FanRamp();
  ramp.Applied(0,1500);
  for(int t=1;t<=600;t++){
    int cmd=ramp.Next(t,ramp.Command,4500,1500,4500,148);
    if(cmd!=1500+100*(int)Math.Floor((t*148.0/6000)+1e-9))throw new Exception("Daily RPM budget "+t);
    ramp.Applied(t,cmd);
  }
  ramp.Reset();ramp.Applied(0,1700);
  for(int t=1;t<=84;t++) {
   int cmd=ramp.Next(t,1700,4500,1500,4500,2000);
   if(cmd!=1700+100*(t/3))throw new Exception("High RPM ramp "+t);
   ramp.Applied(t,cmd);
  }
  ramp.Reset();ramp.Applied(0,2900);
  int varied=0;double budget=0,time=0;var rng=new Random(1900);
  var history=new System.Collections.Generic.Queue<double>();
  for(int i=0;i<30000;i++){
   double dt=.6+rng.NextDouble()*1.6;
   time+=dt;double r=FanRamp.Speed(rng.Next(69,88),54);budget+=dt*r/60;
   int v=ramp.Next(time,2100,i%80<40?4500:1500,1500,4500,r);
   int delta=Math.Abs(v-ramp.Command);varied+=delta;
   while(history.Count>0 && time-history.Peek()>=60)history.Dequeue();
   if(delta>0)history.Enqueue(time);
   if(delta>100 || v%100!=0 || varied>budget+.001 || history.Count>20)throw new Exception("Direction/jitter rate invariant");
   ramp.Applied(time,v);
  }
  if(ramp.Next(time+120,3000,4500,1500,4500,2000)!=ramp.Command)throw new Exception("Stale credit after gap");
 }
 static void VerifySensors() {
  var f=new NvmlTemperature.Field {Id=308,Timestamp=10000000,Value=73.02};
  if(System.Runtime.InteropServices.Marshal.SizeOf(f)!=40 || NvmlTemperature.Validate(f,10000000)!=74)
     throw new Exception("NVML field layout/ceiling");
  Action<NvmlTemperature.Field> invalid=field=>{
   try {NvmlTemperature.Validate(field,10000000);}catch(GpuTemperatureException){return;}
   throw new Exception("Invalid NVML field accepted");
  };
  foreach(double v in new [] {double.NaN,double.PositiveInfinity,9.999,105.01}) {f.Value=v;invalid(f);}
  f.Value=60;f.Type=1;invalid(f);f.Type=0;f.Result=3;invalid(f);f.Result=0;
  f.Timestamp=7000000;invalid(f);f.Timestamp=12000000;invalid(f);
  int backups=0;
  var direct=new GpuReader(()=>55,()=>{backups++;return 56;},()=>{},1000);
  if(direct.Read()!=55 || backups!=0)throw new Exception("Unnecessary nvidia-smi");
  direct.Pause();
  var fallback=new GpuReader(()=>{throw new Exception("NVML unavailable");},()=>{backups++;return 56;},()=>{},1000);
  if(fallback.Read()!=56 || backups!=1)throw new Exception("SMI fallback failed");
  var both=new GpuReader(()=>0,()=>{throw new GpuTemperatureException("SMI unavailable");},()=>{},1000);
  bool failed=false;try {both.Read();}catch(GpuTemperatureException){failed=true;}
  if(!failed)throw new Exception("Both sensors failed without triggering recovery");
  // The initial call returns a valid-looking *late* result. Only a new call after
  // shutdown may recover this snapshot. A persistent hang must not fan out.
  using(var release=new System.Threading.ManualResetEvent(false))
  using(var closed=new System.Threading.ManualResetEvent(false)) {
   int reads=0,fallbacks=0;
   var waking=new GpuReader(()=>{
    if(System.Threading.Interlocked.Increment(ref reads)==1){release.WaitOne(3000);return 90;}
    if(!closed.WaitOne(0))throw new Exception("Concurrent NVML sessions");
    return 57;
   },()=>{fallbacks++;release.Set();closed.WaitOne(1000);throw new Exception("Temporary backup failure");},
     ()=>closed.Set(),250);
   if(waking.Read()!=57 || reads!=2 || fallbacks!=1)throw new Exception("Fresh in-budget retry failed");
  }
  using(var release=new System.Threading.ManualResetEvent(false))
  using(var closed=new System.Threading.ManualResetEvent(false)) {
   int reads=0;
   var wedged=new GpuReader(()=>{System.Threading.Interlocked.Increment(ref reads);release.WaitOne(4000);return 77;},
     ()=>{throw new GpuTemperatureException("No fallback");},()=>closed.Set(),100);
   try {
    failed=false;try {wedged.Read();}catch(GpuTemperatureException){failed=true;}
    if(!failed || reads!=1)throw new Exception("Repeated NVML call while driver was wedged");
   }finally{release.Set();}
   if(!closed.WaitOne(2000))throw new Exception("Pending native request was not cleaned up");
  }
  int cancelledCalls=0;
  GpuReader cancelled=null;
  cancelled=new GpuReader(()=>{cancelledCalls++;throw new Exception("Transient failure");},
    ()=>{cancelled.Pause();return 66;},()=>{},1000);
  failed=false;try {cancelled.Read();}catch(GpuTemperatureException){failed=true;}
  if(!failed || cancelledCalls!=1)throw new Exception("Reopened sensor or accepted data across pause");
  int freshCalls=0;
  var invalidRetry=new GpuReader(()=>{freshCalls++;return freshCalls==1?0:111;},
    ()=>{throw new Exception("Unavailable");},()=>{},500);
  failed=false;try {invalidRetry.Read();}catch(GpuTemperatureException){failed=true;}
  if(!failed || freshCalls!=2)throw new Exception("Fresh retry should be bounded and range checked");
  int expired=0;
  var exhausted=new GpuReader(()=>{expired++;throw new Exception("Native unavailable");},
    ()=>{System.Threading.Thread.Sleep(4280);throw new Exception("Budget exhausted");},()=>{},500);
  failed=false;try {exhausted.Read();}catch(GpuTemperatureException){failed=true;}
  if(!failed || expired!=1)throw new Exception("No retry is allowed beyond the GPU deadline");
  Console.WriteLine("PASS: fresh retry, no concurrent native calls, pause cancellation, range check and expired budget.");
  using(var block=new System.Threading.ManualResetEvent(false))
  using(var done=new System.Threading.ManualResetEvent(false)) {
   int calls=0;
   var slow=new GpuReader(()=>{if(System.Threading.Interlocked.Increment(ref calls)==1){block.WaitOne(3000);return 77;}return 59;},
       ()=>58,()=>done.Set(),100);
   try {
    if(slow.Read()!=58 || slow.Read()!=58 || calls!=1)throw new Exception("Driver stall queued multiple calls");
   } finally {block.Set();}
   if(!done.WaitOne(2000))throw new Exception("Driver cleanup failed");
   int v=58;
   for(int i=0;i<50 && v==58;i++){System.Threading.Thread.Sleep(10);v=slow.Read();}
   if(v!=59 || calls!=2)throw new Exception("Stale NVML result reused");
  }
 }
 static void VerifyGuardStartup() {
  string key=@"Local\FanCurveGuardTest."+Guid.NewGuid().ToString("N");
  int self=System.Diagnostics.Process.GetCurrentProcess().Id;
  Func<System.Threading.Thread> launch=()=>{
   var child=new System.Threading.Thread(()=>Guard.WatchWithGate(self,key,key+".gate"));
   child.IsBackground=true;child.Start();return child;
  };
  using(var owner=new Guard(key,key+".gate")){
   var child=launch();
   try{
    if(!owner.Ready.WaitOne(3000) || !child.IsAlive)throw new Exception("No live watchdog handshake");
   } finally {owner.Stop.Set();}
   if(!child.Join(2000))throw new Exception("Active unarmed guard did not exit");
   owner.Ready.Reset();
   if(!launch().Join(2000) || owner.Ready.WaitOne(0))throw new Exception("Cancelled startup was resurrected");
  }
  if(!launch().Join(2000))throw new Exception("Guard created its own stale session after timeout");
  Console.WriteLine("PASS: normal watchdog, cancelled and abandoned startup handshakes.");
 }
 [STAThread] static int Main() {
  if(File.Exists(Files.Marker))throw new Exception("Run tests in an isolated directory; production recovery marker exists.");
  int result=(int)typeof(MainForm).Assembly.GetType("ThinkBookFanCurve.Program").GetMethod("Main",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{new string[]{"--self-test"}});
  if(result!=0)throw new Exception("Temperature test failed: "+result);
  var monitor=new RpmDeviationMonitor();
  Func<double,double,int,int,bool> observe=(now,age,fan1,fan2)=>monitor.Observe(now,age,3500,3800,fan1,fan2);
  VerifyRecommendedPreset();SensorTests.Run();VerifyGuardStartup();VerifySensors();VerifyControl();VerifyProfile();
  if(observe(8,8,1500,1900) || monitor.Count!=0)throw new Exception("Settling allowance failed");
  if(observe(12,12,1500,1900) || observe(14,14,1500,1900) || !observe(16,16,1500,1900))throw new Exception("Consecutive deviation not detected");
  monitor.Reset();
  if(observe(20,20,1500,1900) || observe(22,22,3500,3800) || monitor.Count!=0 || observe(24,24,1500,1900))throw new Exception("Transient recovery failed");
  monitor.Reset();
  if(observe(30,30,3300,3600) || monitor.Count!=0)throw new Exception("200 RPM tolerance failed");
  if(observe(32,32,3500,2900) || observe(34,34,3500,2900) || !observe(36,36,3500,2900))throw new Exception("Fan2-only deviation failed");
  monitor.Reset();
  observe(40,40,1500,1900);observe(42,42,1500,1900);
  if(observe(50,50,1500,1900) || monitor.Count!=1)throw new Exception("Sampling gap should reset count");
  monitor.Reset();
  observe(60,60,1500,1900);
  if(observe(60,60,1500,1900) || monitor.Count!=1)throw new Exception("Duplicate timestamp counted");
  if(observe(61,61,1500,1900) || observe(62,62,1500,1900))throw new Exception("Minimum duration ignored");
  if(!observe(64,64,1500,1900))throw new Exception("Sustained deviation missed");
  monitor.Reset();
  observe(70,70,1500,1900);observe(72,72,1500,1900);
  if(observe(74,0,1500,1900) || monitor.Count!=0)throw new Exception("New target settling should reset count");
  for(int i=0;i<12;i++)if(observe(80+i*2,20+i*2,i%2==0?3000:3500,i%2==1?3200:3800))
      throw new Exception("Alternating fans were counted together");
  monitor.Reset();
  if(observe(110,12,3200,3800) || observe(112,14,3200,3800) || !observe(113.95,15.95,3200,3800))
      throw new Exception("Timing jitter or 300 RPM boundary");
  var startup=new StartupTransition();var config=CurveConfig.Default();config.Offset=0;
  var sample=new Snapshot {Cpu=60,Gpu=40,Fan1=2000,Fan2=2300};
  startup.Begin(0);
  for(int i=0;i<30;i+=2)if(startup.Update(i,sample,config)!=null)throw new Exception("Wrote target during read-only sampling");
  for(int i=0;i<=30;i++)if(!startup.Progress(i+0.95).Contains(i+"/30 秒"))throw new Exception("Sampling progress skipped or rounded up");
  if(startup.Count!=15 || startup.Phase!=StartupTransition.Stage.Sampling)throw new Exception("Display changed sampling");
  var first=startup.Update(30,sample,config);
  for(int i=0;i<=60;i++)if(!startup.Progress(30+i+0.95).Contains(i+"/60 秒"))throw new Exception("Ramp progress skipped or rounded up");
  if(first[0]!=2000 || first[1]!=2300 || startup.Count!=15 || startup.CpuMean!=60 || startup.Fan1Mean!=2000)throw new Exception("Baseline mean failed");
  var half=startup.Update(60,sample,config);
  if(half[0]!=2400 || half[1]!=2700)throw new Exception("Linear ramp midpoint failed");
  sample.Cpu=70;
  var end=startup.Update(90,sample,config);
  if(end[0]!=2800 || end[1]!=3100 || startup.Phase!=StartupTransition.Stage.Complete)throw new Exception("Fixed endpoint or completion failed");
  if(startup.Progress(99)!=null)throw new Exception("Completed progress still visible");
  startup.Begin(100);startup.Update(100,sample,config);startup.Update(108,sample,config);
  if(startup.Started!=108 || startup.Count!=1)throw new Exception("Sampling gap did not reset window");
  startup.Cancel();if(startup.Update(150,sample,config)!=null)throw new Exception("Cancelled startup resumed");
  startup.Begin(200);sample.Fan1=sample.Fan2=0;
  for(int i=0;i<30;i+=2)startup.Update(200+i,sample,config);
  var clamped=startup.Update(230,sample,config);
  if(clamped[0]!=1500 || clamped[1]!=1900)throw new Exception("Firmware minimum clamp failed");
  startup.Begin(300);sample.Fan1=4000;sample.Fan2=4400;sample.Cpu=60;
  for(int i=0;i<30;i+=2)startup.Update(300+i,sample,config);
  startup.Update(330,sample,config);var decreasing=startup.Update(360,sample,config);
  if(decreasing[0]!=3400 || decreasing[1]!=3800)throw new Exception("Downward ramp failed");
  var heat=new ThermalOverride();
  if(heat.Run(0,81,73) || !heat.Run(1,82,40))throw new Exception("CPU full-speed threshold");
  heat.Run(8,78,70);if(!heat.Run(22,78,70) || heat.Run(23,78,70))throw new Exception("Thermal cooldown hysteresis");
  if(!heat.Run(24,52,74))throw new Exception("GPU threshold");
  heat.Reset();if(heat.Run(25,53,55))throw new Exception("Manual reset of hot state");
  VerifyRates();
  var schedule=new DailyControlSchedule();int pauses=0,resumes=0;
  var midnight=new DateTimeOffset(2000,1,11,0,0,0,TimeSpan.FromHours(8));
  if(DailyControlSchedule.IsQuiet(midnight.AddSeconds(-1)) || !DailyControlSchedule.IsQuiet(midnight) || !DailyControlSchedule.IsQuiet(midnight.AddHours(10).AddTicks(-1)) || DailyControlSchedule.IsQuiet(midnight.AddHours(10)))throw new Exception("Quiet-hour boundaries failed");
  if(!DailyControlSchedule.IsQuiet(midnight.ToUniversalTime()))throw new Exception("UTC+8 conversion failed");
  if(schedule.Check(midnight,true,()=>pauses++,()=>resumes++) || !schedule.Paused || pauses!=1)throw new Exception("Midnight release failed");
  schedule.Check(midnight.AddHours(2),false,()=>pauses++,()=>resumes++);
  if(pauses!=1 || resumes!=0)throw new Exception("Repeated night hardware action");
  if(!schedule.Check(midnight.AddHours(10),false,()=>pauses++,()=>resumes++) || schedule.Paused || resumes!=1)throw new Exception("Morning resume failed");
  schedule.Check(midnight,true,()=>pauses++,()=>resumes++);schedule.Cancel();
  schedule.Check(midnight.AddHours(10),false,()=>pauses++,()=>resumes++);if(resumes!=1)throw new Exception("Manual stop should cancel morning resume");
  var idleSchedule=new DailyControlSchedule();idleSchedule.Check(midnight,false,()=>pauses++,()=>resumes++);
  idleSchedule.Check(midnight.AddHours(10),false,()=>pauses++,()=>resumes++);if(resumes!=1)throw new Exception("Monitoring-only app unexpectedly resumed");
  schedule.Cancel();try {schedule.Check(midnight,true,()=>{throw new Exception("restore failure");},()=>resumes++);}catch{}
  if(schedule.Paused)throw new Exception("Failed restore incorrectly marked successful pause");
  Application.EnableVisualStyles();
  if(GpuTemperature.Parse(" 45\r\n61\n")!=61)throw new Exception("GPU parser failed");
  if(GpuTemperature.Parse("56.54")!=57 || GpuTemperature.Parse("61.00\r\n60\n62.01")!=63 ||
     GpuTemperature.Parse("105.00")!=105 || GpuTemperature.Parse("73.99")!=74)
      throw new Exception("Fractional GPU parser failed");
  foreach(string invalidGpu in new [] {"","N/A","0","106","45\nN/A","9.99","105.01","56,54","NaN","56.5 C","5e1"}) {
   bool rejectedGpu=false;try {GpuTemperature.Parse(invalidGpu);}catch(GpuTemperatureException) {rejectedGpu=true;}
   if(!rejectedGpu)throw new Exception("GPU parser accepted invalid temperature");
  }
  var gpuRetry=new GpuRecovery();
  gpuRetry.Fail(0,true);
  if(!gpuRetry.Waiting || !gpuRetry.ResumeRequested || gpuRetry.Due(9) || gpuRetry.NextAttempt!=10)throw new Exception("GPU retry setup failed");
  gpuRetry.Fail(10,false);if(gpuRetry.NextAttempt!=30 || !gpuRetry.ResumeRequested)throw new Exception("GPU intent lost after second failure");
  gpuRetry.Fail(30,false);if(gpuRetry.NextAttempt!=70)throw new Exception("GPU 40-second retry failed");
  gpuRetry.Fail(70,false);gpuRetry.Fail(130,false);if(gpuRetry.NextAttempt!=190)throw new Exception("GPU retry cap failed");
  if(gpuRetry.Healthy(189) || gpuRetry.Healthy(190) || gpuRetry.Healthy(190) || gpuRetry.Healthy(192) || !gpuRetry.Healthy(194))throw new Exception("GPU stable recovery gating failed");
  gpuRetry.Cancel();gpuRetry.Fail(200,false);
  if(gpuRetry.ResumeRequested || gpuRetry.Healthy(210) || gpuRetry.Healthy(212))throw new Exception("GPU monitor-only recovery failed");
  gpuRetry.Fail(214,false);if(gpuRetry.HealthyCount!=0 || gpuRetry.ResumeRequested)throw new Exception("GPU failure did not clear healthy streak");
  gpuRetry.Healthy(234);gpuRetry.Healthy(236);
  if(gpuRetry.Healthy(244) || gpuRetry.HealthyCount!=1)throw new Exception("GPU recovery accepted stale readings");
  gpuRetry.Cancel();if(gpuRetry.Waiting || gpuRetry.ResumeRequested || gpuRetry.Healthy(300))throw new Exception("GPU cancellation failed");
  Application.ThreadException+=(sender,error)=> {Console.Error.WriteLine(error.Exception);Environment.Exit(1);};
  var battery=new BatteryPause();int releases=0,powerResumes=0;
  if(battery.Check(false,true,()=>releases++,()=>powerResumes++) || !battery.Paused || !battery.ResumeRequested || releases!=1)throw new Exception("Battery release failed");
  battery.Check(false,false,()=>releases++,()=>powerResumes++);
  if(releases!=1 || powerResumes!=0)throw new Exception("Battery repeated hardware operation");
  if(!battery.Check(true,false,()=>releases++,()=>powerResumes++) || battery.Paused || powerResumes!=1)throw new Exception("AC resume failed");
  battery.Check(true,true,()=>releases++,()=>powerResumes++);if(powerResumes!=1)throw new Exception("Repeated AC resume");
  battery.Check(false,false,()=>releases++,()=>powerResumes++);
  battery.Check(true,false,()=>releases++,()=>powerResumes++);if(powerResumes!=1)throw new Exception("Monitor-only acquired control");
  battery.Check(false,true,()=>releases++,()=>powerResumes++);battery.CancelResume();
  battery.Check(true,false,()=>releases++,()=>powerResumes++);if(powerResumes!=1)throw new Exception("Manual cancellation lost");
  try {battery.Check(false,true,()=>{throw new Exception("restore failed");},()=>powerResumes++);}catch{}
  if(!battery.Paused || !battery.ResumeRequested)throw new Exception("Failed release lost intent");
  int priorReleases=releases;battery.Check(true,false,()=>releases++,()=>powerResumes++);
  if(releases!=priorReleases+1 || powerResumes!=2)throw new Exception("Release retry before resume failed");
  using(var pulse=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.AutoReset))
  using(var parentExit=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset))
  using(var stopEvent=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset))
  using(var arm=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset)) {
   // Reproduce pulse-consumed-before-arm: no new pulse is sent after this point.
   pulse.Set();if(!pulse.WaitOne(0))throw new Exception("Pulse setup failed");
   int signal=-1;
   var waiter=new System.Threading.Thread(()=>signal=Guard.WaitForActivity(false,pulse,parentExit,stopEvent,arm));
   waiter.IsBackground=true;waiter.Start();arm.Set();
   if(!waiter.Join(2000) || signal!=3)throw new Exception("Idle watchdog lost the arming wakeup");
   arm.Reset();stopEvent.Set();
   if(Guard.WaitForActivity(false,pulse,parentExit,stopEvent,arm)!=2)throw new Exception("Idle watchdog did not stop");
   stopEvent.Reset();parentExit.Set();
   if(Guard.WaitForActivity(false,pulse,parentExit,stopEvent,arm)!=1)throw new Exception("Idle watchdog missed parent exit");
  }
  var floor=new SamplingMinimum();var writes=new System.Collections.Generic.List<string>();
  Action<int,int> write=(fan,rpm)=>writes.Add(fan+":"+rpm);
  floor.Apply(0,1500,1600,write);if(writes.Count!=0)throw new Exception("Floor lowered a healthy fan");
  floor.Apply(1,1499,0,write);
  if(String.Join(",",writes)!="0:1500,1:1900" || !floor.Applied)throw new Exception("Sampling floor target failed");
  floor.Apply(3,0,0,write);if(writes.Count!=2)throw new Exception("Floor retry too frequent");
  floor.Apply(7,0,2000,write);if(writes.Count!=3 || writes[2]!="0:1500")throw new Exception("Independent floor retry failed");
  floor.Reset();if(floor.Applied)throw new Exception("Floor reset failed");
  try {floor.Apply(8,0,2000,(fan,rpm)=>{throw new Exception("write failure");});}catch{}
  floor.Apply(9,0,2000,write);if(writes.Count!=4)throw new Exception("Failed floor write suppressed retry");
  using(var form=new MainForm(true,true)) {
   // Exercise the real message loop and visibility without initializing hardware.
   typeof(MainForm).GetField("sessionStarted",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(form,true);
   using(var timer=new Timer {Interval=100}) {
    timer.Tick+=(s,e)=> {
     timer.Stop();
     if(form.Visible || form.ShowInTaskbar)throw new Exception("Background startup exposed window");
     typeof(MainForm).GetMethod("OpenWindow",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(form,null);
     if(!form.Visible || !form.ShowInTaskbar || form.WindowState!=FormWindowState.Normal)throw new Exception("Tray open failed");
     var flags=BindingFlags.NonPublic|BindingFlags.Instance;
     Action<string,object> set=(name,value)=>typeof(MainForm).GetField(name,flags).SetValue(form,value);
     Func<string,object> get=name=>typeof(MainForm).GetField(name,flags).GetValue(form);
     Action<Microsoft.Win32.PowerModes> power=mode=>typeof(MainForm).GetMethod("HandlePowerChange",flags).Invoke(form,new object[]{mode});
     Action checkPower=()=>typeof(MainForm).GetMethod("CheckPower",flags).Invoke(form,null);
     PowerLineStatus line=PowerLineStatus.Offline;form.ReadPowerStatus=()=>line;
     set("pendingAuto",true);
     typeof(MainForm).GetMethod("HandleSensorFailure",flags).Invoke(form,new object[]{new GpuTemperatureException("simulated GPU timeout")});
     var formGpuRetry=(GpuRecovery)get("gpuRecovery");
     if(!formGpuRetry.Waiting || !formGpuRetry.ResumeRequested || (bool)get("pendingAuto"))throw new Exception("GPU startup failure lost auto-enable intent");
     checkPower();
     if(formGpuRetry.Waiting || !((BatteryPause)get("battery")).ResumeRequested)throw new Exception("GPU retry was not transferred to battery pause");
     line=PowerLineStatus.Online;checkPower();
     typeof(MainForm).GetMethod("HandleSensorFailure",flags).Invoke(form,new object[]{new GpuTemperatureException("simulated repeat")});
     typeof(Button).GetMethod("OnClick",flags).Invoke(get("stop"),new object[]{EventArgs.Empty});
     if(formGpuRetry.Waiting || formGpuRetry.ResumeRequested || (bool)get("pendingAuto"))throw new Exception("Manual stop did not cancel GPU auto-enable");
     line=PowerLineStatus.Offline;
     set("pendingAuto",true);
     power(Microsoft.Win32.PowerModes.Suspend);power(Microsoft.Win32.PowerModes.Suspend);
     if(!(bool)get("suspended") || !(bool)get("resumeAfterSleep"))throw new Exception("Suspend lost startup intent");
     power(Microsoft.Win32.PowerModes.StatusChange);
     if(get("controller")!=null)throw new Exception("Suspend initialized hardware");
     power(Microsoft.Win32.PowerModes.Resume);
     var formBattery=(BatteryPause)get("battery");var pollTimer=(Timer)get("timer");
     if(!formBattery.Paused || !formBattery.ResumeRequested || pollTimer.Interval!=3600000 || get("controller")!=null || get("guard")!=null)throw new Exception("Battery wake did not stay power-only");
     typeof(Button).GetMethod("OnClick",flags).Invoke(get("stop"),new object[]{EventArgs.Empty});
     if(formBattery.ResumeRequested || (bool)get("pendingAuto"))throw new Exception("Battery cancellation failed before hardware initialization");
     line=PowerLineStatus.Online;checkPower();
     if((bool)get("pendingAuto") || pollTimer.Interval!=2000)throw new Exception("Monitor-only AC resume changed intent");
     line=PowerLineStatus.Offline;set("pendingAuto",true);checkPower();
     line=PowerLineStatus.Online;checkPower();
     if(!(bool)get("pendingAuto") || ((DataGridView)get("grid")).Enabled)throw new Exception("Pending AC startup did not lock configuration");
     set("pendingAuto",false);pollTimer.Stop();
     typeof(MainForm).GetMethod("HideWindow",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(form,null);
     if(form.Visible || form.ShowInTaskbar)throw new Exception("Tray hide failed");
     form.Close();
     if(form.IsDisposed || form.Visible || form.ShowInTaskbar)throw new Exception("Close did not keep app in tray");
     typeof(MainForm).GetMethod("OpenWindow",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(form,null);
     typeof(MainForm).GetField("busy",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(form,true);
     form.Close();
     if(form.IsDisposed || form.Visible)throw new Exception("Busy close did not hide window");
     typeof(MainForm).GetMethod("RequestExit",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(form,null);
     if(form.IsDisposed)throw new Exception("Exit did not wait for hardware read");
     typeof(MainForm).GetField("busy",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(form,false);
     typeof(MainForm).GetMethod("Poll",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(form,null);
     if(!form.IsDisposed)throw new Exception("Deferred exit did not complete");
    };
    using(var context=new TrayApplicationContext(form)) {
     if(context.MainForm!=null)throw new Exception("Tray startup assigned a visible main form");
     timer.Start();Application.Run(context);
    }
   }
  }
  using(var shutdownForm=new MainForm(true,true)) {
   var flags=BindingFlags.NonPublic|BindingFlags.Instance;
   typeof(MainForm).GetField("busy",flags).SetValue(shutdownForm,true);
   var closingArgs=new FormClosingEventArgs(CloseReason.WindowsShutDown,false);
   typeof(Form).GetMethod("OnFormClosing",flags).Invoke(shutdownForm,new object[]{closingArgs});
   if(closingArgs.Cancel)throw new Exception("Hardware read blocked Windows shutdown");
   typeof(MainForm).GetField("busy",flags).SetValue(shutdownForm,false);
   typeof(MainForm).GetMethod("RequestExit",flags).Invoke(shutdownForm,null);
  }
  File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"regression-test.txt"),"PASS: GPU valid/invalid parser, retry 10/20/40/60-second cap, preserved resume intent, three fresh consecutive snapshots, duplicate/gap/failure reset, monitor-only behavior, GPU retry transfer to battery pause, manual cancellation; watchdog pulse-before-arm wakeup, idle stop/parent exit; serialized suspend/wake, duplicate suspend, battery-only wake with no hardware initialization, hourly fallback, cancellation before hardware initialization, AC resume locking, deferred exit completion, Windows shutdown during read; battery release, repeated notifications, monitor-only resume, cancellation and failed-release retry; sampling floor 1500/1900, independent retry, failed-write retry/reset; quiet-hour boundaries and cancellation; CPU82/GPU74 rate-limited full speed and hysteresis, 148 to 2000 RPM/min, 30000 jitter and reversal iterations, critical cooling and auto-resume; 30s baseline, 60s ramp and gap reset; NVML field validation, timeout isolation, late-result rejection, fresh fallback, underspeed correction with no release, stall correction, overspeed tolerance, automatic handoff checks; rolling average and boost suppression; real tray message loop and open/hide/exit. No hardware writes.");
  return 0;
 }
}
