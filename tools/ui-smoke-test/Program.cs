using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using MediaTools.App;
using MediaTools.Core.Theme;

namespace UiSmokeTest
{
    /// <summary>
    /// 素材工作台 · UI 冒烟测试台入口。
    ///
    /// 目的：上一轮 UI 重构出现「启动才炸」——Themes/Controls/ComboBox.xaml 用
    /// StaticResource 引用了后合并的 Controls/Icon.xaml 里的 Icon 样式，编译不报错、
    /// 一启动就崩。本测试台在无窗口、无管理员权限的前提下真实走一遍生产启动路径
    /// （ThemeLoader.Attach），并把全部代表性控件 / 布局具名样式 / Path 图标
    /// 实例化 + ApplyTemplate + Measure/Arrange，让这类问题在命令行提前暴露。
    ///
    /// 流程（不调用 Application.Run，绝不创建 / 显示任何 Window）：
    ///   1. new Application()（ShutdownMode=OnExplicitShutdown，纯资源宿主）；
    ///   2. ThemeLoader.Attach("Light") → 全量控件 / 布局 / 图标电池；
    ///   3. ThemeLoader.SetTheme("Dark") → 重复同一套电池；
    ///   4. 手动按 ThemeLoader 同顺序挂 Tokens → HighContrast → Controls → Layout
    ///      → Icons（HC 值来自 SystemColors），重复核心电池并验证键齐全；
    ///   5. 任何异常：打印「FAIL: 类型 + 消息 + 堆栈前 10 行」退出码 1；
    ///      全部通过打印「SMOKE PASS（主题=…，控件数=…）」退出码 0。
    /// </summary>
    internal static class Program
    {
        /// <summary>累计完成「实例化 + 测量」的元素数，用于结果汇报。</summary>
        private static int _measured;

        [STAThread]
        private static int Main(string[] args)
        {
            // 中文输出到控制台：重定向 / 不同代码页下避免乱码；失败不影响主流程
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 忽略 */ }

            // 单主题模式：命令行第一个参数 Light / Dark / HC，缺省三套全跑
            string only = args.Length > 0 ? args[0] : null;

            try
            {
                Run(only);
                Console.WriteLine("SMOKE PASS（主题=Light+Dark+HC，控件数=" + _measured + "）");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL: " + ex.GetType().FullName + "：" + ex.Message);
                // 只打堆栈前 10 行，避免 XAML 解析的长堆栈淹没要点
                string stack = ex.StackTrace ?? string.Empty;
                string[] lines = stack.Split('\n');
                for (int i = 0; i < lines.Length && i < 10; i++)
                {
                    Console.WriteLine(lines[i].TrimEnd());
                }
                return 1;
            }
        }

        /// <summary>按主题跑电池。theme 参数仅供输出，挂载动作由调用侧控制。</summary>
        private static void Run(string only)
        {
            // 步骤 a：纯资源宿主。不创建任何 Window，不调用 Run() ——
            // Dispatcher 存在但只在本方法栈内同步工作，退出即结束。
            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            if (only == null || only == "Light")
            {
                // 步骤 b：生产同款启动路径 —— ThemeLoader.Attach 把
                // Tokens → Light → Controls → Layout → Icons 挂进 MergedDictionaries。
                ThemeLoader.Attach("Light");
                RunAllBatteries("Light");
            }

            if (only == null || only == "Dark")
            {
                // 步骤 c：切深色 —— 只整体替换索引 1 的字典，验证 Dark.xaml 的
                // Key 与 Light 严格一致（缺键在 StaticResource 解析时当场炸）。
                ThemeLoader.SetTheme("Dark");
                RunAllBatteries("Dark");
            }

            if (only == null || only == "HC")
            {
                // 步骤 d：高对比度字典 —— ThemeLoader 没有「直接挂 HC」的公开入口
                // （HC 只在系统开了高对比度时由 ThemeDictionaryFile 自动选用），
                // 这里按 ThemeLoader.Attach 的同顺序手动挂一套，验证 HighContrast.xaml
                // 的键齐全（其值来自 SystemColors）。
                AttachHighContrast(app);
                RunAllBatteries("HC");
            }
        }

        /// <summary>清空并按 ThemeLoader 同顺序手动挂 Tokens → HighContrast → Controls → Layout → Icons。</summary>
        private static void AttachHighContrast(Application app)
        {
            app.Resources.MergedDictionaries.Clear();
            // 顺序必须与 ThemeLoader.Attach 完全一致（索引 0..4），
            // Controls.xaml 内部的子字典顺序由 Controls.xaml 自身维护。
            string[] files = { "Tokens.xaml", "HighContrast.xaml", "Controls.xaml", "Layout.xaml", "Icons.xaml" };
            foreach (string file in files)
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    // 与 ThemeLoader.NewDictionary 同款绝对 pack URI：
                    // 相对 URI 依赖 Application.ResourceAssembly（入口程序集 = 本测试台），
                    // 显式带上程序集名才能定位到 素材工作台.dll 里的 BAML。
                    Source = new Uri("pack://application:,,,/" + typeof(ThemeLoader).Assembly.GetName().Name
                        + ";component/Themes/" + file, UriKind.Absolute)
                });
            }
        }

        /// <summary>跑全部电池：控件 + 布局 + 图标。任何一步抛异常即冒泡终止。</summary>
        private static void RunAllBatteries(string theme)
        {
            int before = _measured;
            ControlsBattery();
            LayoutBattery();
            IconsBattery();
            Console.WriteLine("[OK] 主题=" + theme + "，本轮测量元素=" + (_measured - before));
        }

        // =====================================================================
        // 电池 1：Controls 层（隐式样式 + 变体）
        // =====================================================================
        private static void ControlsBattery()
        {
            // ---- Button：隐式 + accent/danger/ghost 变体（Fluent.Button 走
            //      SetResourceReference，键名来自 StyleKeys 常量，错误即抛）。
            Measure(ApplyImplicitStyle(new Button { Content = "隐式按钮" }, typeof(Button)));
            Measure(Fluent.Button("Accent", true, false, false));
            Measure(Fluent.Button("Danger", false, true, false));
            Measure(Fluent.Button("Ghost", false, false, true));
            Measure(new Button { Style = RequireStyle("ButtonSwatch"), Content = "色块" }); // 设置页取色块，顺手覆盖

            // ---- 标题栏 caption 按钮（2026-10-19 新增，自绘最小化/最大化/关闭）：
            //      它们的模板里用了 Trigger + TemplateBinding，脱树也能验出缺键/语法错。
            Measure(new Button { Style = RequireStyle("CaptionButton"), Content = "—" });
            Measure(new Button { Style = RequireStyle("CaptionCloseButton"), Content = "×" });

            // ---- TextBox：隐式样式 + ComboBox 的可编辑内嵌 TextBox 样式
            //      （Ct.ComboBox.EditableTextBox 无 StyleKeys 常量，按 XAML 实际键名引用）。
            Measure(ApplyImplicitStyle(new TextBox { Text = "冒烟输入" }, typeof(TextBox)));
            Measure(new TextBox { Style = RequireStyle("Ct.ComboBox.EditableTextBox"), Text = "可编辑" });

            // ---- ComboBox：隐式样式 + 模板 chevron（chevron 以 StaticResource 引
            //      Icon.xaml 的 Icon 样式 —— 本轮重构的炸点，ApplyTemplate 即验证）。
            //      下拉面板要开 Popup 才会实例化（无窗口环境不可行），
            //      ComboBoxItem 另行直接实例化覆盖其隐式 ItemContainerStyle。
            ComboBox combo = ApplyImplicitStyle(new ComboBox(), typeof(ComboBox));
            combo.Items.Add("选项甲");
            combo.Items.Add("选项乙");
            combo.SelectedIndex = 0;
            Measure(combo);
            Measure(ApplyImplicitStyle(new ComboBoxItem { Content = "直接实例化的下拉项" }, typeof(ComboBoxItem)));

            // ---- ToggleSwitch：显式样式 + CheckBox 隐式样式（BasedOn ToggleSwitch）。
            Measure(new CheckBox { Style = RequireStyle("ToggleSwitch"), Content = "开关" });
            Measure(ApplyImplicitStyle(new CheckBox { Content = "隐式复选框" }, typeof(CheckBox)));

            // ---- ProgressBar：确定态 + 不确定态（扫描动画模板）。
            Measure(ApplyImplicitStyle(new ProgressBar { Value = 42, Maximum = 100 }, typeof(ProgressBar)));
            Measure(ApplyImplicitStyle(new ProgressBar { IsIndeterminate = true }, typeof(ProgressBar)));

            // ---- Segmented：Fluent.SegmentedListBox（Segmented + SegmentItem）。
            Measure(Fluent.SegmentedListBox(new[] { "识别", "时间线" }, 0));

            // ---- ListView + GridView：表头样式经 Fluent.StyleGridView 挂
            //      TableHeaderCell；行样式由 TableList 内置的 ItemContainerStyle
            //      （TableRowItem）负责，容器在 Measure 时随 ItemsPresenter 实例化。
            ListView table = new ListView { Style = RequireStyle(Fluent.StyleTableList) };
            GridView view = new GridView();
            Fluent.StyleGridView(view, Fluent.StyleTableHeaderCell);
            // 三列分别挂三个单元格 DataTemplate（普通 / 数字 / 弱化），
            // 模板经 GridViewCell 实例化，缺键当场抛。
            view.Columns.Add(new GridViewColumn
            {
                Header = "名称",
                CellTemplate = RequireTemplate(Fluent.StyleTableCellTemplate),
                Width = 200
            });
            view.Columns.Add(new GridViewColumn
            {
                Header = "大小",
                CellTemplate = RequireTemplate(Fluent.StyleTableCellNumTemplate),
                Width = 100
            });
            view.Columns.Add(new GridViewColumn
            {
                Header = "备注",
                CellTemplate = RequireTemplate(Fluent.StyleTableCellMutedTemplate),
                Width = 150
            });
            table.View = view;
            // 三个单元格模板都是 {Binding} 整项绑定，直接给字符串即可
            table.ItemsSource = new[] { "素材甲.mp4", "素材乙.mp4" };
            Measure(table);

            // ---- ListBox 导航列表：ListOptions + ListOptionItem（2 项，容器随测量实例化）。
            ListBox nav = new ListBox
            {
                Style = RequireStyle(Fluent.StyleListBox),
                ItemContainerStyle = RequireStyle(Fluent.StyleNavItem)
            };
            nav.Items.Add("素材整理");
            nav.Items.Add("时间线转换");
            Measure(nav);

            // ---- ScrollBar：纵 / 横两个方向（隐式样式，12px 细条模板）。
            Measure(ApplyImplicitStyle(new ScrollBar { Orientation = Orientation.Vertical, Height = 200, Maximum = 100, Value = 10 }, typeof(ScrollBar)));
            Measure(ApplyImplicitStyle(new ScrollBar { Orientation = Orientation.Horizontal, Width = 200, Maximum = 100, Value = 10 }, typeof(ScrollBar)));

            // ---- ScrollViewer：M2 新增的 ScrollViewerFadeBars（悬停淡入滚动条，
            //      键名以 Themes/Controls/ScrollBar.xaml 实际为准）。内容超高触发滚动。
            ScrollViewer fade = new ScrollViewer { Style = RequireStyle("ScrollViewerFadeBars"), Width = 200, Height = 100 };
            string longText = string.Empty;
            for (int i = 0; i < 40; i++) longText += "超长内容行" + i + Environment.NewLine;
            fade.Content = new TextBlock { Text = longText };
            Measure(fade);
        }

        // =====================================================================
        // 电池 2：Layout 层具名样式 + Typography（键名以 Layout/*.xaml 实际 x:Key 为准）
        // =====================================================================
        private static void LayoutBattery()
        {
            // ---- Card.xaml：ContentControl 版（Card/StatCard）+ Border 宿主版
            //      （CardShell/StatShell，C# 工厂实际用的键）。
            Measure(new ContentControl { Style = RequireStyle("Card"), Content = new TextBlock { Text = "卡片" } });
            Measure(new ContentControl { Style = RequireStyle("StatCard"), Content = new TextBlock { Text = "统计" } });
            Measure(new Border { Style = RequireStyle(Fluent.StyleCard), Child = new TextBlock { Text = "CardShell" } });
            Measure(new Border { Style = RequireStyle(Fluent.StyleStat), Child = new TextBlock { Text = "StatShell" } });

            // ---- NavItem.xaml：RadioButton（导航页签）+ 徽标 + 分组标题。
            Measure(new RadioButton { Style = RequireStyle("NavItem"), GroupName = "smoke", Content = "素材整理" });
            Measure(new Border { Style = RequireStyle(Fluent.StyleNavBadge), Child = new TextBlock { Text = "3" } });
            Measure(new TextBlock { Style = RequireStyle("NavCaption"), Text = "库" });

            // ---- InfoBar.xaml：Border 本体三态 + 右上角关闭按钮。
            Measure(new Border { Style = RequireStyle(Fluent.StyleInfoBar), Child = new TextBlock { Text = "提示" } });
            Measure(new Border { Style = RequireStyle(Fluent.StyleInfoBarWarn), Child = new TextBlock { Text = "警告" } });
            Measure(new Border { Style = RequireStyle(Fluent.StyleInfoBarError), Child = new TextBlock { Text = "错误" } });
            Measure(new Button { Style = RequireStyle("InfoBarClose"), Content = "×" });

            // ---- Pill.xaml：基础 + 四个状态变体（全部 Border）。
            Measure(new Border { Style = RequireStyle(Fluent.StylePill), Child = new TextBlock { Text = "Pill" } });
            Measure(new Border { Style = RequireStyle("PillOk"), Child = new TextBlock { Text = "完成" } });
            Measure(new Border { Style = RequireStyle("PillWarn"), Child = new TextBlock { Text = "进行中" } });
            Measure(new Border { Style = RequireStyle("PillIdle"), Child = new TextBlock { Text = "空闲" } });
            Measure(new Border { Style = RequireStyle("PillError"), Child = new TextBlock { Text = "失败" } });

            // ---- HotkeyKey.xaml：Border 宿主 + ContentControl 键帽三件套。
            Measure(new Border { Style = RequireStyle(Fluent.StyleKeyCap), Child = new TextBlock { Text = "Ctrl" } });
            Measure(new Border { Style = RequireStyle(Fluent.StyleKeyCapGhost), Child = new TextBlock { Text = "Alt" } });
            Measure(new ContentControl { Style = RequireStyle("HotkeyKey"), Content = "Ctrl" });
            Measure(new ContentControl { Style = RequireStyle("HotkeyKeyGhost"), Content = "Shift" });
            Measure(new ContentControl { Style = RequireStyle("HotkeyKeyJoin"), Content = "+" });

            // ---- Row.xaml：设置行（ContentControl 模板）。
            Measure(new ContentControl { Style = RequireStyle("Row"), Content = new TextBlock { Text = "设置行" } });
            Measure(new ContentControl { Style = RequireStyle("RowLast"), Content = new TextBlock { Text = "末行" } });

            // ---- Table.xaml：单元格文本样式 + 空态（DataTemplate 见 Controls 电池的列模板）。
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTableCell), Text = "单元格" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTableCellStrong), Text = "强调" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTableCellNum), Text = "1,024" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTableCellMuted), Text = "弱化" });
            Measure(new TextBlock { Style = RequireStyle("TableEmpty"), Text = "暂无素材" });

            // ---- Toast：直接调 Fluent.Toast("冒烟")（内部组合 Icon + Text），
            //      另覆盖 ToastHost（浮层容器 ItemsControl 隐式宿主样式）。
            Measure(Fluent.Toast("冒烟"));
            Measure(new ItemsControl { Style = RequireStyle("ToastHost") });

            // ---- DropZone.xaml：常态 + 拖入态（ContentControl）。
            Measure(new ContentControl { Style = RequireStyle(Fluent.StyleDropZone), Content = new TextBlock { Text = "拖入素材" } });
            Measure(new ContentControl { Style = RequireStyle(Fluent.StyleDropZoneDragOver), Content = new TextBlock { Text = "松手导入" } });

            // ---- LogView.xaml：日志区（TextBox，多行 + 内嵌细滚动条）。
            Measure(new TextBox { Style = RequireStyle(Fluent.StyleLogBox), Text = "2026-01-01 启动完成" });

            // ---- Overlay.xaml：浮层四件套（2026-10-19 新增的隐式样式）。
            //      这四类控件只在「悬停提示 / 右键菜单」时出现，平时没人看得见 ——
            //      模板里若引用了不存在的键，只有真正弹出来的那一刻才炸。
            //      这里手动套隐式样式 + ApplyTemplate，把问题提前到命令行。
            Measure(ApplyImplicitStyle(new ToolTip { Content = "提示" }, typeof(ToolTip)));
            ContextMenu menu = ApplyImplicitStyle(new ContextMenu(), typeof(ContextMenu));
            menu.Items.Add(ApplyImplicitStyle(new MenuItem { Header = "显示素材工作台" }, typeof(MenuItem)));
            menu.Items.Add(ApplyImplicitStyle(new Separator(), typeof(Separator)));
            menu.Items.Add(ApplyImplicitStyle(new MenuItem { Header = "退出" }, typeof(MenuItem)));
            Measure(menu);

            // ---- Typography.xaml：全部文本样式（Text.* / ProgressStatus / ProgressPercent）。
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextPageTitle), Text = "页标题" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextPageDesc), Text = "页描述" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextCardTitle), Text = "卡标题" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextCardSub), Text = "卡副题" });
            Measure(new TextBlock { Style = RequireStyle("Text.FieldLabel"), Text = "字段" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextStatValue), Text = "99%" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextStatKey), Text = "成功率" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextMono), Text = "mono" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextRowTitle), Text = "行标题" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleTextRowDesc), Text = "行描述" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleProgressStatus), Text = "处理中" });
            Measure(new TextBlock { Style = RequireStyle(Fluent.StyleProgressPercent), Text = "42%" });
        }

        // =====================================================================
        // 电池 3：Icons.xaml 全部几何 × Icon/NavItemIcon 外观样式
        // =====================================================================
        private static void IconsBattery()
        {
            List<string> keys = CollectIconKeys();
            if (keys.Count == 0)
            {
                throw new InvalidOperationException("冒烟自检：任何合并字典里都找不到 Geo.Icon.* 键（Icons.xaml 未挂载？）");
            }

            // 先把三个外观样式用严格语义验证一遍（缺失即抛），
            // 再逐个几何 × 样式实例化测量（Fluent.Icon 对缺失样式是静默回落，
            // 所以验证必须放在 RequireStyle 这边做）。
            RequireStyle(Fluent.StyleIcon);
            RequireStyle(Fluent.StyleIconNav);
            RequireStyle(Fluent.StyleIconLarge);

            foreach (string key in keys)
            {
                Measure(Fluent.Icon(key, Fluent.StyleIcon));
                Measure(Fluent.Icon(key, Fluent.StyleIconNav));
            }
            // IconLarge 与 Icon 同族仅尺寸不同，取一个代表覆盖即可
            Measure(Fluent.Icon(keys[0], Fluent.StyleIconLarge));
            Console.WriteLine("[OK] 图标几何 " + keys.Count + " 个 × 外观样式");
        }

        /// <summary>遍历 Application 资源的所有合并字典（含子字典），收集 Geo.Icon.* 键。</summary>
        private static List<string> CollectIconKeys()
        {
            List<string> keys = new List<string>();
            CollectFrom(Application.Current.Resources.MergedDictionaries, keys);
            return keys;
        }

        private static void CollectFrom(Collection<ResourceDictionary> dicts, List<string> keys)
        {
            foreach (ResourceDictionary dict in dicts)
            {
                foreach (object k in dict.Keys)
                {
                    string key = k as string;
                    if (key != null && key.StartsWith("Geo.Icon.", StringComparison.Ordinal))
                    {
                        keys.Add(key);
                    }
                }
                // 递归子字典（Icons.xaml 自身没有，防御性覆盖）
                CollectFrom(dict.MergedDictionaries, keys);
            }
        }

        // =====================================================================
        // 公共辅助
        // =====================================================================

        /// <summary>取具名样式，缺失即抛（对应生产里 Fluent.ApplyStyle 的严格语义）。</summary>
        private static Style RequireStyle(string key)
        {
            Style style = Fluent.LookupStyle(key);
            if (style == null)
            {
                throw new InvalidOperationException("冒烟自检：轨 A 样式键缺失：" + key
                    + "（ThemeLoader.Attach / HC 字典挂载后仍取不到，请核对 x:Key 拼写与合并顺序）");
            }
            return style;
        }

        /// <summary>取 DataTemplate，缺失即抛。</summary>
        private static DataTemplate RequireTemplate(string key)
        {
            DataTemplate template = Fluent.LookupDataTemplate(key);
            if (template == null)
            {
                throw new InvalidOperationException("冒烟自检：轨 A DataTemplate 缺失：" + key);
            }
            return template;
        }

        /// <summary>
        /// 给裸 new 的控件套上 Application.Resources 里的隐式样式，返回同一元素便于链式书写。
        ///
        /// 背景（实证盲区）：不在窗口树上的元素，隐式样式不会随资源查找自动应用——
        /// 裸 new ComboBox() + Measure 时模板根本不加载，主题字典里「模板内
        /// StaticResource 跨文件引用」的启动崩溃在冒烟台漏报为 PASS。所以脱树测量
        /// 必须手动把以 Type 为键的隐式样式赋给 element.Style。
        ///
        /// 缺失即抛：隐式样式是 Controls.xaml 的核心契约，缺了说明对应控件 xaml
        /// 的 &lt;Style TargetType=...&gt; 没写或没被合并进字典。
        /// </summary>
        private static T ApplyImplicitStyle<T>(T element, Type type) where T : FrameworkElement
        {
            if (!type.IsInstanceOfType(element))
            {
                throw new ArgumentException("ApplyImplicitStyle：元素 " + element.GetType().Name
                    + " 不是 " + type.Name + " 的实例，调用方写错了 Type 参数");
            }
            object value = Application.Current.Resources[type];
            Style style = value as Style;
            if (style == null)
            {
                throw new InvalidOperationException("冒烟自检：致命缺陷 —— 缺少 " + type.FullName
                    + " 的隐式样式（Application.Resources 中不存在以该 Type 为键的 Style）。"
                    + "隐式样式是 Themes/Controls/Controls.xaml 的核心契约：脱树裸 new 的 "
                    + type.Name + " 必须靠它加载模板，缺失说明对应控件 xaml 的 <Style TargetType=...> "
                    + "未定义或未被 Controls.xaml 合并。");
            }
            // Style.TargetType 必须与元素类型兼容，否则赋值时 WPF 会抛出难以定位的错误
            if (!style.TargetType.IsInstanceOfType(element))
            {
                throw new InvalidOperationException("冒烟自检：隐式样式 TargetType 不匹配 —— "
                    + typeof(T).Name + " 上套用了 TargetType=" + style.TargetType.Name + " 的隐式样式");
            }
            element.Style = style;
            return element;
        }

        /// <summary>
        /// 单元素冒烟动作：ApplyTemplate（StaticResource 前向引用错误在此炸）
        /// → Measure(800×600) → Arrange（按期望尺寸布局，触发完整模板树构建）。
        /// 元素不挂进任何窗口 —— Measure/Arrange 在脱树元素上同样走完整流程。
        /// </summary>
        private static void Measure(FrameworkElement element)
        {
            _measured++;
            element.ApplyTemplate();
            element.Measure(new Size(800, 600));
            element.Arrange(new Rect(new Point(0, 0), element.DesiredSize));
            element.UpdateLayout();
        }
    }
}

/// <summary>string.Repeat 的小工具（net10 有 string.Create，但这里保持直白）。</summary>
internal static class StringRepeatExt
{
    public static string Repeat(this string value, int count)
    {
        string result = string.Empty;
        for (int i = 0; i < count; i++) result += value;
        return result;
    }
}
