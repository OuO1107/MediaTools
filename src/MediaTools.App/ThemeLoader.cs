using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MediaTools.Core.Logging;
using MediaTools.Core.Theme;

namespace MediaTools.App
{
    /// <summary>
    /// Themes/*.xaml 的加载与主题切换。<b>主题层单轨化的唯一入口</b>。
    ///
    /// 合并顺序不可颠倒：
    ///     0  Tokens.xaml     字体 / 字号 / 间距 / 圆角 / 尺寸 / 动效（主题无关）
    ///     1  Light|Dark.xaml 颜色 / 画笔 / 渐变 / 阴影（两套 Key 完全一致）
    ///     2  Controls.xaml   Button / TextBox / ComboBox / Segmented / ToggleSwitch ...
    ///     3  Layout.xaml     Card / Table / DropZone / Toast / Row / LogView / NavItem
    ///
    /// 切主题只替换索引 1 的那一个字典，其余三个引用原封不动 ——
    /// 所以已经创建的元素靠 DynamicResource 自动刷新，不需要重建视觉树。
    ///
    /// <b>职责切分（与 ThemeManager）</b>：
    /// ThemeManager 只回答「深浅 / 强调色是什么」并设置窗口属性；
    /// <b>写</b>资源字典这件事只有本类做。改造前 ThemeManager 还会往
    /// Application.Resources 写一整套 ThemeKeys.* 画笔，与本类挂载的
    /// Light/Dark 构成两套并行的颜色真相 —— 那半边已删除。
    /// </summary>
    public static class ThemeLoader
    {
        private const string ModuleName = "Theme";

        private const int IndexTokens = 0;
        private const int IndexTheme = 1;
        private const int IndexControls = 2;
        private const int IndexLayout = 3;
        // 索引 4 是 Icons.xaml（几何资源）。本常量不参与任何内部逻辑，
        // 保留它是为了和下面四个索引属性对称（缺一个反而不一致），
        // 由 IndexOfIconsDictionary 对外暴露，供诊断用。
        private const int IndexIcons = 4;

        /// <summary>四个字典是否已挂上。没挂上时任何切主题调用都是空操作。</summary>
        public static bool IsAttached { get; private set; }

        /// <summary>当前生效的深浅色。XAML 层的 Brush.Accent.Fg 依赖它。</summary>
        public static bool IsDark { get; private set; }

        /// <summary>当前是否处于高对比度模式。为 true 时索引 1 挂的是 HighContrast.xaml。</summary>
        public static bool IsHighContrast { get; private set; }

        /// <summary>
        /// 挂载四个资源字典。必须在 Application 启动后、创建任何窗口之前调用。
        /// 用按程序集名拼出的绝对 pack URI，所以从任何程序集调用都成立。
        /// </summary>
        public static void Attach(string themeMode)
        {
            if (IsAttached) return;

            ResourceDictionary res = Application.Current.Resources;
            IsDark = ResolveDark(themeMode);
            _lastIsDark = IsDark;
            // 高对比度优先于深浅色：Light/Dark 里那批不透明硬编码色
            // （#E5E5E5 / #D1D1D1 / #FFFFFF / #1B1B1B …）会把 WPF 的系统高对比度
            // 回退完全覆盖掉，所以高对比度下必须换用 HighContrast.xaml。
            // 该字典与 Light/Dark 的 Key 严格一一对应（各 72 个），
            // 因为它同样挂在索引 1、靠整体替换工作。
            IsHighContrast = Fluent.HighContrastEnabled;

            res.MergedDictionaries.Add(NewDictionary("Tokens.xaml"));
            res.MergedDictionaries.Add(NewDictionary(ThemeDictionaryFile()));
            res.MergedDictionaries.Add(NewDictionary("Controls.xaml"));
            res.MergedDictionaries.Add(NewDictionary("Layout.xaml"));
            res.MergedDictionaries.Add(NewDictionary("Icons.xaml"));

            // 记录首次挂载的字典文件，供 SetTheme 的「同文件跳过」判定用（见其注释）。
            _lastThemeFile = ThemeDictionaryFile();

            IsAttached = true;
            AppLog.Info(ModuleName, "主题字典已挂载：Tokens → " + ThemeDictionaryFile()
                + " → Controls → Layout → Icons" + (IsHighContrast ? "（高对比度）" : ""));
        }

        /// <summary>
        /// 切换主题：整体替换索引 1 的字典。深色标题栏由 ThemeManager.ApplyToWindow 负责，
        /// 本方法只管 XAML 层的颜色。
        ///
        /// <b>高对比度的运行时切换（开 → 关 / 关 → 开）由本方法统一覆盖，无缺口</b>：
        /// ThemeDictionaryFile() 每次都<b>实时</b>查询 Fluent.HighContrastEnabled
        /// （SystemParameters.HighContrast 的只读探测），所以用户在系统里开/关高对比度后，
        /// 下一次 SetTheme 当场就会把索引 1 换成 / 换回 HighContrast.xaml，
        /// 不需要也不应该存在单独的「HC 切换路径」（那会绕开深浅色解析，制造第二套真相）。
        /// 触发链：WM_SETTINGCHANGE → App.ReapplySystemTheme → ThemeManager.Apply
        /// → ThemeChanged → 本方法。ApplySystemAccent 同样实时查询 HC 并跳过重算，
        /// 两侧行为一致。
        /// </summary>
        public static void SetTheme(string themeMode)
        {
            bool dark = ResolveDark(themeMode);
            IsDark = dark;
            _lastIsDark = dark;
            // 高对比度标志与字典文件同源同步：它只在 Attach 里赋过一次值，
            // 若运行时开/关高对比度而不在这里刷新，public 的 IsHighContrast 会停留在
            // 启动时的旧值，误导诊断代码（日志 / 断言 / 将来的 HC 专分支）。
            // 放在 IsAttached 判断之前：没挂载时调用也应让标志反映真实系统状态。
            IsHighContrast = Fluent.HighContrastEnabled;
            if (!IsAttached) return;

            ResourceDictionary res = Application.Current.Resources;
            if (res.MergedDictionaries.Count <= IndexTheme) return;

            string file = ThemeDictionaryFile();
            // 同文件跳过整体替换：WM_SETTINGCHANGE 会在用户拖动系统强调色选择器时
            // 连续广播 ImmersiveColorSet，每条都走 ReapplySystemTheme → ThemeManager.Apply
            // → ThemeChanged → 本方法。文件没变时整体替换字典会强制全树 DynamicResource
            // 重估（卡顿/闪烁）却毫无收益 —— 强调色变化由 ApplySystemAccent 重算画笔承担，
            // 不需要重建字典；真正换文件（深浅切换 / 高对比度开关）才走替换。
            if (file == _lastThemeFile) return;
            _lastThemeFile = file;
            res.MergedDictionaries[IndexTheme] = NewDictionary(file);
            AppLog.Info(ModuleName, "主题字典已切换：" + file
                + (IsHighContrast ? "（高对比度）" : ""));
        }

        /// <summary>
        /// 索引 1 应该挂哪个文件。<b>高对比度优先于深浅色</b> ——
        /// 用户在系统里开了高对比度时，深浅色偏好应当让位。
        /// </summary>
        private static string ThemeDictionaryFile()
        {
            if (Fluent.HighContrastEnabled) return "HighContrast.xaml";
            return _lastIsDark ? "Dark.xaml" : "Light.xaml";
        }

        /// <summary>最近一次解析出的深浅色，供 <see cref="ThemeDictionaryFile"/> 使用。</summary>
        private static bool _lastIsDark;

        /// <summary>索引 1 当前挂载的字典文件名，供 SetTheme 的「同文件跳过」判定。</summary>
        private static string _lastThemeFile;

        /// <summary>
        /// 重算轨 A 里的强调色系令牌（Light/Dark 字典里那批带 ▲ 标记的 Key）。
        ///
        /// <b>强调色来源（Bug 1 的修复点）</b>：
        /// 这里用 <see cref="ThemeManager.AccentColor"/>，也就是 ThemeManager 已经
        /// 按「跟随系统 / 用户自定义」解析并做过对比度校正的结果。
        /// 改造前本方法直接调 <c>ThemeManager.ReadAccentColor(IsDark)</c>，
        /// 绕过了 ThemeManager.Apply 里的 FollowAccentColor 判断 ——
        /// 于是设置页写入的 CustomAccentColor 永远没人读，点色块界面一点不变。
        /// 现在「谁来决定强调色」只有 ThemeManager 一个答案，本类只负责把答案
        /// 落成令牌，所以自定义色与系统色走的是同一条路径。
        ///
        /// 为什么要「重建画笔」而不是只改 Color：渐变的 GradientStop 用的是
        /// StaticResource，改 Color 不会传播到已经建好的 LinearGradientBrush。
        /// 规范 5.4 已经点明这一点。已经创建的进度条扫描渐变
        /// （Color 用的是 DynamicResource）也会跟着更新。
        /// </summary>
        public static void ApplySystemAccent()
        {
            if (!IsAttached) return;

            // 高对比度下必须跳过：HighContrast.xaml 里的强调色系令牌全部填的是
            // 系统高亮色（HighlightColor），而这里会按「用户自定义 / 系统强调色」
            // 重算并覆盖它们 —— 那等于把高对比度用户选的高亮色又换掉，
            // 破坏高对比度的核心目的（用系统色保证可读性）。
            if (Fluent.HighContrastEnabled)
            {
                AppLog.Info(ModuleName, "高对比度模式：跳过强调色令牌重算，沿用系统高亮色。");
                return;
            }

            ResourceDictionary theme = Application.Current.Resources.MergedDictionaries[IndexTheme];
            Color accent = ThemeManager.AccentColor;
            Color tint14 = Mix(accent, 0.14);   // 渐变起点：调亮 14%
            Color shade6 = Shade(accent, 0.06);  // 渐变终点：压暗 6%
            Color tint20 = Mix(accent, 0.20);   // 进度条起点：调亮 20%

            theme["Color.Accent"] = accent;
            theme["Color.Accent.Tint14"] = tint14;
            theme["Color.Accent.Shade6"] = shade6;
            theme["Color.Accent.Tint20"] = tint20;
            // 深色下系统强调色是亮色，主按钮文字必须转深色才够对比度（规范 5.4 第 3 条）
            theme["Color.Accent.Fg"] = IsDark
                ? Color.FromRgb(0x1B, 0x1B, 0x1B)
                : Colors.White;

            // 这几支画笔会被 Controls.xaml / Layout.xaml 里的 {DynamicResource} 引用
            // （导航竖条、主按钮、进度条、InfoBar描边、卡片 hover 描边等），
            // 所以**绝对不能 Freeze** —— 冻结后 WPF 会把它当静态值缓存，
            // 再替换字典项也不会刷新已创建的元素，表现为「导航竖条渲染成全透明」。
            // 代价是这七支画笔不能跨线程共享，但主题切换只在 UI 线程发生，实际无影响。
            // 渐变（Grad.*）同理，见下方说明。
            theme["Brush.Accent"] = new SolidColorBrush(accent);
            theme["Brush.Accent.Fg"] = new SolidColorBrush((Color)theme["Color.Accent.Fg"]);
            theme["Brush.Accent.Badge"] = new SolidColorBrush(Alpha(accent, 0.14));
            theme["Brush.Info.Bg"] = new SolidColorBrush(Alpha(accent, 0.08));
            theme["Brush.Info.Border"] = new SolidColorBrush(Alpha(accent, 0.30));

            // hover 描边：强调色 34% 混卡片描边色，跟着主题走
            Color strokeCard = (Color)theme["Color.Stroke.Card"];
            theme["Color.Stroke.Card.Hover"] = Mix(strokeCard, accent, 0.34);
            theme["Brush.Stroke.Card.Hover"] = new SolidColorBrush((Color)theme["Color.Stroke.Card.Hover"]);

            theme["Grad.Accent"] = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(tint14, 0.0),
                    new GradientStop(shade6, 1.0)
                },
                new Point(0, 0), new Point(1, 1));

            theme["Grad.Progress"] = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(tint20, 0.0),
                    new GradientStop(accent, 1.0)
                },
                new Point(0, 0), new Point(1, 0));

            // 导航选中 / 拖放区薄层：用带 alpha 的强调色，换色时不必重新预乘底色
            theme["Grad.NavSelected"] = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Alpha(accent, 0.18), 0.0),
                    new GradientStop(Alpha(accent, 0.05), 1.0)
                },
                new Point(0, 0), new Point(1, 0));

            theme["Grad.DropHover"] = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Alpha(accent, 0.07), 0.0),
                    new GradientStop(Alpha(accent, 0.12), 1.0)
                },
                new Point(0, 0), new Point(0, 1));

            theme["Grad.DropDragOver"] = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Alpha(accent, 0.14), 0.0),
                    new GradientStop(Alpha(accent, 0.20), 1.0)
                },
                new Point(0, 0), new Point(0, 1));

            // 强调色投影：只给主按钮 hover 与拖放区拖入用
            DropShadowEffect glow = new DropShadowEffect
            {
                Color = accent,
                BlurRadius = IsDark ? 14 : 12,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = IsDark ? 0.45 : 0.38
            };
            theme["Shadow.Accent"] = glow;

            AppLog.Info(ModuleName, "强调色已应用：" + accent
                + (IsDark ? "（深色，文字反转为深色）" : "")
                + (ThemeManager.FollowAccentColor ? "（跟随系统）" : "（用户自定义）"));
        }

        /// <summary>字典索引，供诊断与测试用。</summary>
        public static int DictionaryCount
        {
            get { return Application.Current.Resources.MergedDictionaries.Count; }
        }

        public static int IndexOfThemeDictionary { get { return IndexTheme; } }
        public static int IndexOfControlsDictionary { get { return IndexControls; } }
        public static int IndexOfLayoutDictionary { get { return IndexLayout; } }
        public static int IndexOfTokensDictionary { get { return IndexTokens; } }
        public static int IndexOfIconsDictionary { get { return IndexIcons; } }

        #region 私有

        private static bool ResolveDark(string mode)
        {
            if (mode == "Light") return false;
            if (mode == "Dark") return true;
            return !ThemeManager.SystemUsesLightTheme();
        }

        private static ResourceDictionary NewDictionary(string file)
        {
            // 用绝对 pack URI 而不是相对 URI：相对 URI 依赖 Application.ResourceAssembly，
            // 而那个属性在 Application 构造时就被固定成入口程序集、之后不可改。
            // 从别的程序集（或测试工程）调用时相对 URI 会解析到错误的程序集。
            string assemblyName = typeof(ThemeLoader).Assembly.GetName().Name;
            return new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/" + assemblyName + ";component/Themes/" + file, UriKind.Absolute)
            };
        }

        /// <summary>混白：amount &gt; 0 变亮。</summary>
        private static Color Mix(Color color, double amount)
        {
            Func<byte, byte> mix = delegate(byte channel)
            {
                double value = channel + (255 - channel) * amount;
                return (byte)Math.Round(Math.Max(0, Math.Min(255, value)));
            };
            return Color.FromRgb(mix(color.R), mix(color.G), mix(color.B));
        }

        /// <summary>两色按比例混合，t 为第一色的权重。</summary>
        private static Color Mix(Color a, Color b, double t)
        {
            Func<byte, byte, byte> mix = delegate(byte ca, byte cb)
            {
                return (byte)Math.Round(ca * t + cb * (1 - t));
            };
            return Color.FromRgb(mix(a.R, b.R), mix(a.G, b.G), mix(a.B, b.B));
        }

        /// <summary>压暗：amount &gt; 0 变暗。</summary>
        private static Color Shade(Color color, double amount)
        {
            Func<byte, byte> shade = delegate(byte channel)
            {
                return (byte)Math.Round(Math.Max(0, Math.Min(255, channel * (1 - amount))));
            };
            return Color.FromRgb(shade(color.R), shade(color.G), shade(color.B));
        }

        private static Color Alpha(Color color, double ratio)
        {
            byte a = (byte)Math.Round(Math.Max(0, Math.Min(255, 255 * ratio)));
            return Color.FromArgb(a, color.R, color.G, color.B);
        }

        #endregion
    }
}
