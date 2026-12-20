#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Logging;

namespace MediaTools.Services.PhotoLayout;

public readonly record struct PhotoLayoutModeState(PhotoLayoutOrientation Mode, bool Portrait, int Gap, int Rows, int Columns);

public enum PhotoLayoutImportChoice { Cancel, Landscape, Portrait, Both }

public readonly record struct PhotoLayoutImportResult(bool Applied, string? Warning);

// 页面持有只读的实时视图。照片在模块内更新时，同一个视图仍对应同一张照片。
public interface IPhotoLayoutTile
{
    Guid Id { get; }
    string SourcePath { get; }
    int PixelWidth { get; }
    int PixelHeight { get; }
    double X { get; }
    double Y { get; }
    double Width { get; }
    double Height { get; }
    double CenterX { get; }
    double CenterY { get; }
    double ImageScale { get; }
    double ImageOffsetX { get; }
    double ImageOffsetY { get; }
    double RotationDegrees { get; }
}

public interface IPhotoLayoutWorkspace
{
    IReadOnlyList<string> ImageExtensions { get; }
    PhotoLayoutModeState Layout { get; }
    PhotoLayoutOptions Options { get; }
    IReadOnlyList<IPhotoLayoutTile> Photos { get; }
    IReadOnlyList<IPhotoLayoutTile> Landscape { get; }
    IReadOnlyList<IPhotoLayoutTile> Portrait { get; }
    IEnumerable<IPhotoLayoutTile> AllPhotos { get; }
    bool HasBoth { get; }
    bool CanUndo { get; }
    bool CanRedo { get; }
    int UndoCount { get; }
    PhotoLayoutExportSettings GetExportSettings();
    PhotoLayoutWatermark GetWatermark();
    void SetExportSettings(PhotoLayoutExportSettings settings);
    void EditExportSettings(Action<PhotoLayoutExportSettings> update);
    void SetWatermark(PhotoLayoutWatermark watermark);
    void EditWatermark(Action<PhotoLayoutWatermark> update);
    void RestorePreferences();
    void RestoreCanvas();
    void SaveExportSettings();
    void SaveWatermark();
    void SaveCanvas();
    PhotoLayoutModeState ReadSavedLayout();
    IReadOnlyList<Guid> ReadSavedPhotoIds();
    string? GetImportDirectorySummary(out string fullTooltip);
    string? GetOutputDirectory();
    string GetPrintSizeHint(PhotoLayoutBounds bounds);
    PhotoLayoutBounds CalculateLayout();
    (int Rows, int Columns) ResolveGrid();
    PhotoLayoutModeState WithGridDimension(bool changeRows, int value);
    bool ChangeLayout(PhotoLayoutModeState next);
    bool SwitchGroup(bool portrait);
    void Clear();
    string CaptureUndo();
    void RecordUndo(string snapshot);
    bool ApplyHistory(bool undo);
    bool MovePhoto(IPhotoLayoutTile photo, int slot);
    bool SetPhotoOffset(IPhotoLayoutTile photo, double x, double y);
    bool SetPhotoCrop(IPhotoLayoutTile photo, double scale, double x, double y);
    bool Relink(IPhotoLayoutTile photo, string path, int width, int height);
    Task<(int Width, int Height)> ProbeImageAsync(string path, CancellationToken cancellationToken = default);
    Task<PhotoLayoutImportResult> ImportAsync(IEnumerable<string> paths, Func<int, int, Task<PhotoLayoutImportChoice>> choose);
    PhotoLayoutExportBatch PrepareExport();
    Task ExportAsync(string directory, PhotoLayoutExportBatch batch, PhotoLayoutExportCallbacks callbacks, CancellationToken shutdown);
}

public sealed class PhotoLayoutExportBatch
{
    internal PhotoLayoutExportBatch(IReadOnlyList<PhotoLayoutGroup> jobs, PhotoLayoutWatermark? watermark)
        => (Jobs, Watermark) = (jobs, watermark);

    internal IReadOnlyList<PhotoLayoutGroup> Jobs { get; }
    public PhotoLayoutWatermark? Watermark { get; }
    public int Count => Jobs.Count;
    public PhotoLayoutBounds GetBounds(int index) => Jobs[index].Bounds;
}

public sealed class PhotoLayoutWorkspace : IPhotoLayoutWorkspace
{
    private const int MaximumHistoryItems = 80;
    public static IReadOnlyList<string> ImageExtensions { get; } = Array.AsReadOnly(new[]
        { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif" });
    private static readonly Regex NaturalParts = new(@"(\d+)", RegexOptions.CultureInvariant);

    private sealed class Tile(PhotoLayoutPhoto photo) : IPhotoLayoutTile
    {
        public PhotoLayoutPhoto Photo { get; } = photo;
        public Guid Id => Photo.Id;
        public string SourcePath => Photo.SourcePath;
        public int PixelWidth => Photo.PixelWidth;
        public int PixelHeight => Photo.PixelHeight;
        public double X => Photo.X;
        public double Y => Photo.Y;
        public double Width => Photo.Width;
        public double Height => Photo.Height;
        public double CenterX => Photo.CenterX;
        public double CenterY => Photo.CenterY;
        public double ImageScale => Photo.ImageScale;
        public double ImageOffsetX => Photo.ImageOffsetX;
        public double ImageOffsetY => Photo.ImageOffsetY;
        public double RotationDegrees => PhotoLayoutEngine.NormalizeRotation(Photo.RotationDegrees);
    }

    private sealed record Snapshot(PhotoLayoutModeState Layout, PhotoLayoutPhoto[] Photos);
    private readonly List<Tile> _landscape = [];
    private readonly List<Tile> _portrait = [];
    private readonly List<string> _undoHistory = [];
    private readonly List<string> _redoHistory = [];
    private readonly PhotoLayoutStateStore _store;
    private readonly PhotoLayoutExportWorkflow _export;
    private readonly Func<string, CancellationToken, Task<(int Width, int Height)>> _probe;
    private PhotoLayoutExportSettings _settings = new();
    private PhotoLayoutWatermark _watermark = new();

    public PhotoLayoutWorkspace(IPhotoLayoutRasterExporter renderer,
        Func<string, CancellationToken, Task<(int Width, int Height)>> probe, string? stateDirectory = null)
    {
        _export = new(renderer);
        _probe = probe;
        _store = new(stateDirectory);
        Landscape = _landscape.AsReadOnly();
        Portrait = _portrait.AsReadOnly();
    }

    private List<Tile> Active => Layout.Portrait ? _portrait : _landscape;
    private IEnumerable<PhotoLayoutPhoto> StoredPhotos => _landscape.Concat(_portrait).Select(tile => tile.Photo);
    public PhotoLayoutModeState Layout { get; private set; }
    IReadOnlyList<string> IPhotoLayoutWorkspace.ImageExtensions => ImageExtensions;
    public PhotoLayoutOptions Options => new(Layout.Mode, _settings.OutputWidth, Layout.Gap, Layout.Rows, Layout.Columns);
    public IReadOnlyList<IPhotoLayoutTile> Photos => Layout.Portrait ? Portrait : Landscape;
    public IReadOnlyList<IPhotoLayoutTile> Landscape { get; }
    public IReadOnlyList<IPhotoLayoutTile> Portrait { get; }
    public IEnumerable<IPhotoLayoutTile> AllPhotos => Landscape.Concat(Portrait);
    public bool HasBoth => _landscape.Count > 0 && _portrait.Count > 0;
    public bool CanUndo => _undoHistory.Count > 0;
    public bool CanRedo => _redoHistory.Count > 0;
    public int UndoCount => _undoHistory.Count;

    public PhotoLayoutExportSettings GetExportSettings() => _settings.Copy();
    public PhotoLayoutWatermark GetWatermark() => _watermark.Copy();
    public void SetExportSettings(PhotoLayoutExportSettings settings)
    {
        _settings = settings.Copy();
        _settings.Normalize();
    }
    public void EditExportSettings(Action<PhotoLayoutExportSettings> update)
    {
        PhotoLayoutExportSettings updated = _settings.Copy();
        update(updated);
        SetExportSettings(updated);
    }
    public void SetWatermark(PhotoLayoutWatermark watermark)
    {
        _watermark = watermark.Copy();
        _watermark.Normalize();
    }
    public void EditWatermark(Action<PhotoLayoutWatermark> update)
    {
        PhotoLayoutWatermark updated = _watermark.Copy();
        update(updated);
        SetWatermark(updated);
    }

    public void RestorePreferences()
    {
        _watermark = _store.LoadWatermark();
        _watermark.Normalize();
        _settings = _store.LoadExportSettings();
        _settings.Normalize();
    }

    public void RestoreCanvas()
    {
        Layout = _store.LoadLayout();
        SetPhotos(_store.LoadPhotos());
    }

    public void SaveExportSettings() => _store.SaveExportSettings(_settings);
    public void SaveWatermark() => _store.SaveWatermark(_watermark);
    public void SaveCanvas() => _store.SaveCanvas(StoredPhotos, Layout);
    public PhotoLayoutModeState ReadSavedLayout() => _store.LoadLayout();
    public IReadOnlyList<Guid> ReadSavedPhotoIds() => _store.LoadPhotos().Select(photo => photo.Id).ToArray();

    public string? GetImportDirectorySummary(out string fullTooltip)
    {
        string[] dirs = AllPhotos.Select(photo => Path.GetDirectoryName(photo.SourcePath) ?? string.Empty)
            .Where(dir => !string.IsNullOrWhiteSpace(dir)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        fullTooltip = string.Join(Environment.NewLine, dirs);
        return dirs.Length == 0 ? null : dirs.Length == 1 ? dirs[0] : $"{dirs[0]} 等 {dirs.Length} 个目录";
    }

    public string? GetOutputDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_settings.OutputDirectory)) return _settings.OutputDirectory;
        string? source = StoredPhotos.FirstOrDefault()?.SourcePath;
        return string.IsNullOrWhiteSpace(source) ? null
            : Path.Combine(Path.GetDirectoryName(source) ?? string.Empty, "拼版输出");
    }

    public string GetPrintSizeHint(PhotoLayoutBounds bounds)
    {
        if (Active.Count == 0) return string.Empty;
        double maxScale = Math.Min(16000 / bounds.Width, 16000 / bounds.Height);
        maxScale = Math.Min(maxScale, Math.Sqrt(40_000_000 / (bounds.Width * bounds.Height)));
        double scale = Math.Min(1, maxScale);
        int width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        int height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        return $"预计 {width} × {height} px · {width / (double)_settings.Ppi:0.##} × {height / (double)_settings.Ppi:0.##} 英寸";
    }

    public PhotoLayoutBounds CalculateLayout() => PhotoLayoutBatchPlanner.ApplyLayout(Active.Select(tile => tile.Photo).ToArray(), Options);
    public (int Rows, int Columns) ResolveGrid() => PhotoLayoutBatchPlanner.ResolveGrid(Active.Count, Layout.Rows, Layout.Columns);

    public PhotoLayoutModeState WithGridDimension(bool changeRows, int value)
    {
        // 单独改一边时，另一边随张数自动计算。两边都指定时保留能装下所有照片的组合。
        int rows = changeRows ? value : Layout.Rows;
        int columns = changeRows ? Layout.Columns : value;
        if (rows * columns < Active.Count)
        {
            if (changeRows) columns = 0;
            else rows = 0;
        }
        return Layout with { Rows = rows, Columns = columns };
    }

    public bool ChangeLayout(PhotoLayoutModeState next)
    {
        if (Layout == next) return false;
        if (Active.Count > 0) RecordUndo(CaptureUndo());
        Layout = next;
        return true;
    }

    public bool SwitchGroup(bool portrait)
    {
        if (!HasBoth || Layout.Portrait == portrait) return false;
        Layout = Layout with { Portrait = portrait };
        return true;
    }

    public void Clear()
    {
        RecordUndo(CaptureUndo());
        SetPhotos([]);
        Layout = Layout with { Rows = 0, Columns = 0 };
    }

    public string CaptureUndo() => JsonSerializer.Serialize(new Snapshot(Layout, StoredPhotos.ToArray()));

    public void RecordUndo(string snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot)) return;
        _undoHistory.Add(snapshot);
        if (_undoHistory.Count > MaximumHistoryItems) _undoHistory.RemoveAt(0);
        _redoHistory.Clear();
    }

    public bool ApplyHistory(bool undo)
    {
        List<string> from = undo ? _undoHistory : _redoHistory;
        List<string> to = undo ? _redoHistory : _undoHistory;
        if (from.Count == 0) return false;
        Snapshot? restored = JsonSerializer.Deserialize<Snapshot>(from[^1]);
        if (restored is null) return false;
        to.Add(CaptureUndo());
        from.RemoveAt(from.Count - 1);
        Layout = restored.Layout;
        SetPhotos(restored.Photos);
        return true;
    }

    public bool MovePhoto(IPhotoLayoutTile photo, int slot)
    {
        int from = photo is Tile tile ? Active.IndexOf(tile) : -1;
        int to = slot > from ? slot - 1 : slot;
        if (from < 0 || to == from || to < 0 || to >= Active.Count) return false;
        Tile moved = Active[from];
        Active.RemoveAt(from);
        Active.Insert(to, moved);
        return true;
    }

    public bool SetPhotoOffset(IPhotoLayoutTile photo, double x, double y)
    {
        if (photo is not Tile tile || !_landscape.Contains(tile) && !_portrait.Contains(tile)) return false;
        PhotoLayoutPhoto data = tile.Photo;
        data.ImageOffsetX = x;
        data.ImageOffsetY = y;
        return true;
    }

    public bool SetPhotoCrop(IPhotoLayoutTile photo, double scale, double x, double y)
    {
        if (photo is not Tile tile || !_landscape.Contains(tile) && !_portrait.Contains(tile)) return false;
        tile.Photo.ImageScale = scale;
        tile.Photo.ImageOffsetX = x;
        tile.Photo.ImageOffsetY = y;
        return true;
    }

    public bool Relink(IPhotoLayoutTile photo, string path, int width, int height)
    {
        if (photo is not Tile tile || !_landscape.Contains(tile) && !_portrait.Contains(tile)) return false;
        PhotoLayoutPhoto data = tile.Photo;
        if ((height > width) != IsPortrait(data)) return false;
        RecordUndo(CaptureUndo());
        data.SourcePath = Path.GetFullPath(path);
        data.PixelWidth = width;
        data.PixelHeight = height;
        return true;
    }

    public async Task<(int Width, int Height)> ProbeImageAsync(string path, CancellationToken cancellationToken = default)
    {
        (int width, int height) = await _probe(path, cancellationToken);
        if (width <= 0 || height <= 0) throw new InvalidDataException("图片尺寸无效。");
        return (width, height);
    }

    public async Task<PhotoLayoutImportResult> ImportAsync(IEnumerable<string> paths,
        Func<int, int, Task<PhotoLayoutImportChoice>> choose)
    {
        string[] inputs = paths.ToArray();
        if (AppPaths.IsTestIsolationEnabled && inputs.Any(path => !AppPaths.IsPathWithinTestRoot(path)))
            return new(false, "隔离模式未接收测试目录外的照片或文件夹。");
        string[] files = await Task.Run(() => ExpandPhotoPaths(inputs).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        var known = StoredPhotos.Select(photo => photo.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = new List<PhotoLayoutPhoto>();
        int skipped = 0;
        foreach (string path in files.Where(path => !known.Contains(path)).OrderBy(Path.GetFileName, NaturalPathComparer.Instance))
        {
            try
            {
                if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(path))
                    throw new InvalidDataException("超出测试目录");
                (int width, int height) = await ProbeImageAsync(path, default);
                additions.Add(new PhotoLayoutPhoto { SourcePath = path, PixelWidth = width, PixelHeight = height });
            }
            catch (Exception error)
            {
                skipped++;
                AppLog.Warn("照片拼版", $"跳过 {Path.GetFileName(path)}：{error.Message}");
            }
        }
        if (additions.Count == 0)
            return new(false, skipped > 0 ? $"{skipped} 张照片无法读取。" : files.Length == 0 ? "没有找到支持的照片。" : "这些照片已导入。");

        var combined = StoredPhotos.Concat(additions).ToList();
        int portraits = combined.Count(IsPortrait);
        if (portraits > 0 && portraits < combined.Count)
        {
            PhotoLayoutImportChoice choice = await choose(combined.Count - portraits, portraits);
            if (choice == PhotoLayoutImportChoice.Cancel) return new(false, null);
            if (choice != PhotoLayoutImportChoice.Both)
                combined.RemoveAll(photo => IsPortrait(photo) != (choice == PhotoLayoutImportChoice.Portrait));
            AppLog.Info("照片拼版", $"混合导入 {choice}，保留 {combined.Count} 张");
        }
        RecordUndo(CaptureUndo());
        SetPhotos(combined);
        return new(true, skipped > 0 ? $"已跳过 {skipped} 张无法读取的照片。" : null);
    }

    public PhotoLayoutExportBatch PrepareExport()
    {
        PhotoLayoutOptions options = Options;
        var jobs = new List<PhotoLayoutGroup>();
        foreach (var group in new[] { _landscape, _portrait })
        {
            if (group.Count == 0) continue;
            var copies = group.Select(tile => tile.Photo.CopyForExport(options.Mode)).ToArray();
            var bounds = PhotoLayoutBatchPlanner.ApplyLayout(copies, options);
            jobs.Add(new PhotoLayoutGroup(copies[0].Id, copies, bounds) { PixelsPerUnit = 1 });
        }
        PhotoLayoutWatermark? watermark = null;
        if (_watermark.TopEnabled || _watermark.BottomEnabled)
        {
            watermark = _watermark.Copy();
            watermark.Normalize();
        }
        return new(jobs, watermark);
    }

    public Task ExportAsync(string directory, PhotoLayoutExportBatch batch, PhotoLayoutExportCallbacks callbacks, CancellationToken shutdown)
        => _export.RunAsync(directory, batch.Jobs, batch.Watermark, GetExportSettings, callbacks, shutdown);

    private static bool IsPortrait(PhotoLayoutPhoto photo) => photo.PixelHeight > photo.PixelWidth;

    private void SetPhotos(IEnumerable<PhotoLayoutPhoto> photos)
    {
        _landscape.Clear();
        _portrait.Clear();
        foreach (PhotoLayoutPhoto photo in photos)
            (IsPortrait(photo) ? _portrait : _landscape).Add(new Tile(photo));
        if (!HasBoth) Layout = Layout with { Portrait = _portrait.Count > 0 };
    }

    private static IEnumerable<string> ExpandPhotoPaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (string path in paths.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            if (Directory.Exists(path))
            {
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly))
                    if (IsPhotoPath(file)) result.Add(Path.GetFullPath(file));
            }
            else if (File.Exists(path) && IsPhotoPath(path)) result.Add(Path.GetFullPath(path));
        }
        return result;
    }

    private static bool IsPhotoPath(string path) => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private sealed class NaturalPathComparer : IComparer<string?>
    {
        internal static NaturalPathComparer Instance { get; } = new();

        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            string[] a = NaturalParts.Split(Path.GetFileName(left));
            string[] b = NaturalParts.Split(Path.GetFileName(right));
            for (int index = 0; index < Math.Min(a.Length, b.Length); index++)
            {
                bool aNumber = BigInteger.TryParse(a[index], out BigInteger aValue);
                bool bNumber = BigInteger.TryParse(b[index], out BigInteger bValue);
                int comparison = aNumber && bNumber ? aValue.CompareTo(bValue)
                    : StringComparer.OrdinalIgnoreCase.Compare(a[index], b[index]);
                if (comparison != 0) return comparison;
            }
            return a.Length.CompareTo(b.Length);
        }
    }
}
