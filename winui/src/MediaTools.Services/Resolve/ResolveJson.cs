#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Services.Native;

namespace MediaTools.Modules.Resolve
{
    internal static class ResolveNative
    {
        internal static NativeResponse<TResp> Invoke<TResp>(string operation, object payload) where TResp : class
            => NativeBackendHost.Execute<object, TResp>(operation, payload);

        internal static NativeResponse<TResp> InvokeProgress<TResp, TProgress>(
            string operation, object payload, Action<TProgress> report, Func<bool>? isCancelled) where TResp : class
        {
            Func<int>? cancel = isCancelled is null ? null : () => isCancelled() ? 1 : 0;
            return NativeBackendHost.ExecuteWithProgress<object, TResp, TProgress>(operation, payload, report, cancel);
        }

        internal static TResp Execute<TResp>(string operation, object payload) where TResp : class
        {
            NativeResponse<TResp> response = Invoke<TResp>(operation, payload);
            EnsureSuccess(response);
            return response.Payload!;
        }

        internal static void EnsureSuccess<TResp>(NativeResponse<TResp> response, bool mapFailure = true) where TResp : class
        {
            if (response.Success) return;
            if (response.Cancelled) throw new OperationCanceledException();
            if (response.TimedOut) throw new TimeoutException("操作超时。");
            string error = response.Error ?? "原生后端调用失败。";
            if (!mapFailure) throw new InvalidOperationException(error);
            throw MapFailure(error);
        }

        internal static Exception MapFailure(string error)
        {
            int separator = error.IndexOf('|');
            string kind = separator > 0 ? error[..separator] : string.Empty;
            string message = separator > 0 ? error[(separator + 1)..] : error;
            return kind switch
            {
                "ARG" => new ArgumentException(message),
                "INVALIDDATA" => new InvalidDataException(message),
                "NOTFOUND" => message.StartsWith("草稿目录不存在", StringComparison.Ordinal)
                    ? new DirectoryNotFoundException(message) : new FileNotFoundException(message),
                "IO" => new IOException(message),
                "OVERFLOW" => new OverflowException(message),
                "JSON" => new InvalidDataException(message),
                _ => new InvalidOperationException(message)
            };
        }
    }
}
