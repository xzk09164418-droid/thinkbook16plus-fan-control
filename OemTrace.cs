using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace ThinkBookFanCurve {
    // Native Windows x64 layouts from evntrace.h and evntcons.h. No driver files,
    // persistent collectors or on-disk trace logs are required.
    internal static class OemTrace {
        static readonly Guid Provider=new Guid("7B226F2A-5012-4D8B-9139-A98307943BA5");
        static readonly Guid SessionGuid=new Guid("310ddfeb-f14c-4135-b8be-81758d5debf3");
        const string Name="ThinkBookFanCurve.21LE.DttTemperatures";
        const string LockName=@"Global\ThinkBookFanCurve.21LE.DttTemperatures.Owner";
        const int PropertyBytes=4224;
        const uint RealTime=0x100,EventRecordMode=0x10000000,TracedGuid=0x20000;
        const uint Stop=1,Query=0;
        const uint RawTimestamp=0x1000;
        internal static bool Silent(long now,long last,long frequency) {
            return frequency>0 && (now<last || (now-last)/(double)frequency>=90);
        }

        [StructLayout(LayoutKind.Explicit,Size=PropertyBytes)]
        struct Properties {
            [FieldOffset(0)] internal uint Bytes;
            [FieldOffset(24)] internal Guid Session;
            [FieldOffset(40)] internal uint Clock;
            [FieldOffset(44)] internal uint Flags;
            [FieldOffset(48)] internal uint BufferKb;
            [FieldOffset(52)] internal uint MinBuffers;
            [FieldOffset(56)] internal uint MaxBuffers;
            [FieldOffset(64)] internal uint Mode;
            [FieldOffset(68)] internal uint FlushSeconds;
            [FieldOffset(112)] internal uint FileOffset;
            [FieldOffset(116)] internal uint LoggerOffset;
        }
        [StructLayout(LayoutKind.Explicit,Size=448)]
        struct LogFile {
            [FieldOffset(8)] internal IntPtr LoggerName;
            [FieldOffset(28)] internal uint Mode;
            [FieldOffset(424)] internal IntPtr Handler;
        }
        [StructLayout(LayoutKind.Explicit,Size=112)]
        struct Record {
            [FieldOffset(16)] internal long Stamp;
            [FieldOffset(24)] internal Guid Source;
            [FieldOffset(40)] internal ushort Id;
            [FieldOffset(42)] internal byte Version;
            [FieldOffset(86)] internal ushort Length;
            [FieldOffset(96)] internal IntPtr Data;
        }
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate void RecordHandler(ref Record record);

        [DllImport("advapi32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
        static extern uint StartTraceW(out ulong handle,string name,ref Properties props);
        [DllImport("advapi32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
        static extern uint ControlTraceW(ulong handle,string name,ref Properties props,uint code);
        [DllImport("advapi32.dll",ExactSpelling=true)]
        static extern uint EnableTraceEx2(ulong handle,ref Guid id,uint control,byte level,
            ulong any,ulong all,uint timeout,IntPtr parameters);
        [DllImport("advapi32.dll",ExactSpelling=true,SetLastError=true)]
        static extern ulong OpenTraceW(ref LogFile log);
        [DllImport("advapi32.dll",ExactSpelling=true)]
        static extern uint ProcessTrace(ref ulong handle,uint count,IntPtr from,IntPtr to);
        [DllImport("advapi32.dll",ExactSpelling=true)]
        static extern uint CloseTrace(ulong handle);

        static Properties NewProperties() {
            return new Properties {Bytes=PropertyBytes,LoggerOffset=120,FileOffset=2172};
        }
        static bool Enter(Mutex gate) {
            try {return gate.WaitOne(0);}catch(AbandonedMutexException){return true;}
        }
        // Only a session with our own name, GUID and real-time mode can be
        // recovered. The owner mutex is held for the lifetime of the consumer.
        static void StopOrphanLocked() {
            var previous=NewProperties();
            if(ControlTraceW(0,Name,ref previous,Query)==0 && previous.Session==SessionGuid &&
                (previous.Mode&RealTime)!=0) {
                var buffer=NewProperties();
                ControlTraceW(0,Name,ref buffer,Stop);
            }
        }
        internal static void CleanAfterExit() {
            try {
                if(IntPtr.Size!=8)return;
                using(var gate=new Mutex(false,LockName)) {
                    if(!Enter(gate))return;
                    try {StopOrphanLocked();} finally {gate.ReleaseMutex();}
                }
            } catch { /* Optional telemetry cannot block firmware recovery. */ }
        }
        internal static void Listen(BoardCache cache,WaitHandle stop) {
            if(IntPtr.Size!=8){cache.Status("DTT 需要 x64");return;}
            using(var gate=new Mutex(false,LockName)) {
                if(!Enter(gate)){cache.Status("DTT 订阅忙，稍后重试");return;}
                try {Run(cache,stop);}finally{gate.ReleaseMutex();}
            }
        }
        static void Run(BoardCache cache,WaitHandle stop) {
            var properties=NewProperties();
            properties.FileOffset=0;
            properties.Session=SessionGuid;
            properties.Clock=1;
            properties.Flags=TracedGuid;
            properties.Mode=RealTime;
            properties.BufferKb=16;
            properties.MinBuffers=4;
            properties.MaxBuffers=12;
            properties.FlushSeconds=1;
            if(stop.WaitOne(0))return;
            StopOrphanLocked();
            ulong session;
            uint status=StartTraceW(out session,Name,ref properties);
            if(status!=0){cache.Status("DTT 订阅不可用 ("+status+")");return;}
            IntPtr logger=IntPtr.Zero;
            ulong consumer=UInt64.MaxValue;
            long lastGood=Stopwatch.GetTimestamp();
            RecordHandler callback=delegate(ref Record r) {
                try {
                    if(r.Source!=Provider || r.Id!=4 || r.Version!=0 ||
                       r.Data==IntPtr.Zero || r.Length<12 || r.Length>512)return;
                    byte[] payload=new byte[r.Length];
                    Marshal.Copy(r.Data,payload,0,payload.Length);
                    // This session uses QPC. Compare raw event time to QPC, not UTC,
                    // so clock synchronisation cannot make every sensor look stale.
                    long current=Stopwatch.GetTimestamp();
                    if(cache.Accept(payload,r.Stamp,current,cache.Now,Stopwatch.Frequency))
                        Interlocked.Exchange(ref lastGood,current);
                } catch { /* Never throw across the native callback. */ }
            };
            Thread reader=null;
            try {
                Guid id=Provider;
                status=EnableTraceEx2(session,ref id,1,5,0,0,1500,IntPtr.Zero);
                if(status!=0){cache.Status("DTT 提供程序不可用 ("+status+")");return;}
                logger=Marshal.StringToHGlobalUni(Name);
                var log=new LogFile {LoggerName=logger,Mode=RealTime|EventRecordMode|RawTimestamp,
                    Handler=Marshal.GetFunctionPointerForDelegate(callback)};
                consumer=OpenTraceW(ref log);
                if(consumer==UInt64.MaxValue) {
                    cache.Status("DTT 事件不可用 ("+Marshal.GetLastWin32Error()+")");return;
                }
                cache.Status("Intel DTT · 等待温度事件");
                ulong local=consumer;
                reader=new Thread((ThreadStart)delegate {
                    try {
                        ulong handle=local;
                        uint result=ProcessTrace(ref handle,1,IntPtr.Zero,IntPtr.Zero);
                        cache.Status("DTT 订阅已结束 ("+result+")");
                    } catch {cache.Status("DTT 订阅已中断");}
                    finally {GC.KeepAlive(callback);}
                }){IsBackground=true,Name="FanCurve temperature events"};
                reader.Start();
                while(!stop.WaitOne(500) && reader.IsAlive) {
                    if(cache.PublicComplete)break;
                    if(Silent(Stopwatch.GetTimestamp(),Interlocked.Read(ref lastGood),Stopwatch.Frequency)) {
                        cache.Status("DTT 暂无新温度，正在重新订阅");
                        Files.Log("DTT_RECONNECT: no valid temperature event for 90 seconds");
                        break;
                    }
                }
            } finally {
                var release=NewProperties();
                ControlTraceW(session,null,ref release,Stop);
                if(consumer!=UInt64.MaxValue)CloseTrace(consumer);
                if(reader!=null && reader.IsAlive)reader.Join(2500);
                if(logger!=IntPtr.Zero)Marshal.FreeHGlobal(logger);
                GC.KeepAlive(callback);
            }
        }
    }
}
