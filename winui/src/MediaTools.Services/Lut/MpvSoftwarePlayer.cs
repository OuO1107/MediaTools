#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

/// <summary>libmpv in-process software render host. mpv owns decode, audio and clock; no mpv.exe.</summary>
public sealed class MpvSoftwarePlayer : IAsyncDisposable
{
    private readonly Api _api; private readonly IntPtr _handle, _context; private readonly byte[] _buffer; private readonly GCHandle _bufferPin; private readonly int _width, _height; private bool _disposed;
    private MpvSoftwarePlayer(Api api, IntPtr handle, IntPtr context, int width, int height)
    { _api=api;_handle=handle;_context=context;_width=width;_height=height;_buffer=new byte[width*height*4];_bufferPin=GCHandle.Alloc(_buffer,GCHandleType.Pinned); }
    public static MpvSoftwarePlayer Open(string dllPath, string path, int width, int height, long positionMs, CancellationToken token)
    {
        var api=new Api(dllPath); IntPtr h=api.Create(); if(h==IntPtr.Zero) throw new InvalidDataException("mpv_create 失败");
        try { api.SetOption(h,"vo","libmpv");api.SetOption(h,"gpu-api","d3d11");api.SetOption(h,"hwdec","auto-copy");api.SetOption(h,"hwdec-codecs","hevc");api.SetOption(h,"keep-open","yes"); string? logPath=Environment.GetEnvironmentVariable("MEDIATOOLS_MPV_LOG"); if(!string.IsNullOrWhiteSpace(logPath)) api.SetOption(h,"log-file",Path.GetFullPath(logPath)); if(api.Initialize(h)<0) throw new InvalidDataException("mpv_initialize 失败");
            api.Command(h,"loadfile",path,"replace"); if(positionMs>0) api.Command(h,"seek",(positionMs/1000d).ToString(System.Globalization.CultureInfo.InvariantCulture),"absolute");
            using var type=new Utf8("sw"); var p=new Param[]{new(){Type=1,Data=type.Pointer},new(){Type=0,Data=IntPtr.Zero}}; IntPtr ctx=api.RenderCreate(h,p); if(ctx==IntPtr.Zero) throw new InvalidDataException("mpv_render_context_create 失败");
            return new MpvSoftwarePlayer(api,h,ctx,width,height);
        } catch { api.Destroy(h);api.Dispose();throw; }
    }
    public string HwdecCurrent=>_api.GetString(_handle,"hwdec-current")??"no"; public string VideoOutput=>_api.GetString(_handle,"current-vo")??"unknown";
    public long PositionMs=>(long)Math.Max(0,(_api.GetDouble(_handle,"time-pos")??0)*1000);
    public void Pause(bool value)=>_api.SetProperty(_handle,"pause",value?"yes":"no");
    public void Seek(long ms)=>_api.Command(_handle,"seek",(ms/1000d).ToString(System.Globalization.CultureInfo.InvariantCulture),"absolute");
    public bool Render()
    { _api.Pump(_handle); IntPtr sizeMem=Marshal.AllocHGlobal(sizeof(int)*2); Marshal.WriteInt32(sizeMem,_width); Marshal.WriteInt32(sizeMem+sizeof(int),_height); var size=new[]{_width,_height}; using var fmt=new Utf8("rgba"); IntPtr stride=Marshal.AllocHGlobal(sizeof(int));try{Marshal.WriteInt32(stride,_width*4);var p=new Param[]{new(){Type=17,Data=sizeMem},new(){Type=18,Data=fmt.Pointer},new(){Type=19,Data=stride},new(){Type=20,Data=_bufferPin.AddrOfPinnedObject()},new(){Type=0,Data=IntPtr.Zero}};return _api.Render(_context,p)>=0;}finally{Marshal.FreeHGlobal(stride);Marshal.FreeHGlobal(sizeMem);} }
    public byte[] CopyPixels() => CopyPixels(null);
    public byte[] CopyPixels(LutBufferPool? pool)
    {
        byte[] pixels = pool?.Rent(_buffer.Length) ?? new byte[_buffer.Length];
        try
        {
            Buffer.BlockCopy(_buffer, 0, pixels, 0, pixels.Length);
            return pixels;
        }
        catch
        {
            pool?.Return(pixels);
            throw;
        }
    }
    private static IntPtr Pin(int[] value)=>IntPtr.Zero;
    public ValueTask DisposeAsync(){if(_disposed)return ValueTask.CompletedTask;_disposed=true;_api.RenderFree(_context);_bufferPin.Free();_api.Destroy(_handle);_api.Dispose();return ValueTask.CompletedTask;}
    private sealed class Utf8:IDisposable{public readonly IntPtr Pointer;public Utf8(string s)=>Pointer=Marshal.StringToCoTaskMemUTF8(s);public void Dispose()=>Marshal.FreeCoTaskMem(Pointer);}
    [StructLayout(LayoutKind.Sequential)] private struct Param{public int Type;public IntPtr Data;}
    private sealed class Api:IDisposable
    {
      private readonly IntPtr _dll;private readonly CreateFn _create;private readonly DestroyFn _destroy;private readonly SetOptFn _setOpt;private readonly InitFn _init;private readonly CmdFn _cmd;private readonly SetPropFn _setProp;private readonly GetStrFn _getStr;private readonly FreeFn _free;private readonly GetDoubleFn _getDouble;private readonly WaitFn _wait;private readonly RenderCreateFn _renderCreate;private readonly RenderFn _render;private readonly RenderFreeFn _renderFree;
      [UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate IntPtr CreateFn();[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate void DestroyFn(IntPtr h);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int SetOptFn(IntPtr h,IntPtr n,IntPtr v);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int InitFn(IntPtr h);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int CmdFn(IntPtr h,IntPtr[] args);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int SetPropFn(IntPtr h,IntPtr n,IntPtr v);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate IntPtr GetStrFn(IntPtr h,IntPtr n);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate void FreeFn(IntPtr p);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int GetDoubleFn(IntPtr h,IntPtr n,int format,out double value);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate IntPtr WaitFn(IntPtr h,double timeout);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int RenderCreateFn(out IntPtr ctx,IntPtr h,IntPtr p);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int RenderFn(IntPtr ctx,IntPtr p);[UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate void RenderFreeFn(IntPtr ctx);
      private static T F<T>(IntPtr d,string n)=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(d,n));
      public Api(string path){_dll=NativeLibrary.Load(Path.GetFullPath(path));_create=F<CreateFn>(_dll,"mpv_create");_destroy=F<DestroyFn>(_dll,"mpv_destroy");_setOpt=F<SetOptFn>(_dll,"mpv_set_option_string");_init=F<InitFn>(_dll,"mpv_initialize");_cmd=F<CmdFn>(_dll,"mpv_command");_setProp=F<SetPropFn>(_dll,"mpv_set_property_string");_getStr=F<GetStrFn>(_dll,"mpv_get_property_string");_free=F<FreeFn>(_dll,"mpv_free");_getDouble=F<GetDoubleFn>(_dll,"mpv_get_property");_wait=F<WaitFn>(_dll,"mpv_wait_event");_renderCreate=F<RenderCreateFn>(_dll,"mpv_render_context_create");_render=F<RenderFn>(_dll,"mpv_render_context_render");_renderFree=F<RenderFreeFn>(_dll,"mpv_render_context_free");}
      private static Utf8 S(string s)=>new(s);public IntPtr Create()=>_create();public void Destroy(IntPtr h)=>_destroy(h);public int Initialize(IntPtr h)=>_init(h);
      public void SetOption(IntPtr h,string n,string v){using var a=S(n);using var b=S(v);int result=_setOpt(h,a.Pointer,b.Pointer);if(result<0)throw new InvalidDataException($"mpv_set_option {n}={v} 失败，错误码 {result}");}public void SetProperty(IntPtr h,string n,string v){using var a=S(n);using var b=S(v);_setProp(h,a.Pointer,b.Pointer);}
      public void Command(IntPtr h,params string[] values){var a=new IntPtr[values.Length+1];var u=new List<Utf8>();try{for(int i=0;i<values.Length;i++){u.Add(S(values[i]));a[i]=u[i].Pointer;}_cmd(h,a);}finally{foreach(var x in u)x.Dispose();}}
      public string? GetString(IntPtr h,string n){using var a=S(n);IntPtr p=_getStr(h,a.Pointer);if(p==IntPtr.Zero)return null;try{return Marshal.PtrToStringUTF8(p);}finally{_free(p);}}public double? GetDouble(IntPtr h,string n){using var a=S(n);return _getDouble(h,a.Pointer,5,out var v)<0?null:v;}public void Pump(IntPtr h){_wait(h,0);}
      public IntPtr RenderCreate(IntPtr h,Param[] p){var mem=Params(p);try{return _renderCreate(out var ctx,h,mem)<0?IntPtr.Zero:ctx;}finally{Marshal.FreeHGlobal(mem);}}public int Render(IntPtr c,Param[] p){var mem=Params(p);try{return _render(c,mem);}finally{Marshal.FreeHGlobal(mem);}}public void RenderFree(IntPtr c)=>_renderFree(c);
      private static IntPtr Params(Param[] p){int z=Marshal.SizeOf<Param>();IntPtr m=Marshal.AllocHGlobal(z*p.Length);for(int i=0;i<p.Length;i++)Marshal.StructureToPtr(p[i],m+i*z,false);return m;}public void Dispose()=>NativeLibrary.Free(_dll);
    }
}
