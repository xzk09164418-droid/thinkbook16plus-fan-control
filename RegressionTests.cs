using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using ThinkBookFanCurve;
static class RegressionTests {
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
 static void VerifyReadOnlyPipe() {
  foreach(var data in new[]{new byte[]{48,13,10},new byte[]{239,187,191,48,13,10}}) {
   using(var r=IpfReader.RequestReader(new MemoryStream(data)))
    if(r.ReadLine()!="0")throw new Exception("Reader did not accept initial sequence");
  }
  var cache=new BoardCache();
  using(var stop=new System.Threading.ManualResetEvent(false)) {
   var worker=new System.Threading.Thread(()=>BoardMonitor.ReadPublic(cache,stop)){IsBackground=true};
   worker.Start();
   try {
    if(!worker.Join(8000))throw new Exception("Reader timeout");
    var data=cache.Capture();
    if(data.PublicCount!=13 || data.Values[1]!=53 || data.Values[2]!=39 || data.Values[3]!=62)
     throw new Exception("Sensor pipe expected 13 readings after sequence rejection, got "+data.PublicCount);
   } finally {stop.Set();worker.Join(2000);}
  }
  Console.WriteLine("PASS: isolated sensor pipe, sequence check and reader shutdown.");
 }
 [STAThread] static int Main(string[] args) {
  if(args.Length==1 && args[0]=="--ipf-reader") {
   using(var input=IpfReader.RequestReader(Console.OpenStandardInput()))
   using(var output=IpfReader.ResponseWriter(Console.OpenStandardOutput())) {
    if(input.ReadLine()!="0")return 2;
    output.WriteLine("0,3262,3122,3352,3122,3212,3252,3142,3142,3310,3372,3382,3372,3222");
    if(input.ReadLine()!="1")return 3;
    output.WriteLine("0,3442,3442,3442,,,,,,,,,,");
    return 0;
   }
  }
  if(File.Exists(Files.Marker))throw new Exception("Run tests in an isolated directory; production recovery marker exists.");
  int result=(int)typeof(MainForm).Assembly.GetType("ThinkBookFanCurve.Program").GetMethod("Main",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{new string[]{"--self-test"}});
  if(result!=0)throw new Exception("Temperature test failed: "+result);
  var monitor=new RpmDeviationMonitor();
  Func<double,double,int,int,bool> observe=(now,age,fan1,fan2)=>monitor.Observe(now,age,3500,3800,fan1,fan2);
  SensorTests.Run();VerifyReadOnlyPipe();VerifyGuardStartup();VerifySensors();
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
  File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"regression-test.txt"),
    "PASS: sensor validation, retry and timeout isolation, four group migration, hysteresis and dual-fan arbitration, override isolation, timed transitions, clock changes, manual cancellation, watchdog, power changes, critical handoff, observation-only mode changes, per-fan recovery, tray lifecycle. No hardware writes.");
  return 0;
 }
}
