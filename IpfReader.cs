using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ThinkBookFanCurve {
    // Intel's public IPF client v1 and application v4, packed x64 ABI.
    // Runs only in a dedicated copy of this executable. No Lenovo WMI,
    // controller state, driver settings or telemetry consent are touched.
    internal static class IpfReader {
        const int ClientBytes=156,ApplicationBytes=192;
        const int GetTemperature=14,TemperatureData=6;
        const int Unsupported=1000,NeedsSpace=1300,NullArgument=2300;
        sealed class Binding {
            internal ulong Participant,Domain;
        }
        [StructLayout(LayoutKind.Sequential,Pack=1)]
        struct Data {
            internal int Kind;
            internal IntPtr Buffer;
            internal uint Capacity,Used;
        }
        delegate int InterfaceCall(IntPtr data);
        delegate int Init();
        delegate void Exit();
        delegate ulong Create(IntPtr info);
        delegate int Connect(ulong session);
        delegate void Close(ulong session);
        delegate int AppCreate(IntPtr table,ulong handle,IntPtr output,IntPtr info,int state);
        delegate int AppCall(ulong app);
        delegate int AppIntro(ulong app,IntPtr text);
        delegate int AddParticipant(ulong app,ulong p,IntPtr info,int enabled);
        delegate int DropParticipant(ulong app,ulong p);
        delegate int AddDomain(ulong app,ulong p,ulong d,IntPtr info,int enabled);
        delegate int DropDomain(ulong app,ulong p,ulong d);
        delegate int Receive(ulong app,ulong p,ulong d,IntPtr data,IntPtr id);
        delegate int Primitive(ulong service,ulong p,ulong d,ref Data request,ref Data result,int operation,byte instance);

        static readonly object sync=new object();
        static readonly Dictionary<ulong,string> names=new Dictionary<ulong,string>();
        static readonly Binding[] bindings=new Binding[BoardFrame.Count];
        static Primitive read;
        static ulong service;
        static bool suspended;
        // The SDK may call these from other threads throughout the session.
        static readonly Delegate[] callbacks={
            new AppCreate(Attach),new AppCall(Detach),new AppCall(Suspend),new AppCall(Resume),
            new InterfaceCall(p=>Text(p,"0.4.2")),null,
            new AppIntro((app,p)=>Text(p,"FanCurve read-only sensor monitor")),
            new InterfaceCall(p=>Text(p,"FanCurve read-only board temperatures")),
            new InterfaceCall(p=>Text(p,"FanCurveReader")),null,
            new AddParticipant(Found),new DropParticipant(Lost),new AddDomain(Bind),new DropDomain(Unbind),
            new Receive((app,p,d,data,id)=>0)
        };
        static int Text(IntPtr ptr,string message) {
            if(ptr==IntPtr.Zero)return NullArgument;
            try {
                var data=(Data)Marshal.PtrToStructure(ptr,typeof(Data));
                var bytes=Encoding.ASCII.GetBytes(message+"\0");
                data.Kind=8;data.Used=(uint)bytes.Length;
                Marshal.StructureToPtr(data,ptr,false);
                if(data.Buffer==IntPtr.Zero || data.Capacity<data.Used)return NeedsSpace;
                Marshal.Copy(bytes,0,data.Buffer,bytes.Length);
                return 0;
            } catch {return Unsupported;}
        }
        static int Attach(IntPtr table,ulong handle,IntPtr output,IntPtr info,int state) {
            try {
                if(output==IntPtr.Zero || !Valid(table,0,4,ApplicationBytes))return Unsupported;
                lock(sync) {
                    // Slot 2 in the eight ESIF services is the primitive function.
                    read=Function<Primitive>(Marshal.ReadIntPtr(table,8+(15+2)*8));
                    service=handle;suspended=state!=1;
                    Marshal.WriteInt64(output,1);
                }
                return 0;
            } catch {return Unsupported;}
        }
        static int Detach(ulong app) {
            lock(sync){read=null;names.Clear();Array.Clear(bindings,0,bindings.Length);}
            return 0;
        }
        static int Suspend(ulong app){lock(sync)suspended=true;return 0;}
        static int Resume(ulong app){lock(sync)suspended=false;return 0;}
        static int Found(ulong app,ulong part,IntPtr info,int enabled) {
            try {
                Lost(app,part);
                if(enabled!=1 || info==IntPtr.Zero || Marshal.ReadByte(info)!=5)return 0;
                // Participant header + two packed EsifData GUID fields.
                var data=(Data)Marshal.PtrToStructure(IntPtr.Add(info,44),typeof(Data));
                if(data.Kind!=8 || data.Buffer==IntPtr.Zero || data.Used<2 || data.Used>64 ||
                    data.Used>data.Capacity || Marshal.ReadByte(data.Buffer,(int)data.Used-1)!=0)return 0;
                string name=Marshal.PtrToStringAnsi(data.Buffer,(int)data.Used-1);
                if(Array.IndexOf(BoardFrame.Names,name)>0)lock(sync)names[part]=name;
                return 0;
            } catch {return Unsupported;}
        }
        static int Lost(ulong app,ulong part) {
            lock(sync) {
                names.Remove(part);
                for(int i=1;i<bindings.Length;i++)if(bindings[i]!=null && bindings[i].Participant==part)bindings[i]=null;
            }
            return 0;
        }
        internal static int Sensor(string name,int kind) {
            if(name=="TCPU")return kind==9?10:kind==0?11:kind==1?12:-1;
            int i=Array.IndexOf(BoardFrame.Names,name);
            if((i>=1 && i<=6 && kind==14) || ((i==7 || i==8) && kind==8) ||
                (i==9 && kind==7) || (i==13 && kind==44))return i;
            return -1;
        }
        static int Bind(ulong app,ulong part,ulong domain,IntPtr info,int enabled) {
            try {
                Unbind(app,part,domain);
                if(enabled!=1 || info==IntPtr.Zero || Marshal.ReadByte(info)!=1)return 0;
                lock(sync) {
                    string name;
                    if(!names.TryGetValue(part,out name))return 0;
                    int id=Sensor(name,Marshal.ReadInt32(info,64));
                    if(id>0)bindings[id]=new Binding{Participant=part,Domain=domain};
                }
                return 0;
            } catch {return Unsupported;}
        }
        static int Unbind(ulong app,ulong part,ulong domain) {
            lock(sync)for(int i=1;i<bindings.Length;i++) {
                var b=bindings[i];
                if(b!=null && b.Participant==part && b.Domain==domain)bindings[i]=null;
            }
            return 0;
        }
        static int? Temperature(int index,IntPtr value) {
            Binding sensor;
            Primitive query;
            ulong handle;
            lock(sync) {
                query=read;handle=service;sensor=bindings[index];
                if(suspended || sensor==null || query==null)return null;
            }
            var request=new Data{Kind=24}; // ESIF_DATA_VOID
            var result=new Data{Kind=TemperatureData,Buffer=value,Capacity=4};
            Marshal.WriteInt32(value,0);
            int status=query(handle,sensor.Participant,sensor.Domain,ref request,ref result,GetTemperature,255);
            if(status!=0 || result.Kind!=TemperatureData || result.Buffer!=value || result.Used!=4)return null;
            lock(sync)if(suspended || sensor!=bindings[index] || read!=query)return null;
            return Marshal.ReadInt32(value);
        }

        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool SetDefaultDllDirectories(uint flags);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern IntPtr AddDllDirectory(string path);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern IntPtr LoadLibraryExW(string path,IntPtr file,uint flags);
        [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Ansi)]
        static extern IntPtr GetProcAddress(IntPtr module,string symbol);

        // Restrict this child to the installed IPF package and System32.
        // Never load an adjacent DLL, user profile path or PATH search result.
        static string DriverDirectory() {
            const string key=@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\ipfsvc";
            string image=Registry.GetValue(key,"ImagePath",null) as string;
            if(String.IsNullOrWhiteSpace(image))return null;
            image=image.Trim().Trim('"');
            string root=Path.Combine(Environment.SystemDirectory,@"DriverStore\FileRepository");
            if(!String.Equals(Path.GetFileName(image),"ipf_uf.exe",StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(image,Path.GetFullPath(image),StringComparison.OrdinalIgnoreCase))return null;
            string dir=Path.GetDirectoryName(image);
            if(!String.Equals(Path.GetDirectoryName(dir),root,StringComparison.OrdinalIgnoreCase) ||
                !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(dir),@"^ipf_cpu\.inf_amd64_[0-9a-fA-F]{16}$"))
                return null;
            foreach(var path in new[]{root,dir,image,Path.Combine(dir,"ipfcore.dll"),Path.Combine(dir,"ipfipc.dll")})
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return null;
            return dir;
        }
        static T Function<T>(IntPtr ptr) where T:class {
            if(ptr==IntPtr.Zero)throw new InvalidDataException("Incomplete IPF interface");
            return (T)(object)Marshal.GetDelegateForFunctionPointer(ptr,typeof(T));
        }
        static T Entry<T>(IntPtr api,int index) where T:class {
            return Function<T>(Marshal.ReadIntPtr(api,68+index*8));
        }
        static IntPtr Table(int type,short version,short bytes) {
            IntPtr data=Marshal.AllocHGlobal(bytes);
            Marshal.Copy(new byte[bytes],0,data,bytes);
            Marshal.WriteInt32(data,type);Marshal.WriteInt16(data,4,version);Marshal.WriteInt16(data,6,bytes);
            return data;
        }
        static bool Valid(IntPtr p,int kind,int version,int size) {
            return p!=IntPtr.Zero && Marshal.ReadInt32(p)==kind && Marshal.ReadInt16(p,4)==version &&
                Marshal.ReadInt16(p,6)==size;
        }
        // Framework Process.StandardInput may emit a UTF-8 preamble when
        // the launching console uses code page 65001. A hidden child can
        // have a different default code page. The payload is always ASCII.
        internal static StreamReader RequestReader(Stream stream) {
            return new StreamReader(stream,Encoding.ASCII,true);
        }
        internal static StreamWriter ResponseWriter(Stream stream) {
            return new StreamWriter(stream,Encoding.ASCII){AutoFlush=true};
        }
        static int Serve(IntPtr value) {
            using(var input=RequestReader(Console.OpenStandardInput()))
            using(var output=ResponseWriter(Console.OpenStandardOutput())) {
                int attempts=0;
                string line;
                while((line=input.ReadLine())!=null) {
                    int sequence;
                    if(!int.TryParse(line,NumberStyles.None,CultureInfo.InvariantCulture,out sequence))return 15;
                    var response=new StringBuilder(line);
                    int received=0;
                    for(int i=1;i<bindings.Length;i++) {
                        response.Append(',');
                        if(i>3 && sequence%15!=0)continue;
                        int? raw=Temperature(i,value);
                        if(raw.HasValue) {
                            response.Append(raw.Value.ToString(CultureInfo.InvariantCulture));
                            if(i<=3)received++;
                        }
                    }
                    output.WriteLine(response.ToString());
                    attempts=received==0?attempts+1:0;
                    if(attempts>=4)return 16;
                }
            }
            return 0;
        }
        static int Open(IntPtr module,IntPtr api,IntPtr app,IntPtr value) {
            byte[] sdk=Encoding.ASCII.GetBytes("1.0.11402\0");
            Marshal.Copy(sdk,0,IntPtr.Add(api,48),sdk.Length);
            var get=Function<InterfaceCall>(GetProcAddress(module,"GetIpfInterface"));
            if(get(api)!=0 || !Valid(api,7,1,ClientBytes))return 10;
            for(int i=0;i<callbacks.Length;i++)if(callbacks[i]!=null)
                Marshal.WriteIntPtr(app,8+8*i,Marshal.GetFunctionPointerForDelegate(callbacks[i]));
            var init=Entry<Init>(api,0);var exit=Entry<Exit>(api,1);var set=Entry<InterfaceCall>(api,2);
            var create=Entry<Create>(api,3);var destroy=Entry<Close>(api,4);
            var connect=Entry<Connect>(api,5);var disconnect=Entry<Close>(api,6);
            if(init()!=0)return 11;
            try {
                if(set(app)!=0)return 12;
                // A null session descriptor selects Intel's default public role.
                ulong handle=create(IntPtr.Zero);
                if(handle==0 || handle==UInt64.MaxValue)return 13;
                try {
                    if(connect(handle)!=0)return 14;
                    try {return Serve(value);}
                    finally {disconnect(handle);}
                } finally {destroy(handle);}
            } finally {exit();GC.KeepAlive(callbacks);}
        }
        internal static int MainReader() {
            try {
                if(IntPtr.Size!=8 || Marshal.SizeOf(typeof(Data))!=20 ||
                    !Console.IsInputRedirected || !Console.IsOutputRedirected)return 2;
                string dir=DriverDirectory();
                if(dir==null)return 3;
                const uint system=0x800,registered=0x400,dllDir=0x100;
                if(!SetDefaultDllDirectories(system|registered) || AddDllDirectory(dir)==IntPtr.Zero)return 4;
                var module=LoadLibraryExW(Path.Combine(dir,"ipfcore.dll"),IntPtr.Zero,system|dllDir);
                if(module==IntPtr.Zero)return 5;
                var api=Table(7,1,ClientBytes);var app=Table(0,4,ApplicationBytes);
                var value=Marshal.AllocHGlobal(4);
                try {return Open(module,api,app,value);}
                finally {Marshal.FreeHGlobal(value);Marshal.FreeHGlobal(app);Marshal.FreeHGlobal(api);}
            } catch {return 6;}
        }
    }
}
