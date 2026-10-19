using System;
using System.Globalization;
using System.Windows.Media;
using MediaTools.Core.Logging;
using Microsoft.Win32;

namespace MediaTools.Core.Theme
{
    /// <summary>
    /// 主题状态的<b>读取方</b>：只负责回答「现在是深色还是浅色」「强调色是什么」
    /// 以及把深色标题栏 / Mica / 圆角应用到窗口。
    ///
    /// <b>职责边界（本轮单轨化的关键）</b>：
    /// 改造前本类还往 Application.Resources 写一整套 ThemeKeys.* 画笔字典
    /// （AppBackgroundBrush / TextPrimaryBrush / AccentFillBrush …），与
    /// Themes/Light.xaml / Dark.xaml 构成两套并行的颜色真相。现在那半边已删除：
    /// 颜色令牌只存在于 Themes/*.xaml，<b>写</b>由 ThemeLoader（App 层）负责。
    ///
    /// 所以本类现在<b>不持有任何 Brush</b>，只剩 Color 值与窗口属性设置。
    /// ThemeKeys 常量类已随之删除 —— 调用方一律直接用轨 A 的 Key 字符串
    /// （Brush.Text.Primary / Grad.Accent / Brush.Accent …）。
    ///
    /// 强调色契约：默认跟随 Windows 个性化设置（HKCU\...\DWM\AccentColor）；
    /// 用户在设置页关掉「跟随系统强调色」并挑了预设色，则用 CustomAccentColor。
    /// 无论走哪条路，得到的 Color 都会做一次对比度校正再交给 ThemeLoader 派生令牌。
    /// </summary>
    public static class ThemeManager
    {
        private const string ModuleName = "Theme";

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

        /// <summary>
        /// Mica / Acrylic 需要两个条件：Win11 22621（22H2）及以上 **且系统「透明效果」是开的**。
        ///
        /// 只判断版本号是不够的 —— 2026-10-19 实测事故：用户在「设置 → 个性化 → 颜色」
        /// 里关掉「透明效果」后，DWM 根本不出背板，而窗口背景此时是 Transparent，
        /// 于是整个客户区露出**黑底**（浅色主题下侧栏一片漆黑）。
        /// 所以这里必须把 <see cref="TransparencyEnabled"/> 一起算进来。
        ///
        /// 即使这里返回 true，DWM 仍可能拒绝（远程桌面、节能模式、显卡驱动降级），
        /// 真实结果由 <see cref="ApplyToWindow"/> 写进 <see cref="MicaApplied"/>，
        /// 调用方以那个为准做不透明回落。
        /// </summary>
        public static bool SupportsMica
        {
            get
            {
                try
                {
                    Version v = Environment.OSVersion.Version;
                    return v.Major >= 10 && v.Minor >= 0 && v.Build >= 22621 && TransparencyEnabled;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 系统「透明效果」开关（设置 → 个性化 → 颜色 → 透明效果）。
        /// 读不到（键不存在 / 权限异常）时按「开」处理 —— 与 Windows 默认值一致，
        /// 宁可多试一次 Mica，也不要让正常机器误落进不透明分支。
        /// </summary>
        public static bool TransparencyEnabled
        {
            get
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        if (key == null) return true;
                        object value = key.GetValue("EnableTransparency");
                        if (value == null) return true;
                        return Convert.ToInt32(value) != 0;
                    }
                }
                catch
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// 最近一次 <see cref="ApplyToWindow"/> 是否**真的**把 Mica 背板开起来了。
        /// 调用方（MainWindow）在窗口初始化后读它决定要不要退回不透明底色 ——
        /// 这是「设了但没生效」与「设了且生效」的唯一区分点。
        /// </summary>
        public static bool MicaApplied { get; private set; }

        /// <summary>当前是否深色。四个资源字典里的深浅分支都依赖它。</summary>
        public static bool IsDark { get; private set; }

        /// <summary>
        /// 当前生效的强调色。已经过对比度校正，可以直接用于画笔与投影。
        /// 派生令牌（Grad.Accent / Shadow.Accent 等）由 ThemeLoader.ApplySystemAccent 完成。
        /// </summary>
        public static Color AccentColor { get; private set; }

        /// <summary>主题状态变化事件。App 层订阅它来驱动 ThemeLoader 切字典。</summary>
        public static event EventHandler ThemeChanged;

        /// <summary>当前生效的主题模式：System / Light / Dark。</summary>
        public static string CurrentMode { get; private set; }

        /// <summary>
        /// 用户是否选择跟随系统强调色。为 false 时用
        /// <see cref="MediaTools.Core.Settings.AppearanceOptions.CustomAccentColor"/>。
        /// 由 <see cref="Apply(string, bool, string)"/> 写入。
        /// </summary>
        public static bool FollowAccentColor { get; private set; }

        /// <summary>
        /// 解析主题模式并确定深浅色，然后广播 <see cref="ThemeChanged"/>。
        /// <b>不写任何资源字典</b> —— 由 ThemeLoader 监听事件去做。
        ///
        /// 保留这个单参重载是为了不改动四处调用点里「只关心主题模式」的语义；
        /// 需要连强调色一起刷新的调用方（设置页）用三参重载。
        /// </summary>
        public static void Apply(string mode)
        {
            Apply(mode, FollowAccentColor, null);
        }

        /// <summary>
        /// 解析主题模式 + 强调色偏好，然后广播 <see cref="ThemeChanged"/>。
        ///
        /// customAccentHex 传 null 表示「沿用上一次的自定义色」。
        /// 这是设置页唯一需要的入口：改主题模式、改跟随开关、点预设色块都走这里，
        /// 三件事一次广播，ThemeLoader 那边只需重算一次令牌。
        /// </summary>
        public static void Apply(string mode, bool followAccentColor, string customAccentHex)
        {
            CurrentMode = string.IsNullOrEmpty(mode) ? "System" : mode;
            FollowAccentColor = followAccentColor;

            bool dark;
            if (CurrentMode == "Light") dark = false;
            else if (CurrentMode == "Dark") dark = true;
            else dark = !SystemUsesLightTheme();

            IsDark = dark;
            AccentColor = ResolveAccentColor(dark, customAccentHex);

            AppLog.Info(ModuleName, "主题已解析：" + CurrentMode + " / 深色=" + dark
                + " / 强调色=" + AccentColor
                + (FollowAccentColor ? "（跟随系统）" : "（自定义）"));

            if (ThemeChanged != null) ThemeChanged(null, EventArgs.Empty);
        }

        /// <summary>把主题应用到具体窗口：深色标题栏 + Mica + Win11 圆角。</summary>
        public static void ApplyToWindow(IntPtr hwnd)
        {
            MicaApplied = false;
            try
            {
                SetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, IsDark ? 1 : 0);
                SetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, 2);
                // 只有支持 Mica 的系统才去开背板：低版本会静默忽略这个属性，
                // 而窗口背景此时已被 MainWindow 改成透明，会直接透出桌面。
                if (SupportsMica)
                {
                    int hr = SetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, 2);
                    // HRESULT 才是真相：返回非 0 说明 DWM 拒了这个属性（远程桌面 /
                    // 节能模式 / 驱动降级都会），此时窗口必须立刻改回不透明底色。
                    MicaApplied = hr == 0;
                    if (!MicaApplied)
                    {
                        AppLog.Warn(ModuleName, "DWM 拒绝了 Mica 背板（HRESULT=0x"
                            + hr.ToString("X8") + "），窗口将使用不透明底色。");
                    }
                }
            }
            catch (Exception ex)
            {
                MicaApplied = false;
                AppLog.Warn(ModuleName, "窗口 DWM 外观设置失败（低于 Win11 22621 时 Mica 不可用）。", ex);
            }
        }

        // ---------------------------------------------------------------- 强调色

        /// <summary>
        /// 决定用哪个强调色：跟随系统就读注册表，否则用用户指定的值。
        /// 自定义色非法（空 / 格式错）时回落到系统色，并写日志 ——
        /// 静默失败会让用户以为「我选的色没生效」而不去查设置文件。
        /// </summary>
        private static Color ResolveAccentColor(bool dark, string customAccentHex)
        {
            if (!FollowAccentColor && !string.IsNullOrEmpty(customAccentHex))
            {
                Color custom;
                if (TryParseHex(customAccentHex, out custom))
                {
                    return EnsureContrast(custom, dark);
                }
                AppLog.Warn(ModuleName,
                    "自定义强调色格式非法（" + customAccentHex + "），已回退到系统强调色。");
            }
            return ReadAccentColor(dark);
        }

        /// <summary>
        /// 解析 #RRGGBB / #AARRGGBB / RRGGBB。
        /// 不用 ColorConverter 是因为它对无 '#' 前缀的字符串会抛，
        /// 而设置文件是人手可编辑的，容错要宽一些。
        /// </summary>
        public static bool TryParseHex(string hex, out Color color)
        {
            color = Colors.Transparent;
            if (string.IsNullOrEmpty(hex)) return false;

            string text = hex.Trim();
            if (text.StartsWith("#", StringComparison.Ordinal)) text = text.Substring(1);

            // 八位按 AARRGGBB 解释（与 XAML 的 #AARRGGBB 一致）
            if (text.Length == 8)
            {
                byte a, r, g, b;
                if (byte.TryParse(text.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a)
                    && byte.TryParse(text.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
                    && byte.TryParse(text.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
                    && byte.TryParse(text.Substring(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                {
                    color = Color.FromArgb(a, r, g, b);
                    return true;
                }
                return false;
            }

            if (text.Length != 6) return false;
            byte r6, g6, b6;
            if (!byte.TryParse(text.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r6)) return false;
            if (!byte.TryParse(text.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g6)) return false;
            if (!byte.TryParse(text.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b6)) return false;
            color = Color.FromRgb(r6, g6, b6);
            return true;
        }

        /// <summary>读取 Windows 强调色。AccentColor 为 ABGR，ColorizationColor 为 AARRGGBB。</summary>
        public static Color ReadAccentColor(bool dark)
        {
            Color fallback = dark ? FromHex("#4CC2FF").Color : FromHex("#0067C0").Color;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                {
                    if (key != null)
                    {
                        object raw = key.GetValue("AccentColor");
                        if (raw is int)
                        {
                            int abgr = (int)raw;
                            byte a = (byte)((abgr >> 24) & 0xFF);
                            byte b = (byte)((abgr >> 16) & 0xFF);
                            byte g = (byte)((abgr >> 8) & 0xFF);
                            byte r = (byte)(abgr & 0xFF);
                            if (a == 0 && r == 0 && g == 0 && b == 0) return fallback;
                            return EnsureContrast(Color.FromRgb(r, g, b), dark);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取系统强调色失败，使用回退色。", ex);
            }
            return fallback;
        }

        /// <summary>
        /// 强调色可能过暗或过亮，拉到可用区间。
        /// 深色主题下强调色要够亮（深底 + 亮色按钮才看得清）；
        /// 浅色主题下太亮会跟白底糊在一起。
        /// </summary>
        private static Color EnsureContrast(Color color, bool dark)
        {
            double luminance = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
            if (dark && luminance < 150) return Adjust(color, 0.35);
            if (!dark && luminance > 170) return Adjust(color, -0.25);
            return color;
        }

        // ---------------------------------------------------------------- 颜色工具

        public static SolidColorBrush FromHex(string hex)
        {
            Color color;
            if (!TryParseHex(hex, out color))
            {
                throw new FormatException("无法解析颜色：" + hex);
            }
            return new SolidColorBrush(color);
        }

        /// <summary>明度调整：amount &gt; 0 变亮（按通道线性混白），&lt; 0 变暗（按比例压暗）。</summary>
        public static Color Adjust(Color color, double amount)
        {
            Func<byte, byte> mix = delegate(byte channel)
            {
                double value = channel;
                value = amount >= 0 ? value + (255 - value) * amount : value * (1 + amount);
                if (value < 0) value = 0;
                if (value > 255) value = 255;
                return (byte)Math.Round(value);
            };
            return Color.FromRgb(mix(color.R), mix(color.G), mix(color.B));
        }

        /// <summary>系统是否用浅色主题（读 AppsUseLightTheme）。</summary>
        public static bool SystemUsesLightTheme()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object value = key.GetValue("AppsUseLightTheme");
                        if (value is int) return ((int)value) != 0;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取系统深浅主题失败，按浅色处理。", ex);
            }
            return true;
        }

        // PreserveSig=true：要拿 HRESULT 判断「属性到底有没有被接受」，
        // 而 PreserveSig=false 会把失败 HRESULT 直接抛成异常，丢掉具体错误码。
        [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private static int SetWindowAttribute(IntPtr hwnd, int attr, int value)
        {
            int v = value;
            return DwmSetWindowAttribute(hwnd, attr, ref v, sizeof(int));
        }
    }
}