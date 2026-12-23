using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace IconPreview
{
    /// <summary>
    /// 把 Themes/Icons.xaml 里的几何按真实描边渲染成 PNG，用于目视校验图标形状。
    /// 只读 Icons.xaml，不改任何生产文件；产物写到 %TEMP%。
    /// </summary>
    internal static class Program
    {
        // 导航项用到的四组「主体 + 动作」
        // 候选模式（args[1] == "cand"）：把文件里所有 Cand.* 键各渲染一格，用来横向比形。
        private static readonly string[][] Groups =
        {
            new[] { "Geo.Icon.Sorter", "Geo.Icon.SorterArrow" },
            new[] { "Geo.Icon.Resolve", "Geo.Icon.ResolveDivider" },
            new[] { "Geo.Icon.BossKey", "Geo.Icon.BossKeySlash" },
            new[] { "Geo.Icon.Settings", "Geo.Icon.SettingsSpokes" },
        };

        private static readonly string[] Labels = { "Sorter", "Resolve", "BossKey", "Settings" };

        [STAThread]
        private static int Main(string[] args)
        {
            string iconsPath = args.Length > 0
                ? args[0]
                : FindDefaultIconsPath();

            Dictionary<string, string> figures = LoadFigures(iconsPath);
            if (args.Length > 1 && args[1] == "cand") return RenderCandidates(figures);

            // 每个图标两列：左 96px（=18px 的 5.3 倍，看清细节）、右 36px（≈实际显示大小）
            const double cell = 150;
            const double big = 96;
            const double small = 36;

            // 根必须是 Canvas：Grid 不认 Canvas.SetLeft，四个格子会全叠在 (0,0)。
            Canvas grid = new Canvas();
            grid.Width = cell * Groups.Length;
            grid.Height = cell + 40;
            grid.Background = Brushes.White;

            for (int i = 0; i < Groups.Length; i++)
            {
                Canvas canvas = new Canvas();
                canvas.Width = cell;
                canvas.Height = cell;
                Canvas.SetLeft(canvas, i * cell);

                double x = 18;
                foreach (double size in new[] { big, small })
                {
                    foreach (string key in Groups[i])
                    {
                        if (!figures.ContainsKey(key)) continue;
                        System.Windows.Shapes.Path path = new System.Windows.Shapes.Path();
                        path.Data = Geometry.Parse(figures[key]);
                        path.Stroke = Brushes.Black;
                        path.StrokeThickness = 1.5;
                        path.StrokeStartLineCap = PenLineCap.Round;
                        path.StrokeEndLineCap = PenLineCap.Round;
                        path.StrokeLineJoin = PenLineJoin.Round;
                        path.Stretch = Stretch.None;
                        path.RenderTransform = new ScaleTransform(size / 24.0, size / 24.0);
                        path.Width = size;
                        path.Height = size;
                        Canvas.SetLeft(path, x);
                        Canvas.SetTop(path, 12);
                        canvas.Children.Add(path);
                    }
                    x += size + 14;
                }

                TextBlock label = new TextBlock();
                label.Text = Labels[i];
                label.FontSize = 13;
                label.Foreground = Brushes.DimGray;
                Canvas.SetLeft(label, 18);
                Canvas.SetTop(label, cell - 26);
                canvas.Children.Add(label);

                grid.Children.Add(canvas);
            }

            grid.Measure(new Size(grid.Width, grid.Height));
            grid.Arrange(new Rect(0, 0, grid.Width, grid.Height));
            grid.UpdateLayout();

            RenderTargetBitmap bmp = new RenderTargetBitmap(
                (int)grid.Width, (int)grid.Height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(grid);

            string outPath = Path.Combine(Path.GetTempPath(), "mediatools-icons.png");
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (FileStream fs = File.Create(outPath)) encoder.Save(fs);

            Console.WriteLine(outPath);
            return 0;
        }

        private static int RenderCandidates(Dictionary<string, string> figures)
        {
            System.Collections.Generic.List<string> keys = new System.Collections.Generic.List<string>();
            foreach (string k in figures.Keys) if (k.StartsWith("Cand.")) keys.Add(k);
            keys.Sort(StringComparer.Ordinal);

            const double cell = 130;
            const int perRow = 4;
            int rows = (keys.Count + perRow - 1) / perRow;
            Canvas root = new Canvas();
            root.Width = cell * Math.Min(keys.Count, perRow);
            root.Height = 190 * rows;
            root.Background = Brushes.White;

            for (int i = 0; i < keys.Count; i++)
            {
                Canvas c = new Canvas { Width = cell, Height = 190 };
                Canvas.SetLeft(c, (i % perRow) * cell);
                Canvas.SetTop(c, (i / perRow) * 190);
                double x = 16;
                foreach (double size in new[] { 88.0, 18.0 })
                {
                    System.Windows.Shapes.Path path = new System.Windows.Shapes.Path();
                    path.Data = Geometry.Parse(figures[keys[i]]);
                    path.Stroke = Brushes.Black;
                    path.StrokeThickness = 1.5;
                    path.StrokeStartLineCap = PenLineCap.Round;
                    path.StrokeEndLineCap = PenLineCap.Round;
                    path.StrokeLineJoin = PenLineJoin.Round;
                    path.Stretch = Stretch.None;
                    path.RenderTransform = new ScaleTransform(size / 24.0, size / 24.0);
                    path.Width = size;
                    path.Height = size;
                    Canvas.SetLeft(path, x);
                    Canvas.SetTop(path, 14);
                    c.Children.Add(path);
                    x += size + 6;
                }
                TextBlock label = new TextBlock { Text = keys[i].Substring(5), FontSize = 12, Foreground = Brushes.DimGray };
                Canvas.SetLeft(label, 16);
                Canvas.SetTop(label, 160);
                c.Children.Add(label);
                root.Children.Add(c);
            }

            root.Measure(new Size(root.Width, root.Height));
            root.Arrange(new Rect(0, 0, root.Width, root.Height));
            root.UpdateLayout();
            RenderTargetBitmap bmp = new RenderTargetBitmap((int)root.Width, (int)root.Height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            string outPath = Path.Combine(Path.GetTempPath(), "mediatools-cand.png");
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (FileStream fs = File.Create(outPath)) enc.Save(fs);
            Console.WriteLine(outPath);
            return 0;
        }

        private static string FindDefaultIconsPath()
        {
            string envPath = Environment.GetEnvironmentVariable("MEDIATOOLS_ICONS_XAML");
            if (!string.IsNullOrWhiteSpace(envPath)) return envPath;
            foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
            {
                var dir = new DirectoryInfo(start);
                while (dir is not null)
                {
                    string candidate = Path.Combine(dir.FullName, "src", "MediaTools.App", "Themes", "Icons.xaml");
                    if (File.Exists(candidate)) return candidate;
                    dir = dir.Parent;
                }
            }
            throw new FileNotFoundException("请通过命令行参数或 MEDIATOOLS_ICONS_XAML 指定 Icons.xaml 路径。");
        }

        private static Dictionary<string, string> LoadFigures(string path)
        {
            XDocument doc = XDocument.Load(path);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            Dictionary<string, string> map = new Dictionary<string, string>();
            foreach (XElement el in doc.Descendants())
            {
                XAttribute key = el.Attribute(x + "Key");
                XAttribute figures = el.Attribute("Figures");
                if (key != null && figures != null)
                {
                    map[key.Value] = figures.Value;
                }
            }
            return map;
        }
    }
}
