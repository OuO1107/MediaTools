using System.Runtime.CompilerServices;
using MediaTools.Services.Native;

// 兼容已引用 MediaTools.Services 的 v2 客户端。
[assembly: TypeForwardedTo(typeof(NativeBackendHost))]
[assembly: TypeForwardedTo(typeof(NativeResponse<>))]
[assembly: TypeForwardedTo(typeof(NativeBatch<>))]
[assembly: TypeForwardedTo(typeof(NativeItem<>))]
