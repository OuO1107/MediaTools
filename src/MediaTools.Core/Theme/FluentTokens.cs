using System.Windows;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：令牌读取（C# 侧）—— 读轨 A 的 Thickness / double 令牌。
    // 取不到时回落 fallback 而不是抛异常：与 ApplyStyle 的「样式缺失要抛」不同，
    // 那是设计期契约，而这里的 fallback 让「令牌还没挂上」也能跑起来。

    public static partial class Fluent
    {
        /// <summary>
        /// 读轨 A 的 <see cref="Thickness"/> 令牌（如 <c>Padding.Page</c>）。
        ///
        /// <b>为什么需要它</b>：改造前 C# 侧完全绕开了令牌 —— 四个 View 各自写
        /// <c>new Thickness(0, 0, 24, 32)</c>，而 Tokens.xaml 里的 <c>Padding.Page</c>
        /// 写的是另一个值，于是「令牌是唯一来源」这句话只对 XAML 部分成立。
        /// 有了这个入口，C# 与 XAML 读的是同一份值。
        ///
        /// 取不到时回落 fallback 而不是抛异常：令牌缺失不该让页面构造失败
        /// （与 <see cref="ApplyStyle"/> 的「样式缺失要抛」不同 —— 那是设计期契约，
        /// 而这里的 fallback 让「令牌还没挂上」也能跑起来）。
        /// </summary>
        public static Thickness TokenThickness(string key, Thickness fallback)
        {
            object value = LookupResource(key);
            return value is Thickness ? (Thickness)value : fallback;
        }

        /// <summary>读轨 A 的 double 令牌（如 <c>Size.NavWidth</c>）。取不到时回落 fallback。</summary>
        public static double TokenDouble(string key, double fallback)
        {
            object value = LookupResource(key);
            if (value is double) return (double)value;
            // XAML 里用 <sys:Double> 声明，加载后就是 double；这里兼容一下 int 声明的情况
            if (value is int) return (int)value;
            return fallback;
        }
    }
}
