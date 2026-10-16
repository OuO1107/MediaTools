using System;
using System.Globalization;
using System.Text.Json;

namespace MediaTools.Modules.Scripting
{
    /// <summary>Python 脚本通过 stdout 回传的进度事件。</summary>
    public struct PythonProgress
    {
        public int Percent;
        public string Message;
    }

    /// <summary>
    /// 统一解析 Python 脚本的 <c>PROGRESS:{"percent": 5.3, "message": "..."}</c> 协议。
    ///
    /// 为什么统一：改造前 SorterService 与 ResolveConversionService 各有一份拷贝，
    /// 而且错误处理不一致（一个记日志、一个静默吞）。更要紧的是两者都用
    /// IndexOf/Substring 手抠 JSON，其中 end = LastIndexOf('"') 假设 message 是
    /// 最后一个字段 —— 脚本一改字段顺序就解析错，且没有任何地方会发现。
    ///
    /// 用 System.Text.Json 解析而不是手抠字符串：协议是脚本与 C# 之间的隐式契约，
    /// 手抠等于把这个契约变成了「字段顺序也算契约」。
    /// </summary>
    public static class PythonProgressParser
    {
        /// <summary>
        /// 解析一行（不含 <c>PROGRESS:</c> 前缀）。解析失败返回 false，不抛异常。
        ///
        /// 失败时调用方应把原始行写进日志 —— 这里是「唯一解析入口」，
        /// 但记日志需要调用方手里的 log 回调，所以原始行不由本方法输出。
        /// </summary>
        public static bool TryParse(string json, out PythonProgress progress)
        {
            progress = new PythonProgress();
            if (string.IsNullOrEmpty(json)) return false;

            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                {
                    JsonElement root = document.RootElement;
                    // 协议只认 JSON 对象。数组 / 裸数字等合法 JSON 但不是我们的协议，
                    // 一并按解析失败处理（让调用方把原始行记进日志，暴露脚本走样）。
                    if (root.ValueKind != JsonValueKind.Object) return false;

                    JsonElement percent;
                    if (root.TryGetProperty("percent", out percent))
                    {
                        // percent 历史上是**小数**（脚本里 round(x, 1)），
                        // 曾经用 int.TryParse 解析 "5.3" 直接失败 → Percent 恒为 0
                        // → 界面进度条从头到尾不动，但任务其实正常跑完了，极易误判成「卡死」。
                        // 走 JsonElement.TryGetDouble 后 "5.3" 与 "5" 都能正确解析，
                        // 这个坑不会再复现；字符串形式的数字也一并兼容。
                        progress.Percent = ReadPercent(percent);
                    }

                    JsonElement message;
                    if (root.TryGetProperty("message", out message)
                        && message.ValueKind == JsonValueKind.String)
                    {
                        progress.Message = message.GetString();
                    }

                    // 若将来给脚本输出加协议版本号（形如 {"v":1,"percent":...}），
                    // 应在这里校验版本并拒绝不认识的版本 —— 否则新老脚本的字段语义
                    // 差异会静默穿透到 UI。
                    return true;
                }
            }
            catch (JsonException)
            {
                // 解析失败不抛：这是外部脚本的输出，坏一行不该让整条流水线崩。
                return false;
            }
        }

        private static int ReadPercent(JsonElement element)
        {
            double value;
            if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value))
            {
                return (int)Math.Round(value);
            }
            if (element.ValueKind == JsonValueKind.String
                && double.TryParse(element.GetString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value))
            {
                return (int)Math.Round(value);
            }
            return 0;
        }
    }
}
