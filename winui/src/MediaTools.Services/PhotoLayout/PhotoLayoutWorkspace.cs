#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    private sealed class SummaryRequest { public string[] Sources { get; set; } = []; }
    private sealed class SummaryResponse { public string? Summary { get; set; } public string FullTooltip { get; set; } = string.Empty; }
    private sealed class OutputDirectoryRequest
    {
        public string OutputDirectory { get; set; } = string.Empty;
        public string[] Sources { get; set; } = [];
    }
    private sealed class OutputDirectoryResponse { public string? Directory { get; set; } }
    private sealed class PrintHintRequest
    {
        public int ActiveCount { get; set; }
        public BoundsWire Bounds { get; set; } = new();
        public int Ppi { get; set; }
    }
    private sealed class TextResponse { public string Text { get; set; } = string.Empty; }
    private sealed class GridDimensionRequest
    {
        public int Rows { get; set; }
        public int Columns { get; set; }
        public bool ChangeRows { get; set; }
        public int Value { get; set; }
        public int ActiveCount { get; set; }
    }
    private sealed class GridDimensionResponse { public int Rows { get; set; } public int Columns { get; set; } }
    private sealed class MoveIndexRequest { public int From { get; set; } public int Slot { get; set; } public int Count { get; set; } }
    private sealed class MoveIndexResponse { public bool Valid { get; set; } public int To { get; set; } }
    private sealed class ImportPlanRequest
    {
        public string[] Inputs { get; set; } = [];
        public string[] KnownSources { get; set; } = [];
        public string[] Extensions { get; set; } = [];
    }
    private sealed class ImportPlanResponse { public string[] Files { get; set; } = []; public string[] Candidates { get; set; } = []; }
    private sealed class CaptureUndoRequest
    {
        public ModeStateWire Layout { get; set; } = new();
        public PhotoWire[] Photos { get; set; } = [];
    }
    private sealed class SnapshotResponse { public string Snapshot { get; set; } = string.Empty; }
    private sealed class RecordUndoRequest
    {
        public string[] Undo { get; set; } = [];
        public string[] Redo { get; set; } = [];
        public string Snapshot { get; set; } = string.Empty;
    }
    private sealed class ApplyHistoryRequest
    {
        public string[] Undo { get; set; } = [];
        public string[] Redo { get; set; } = [];
        public bool IsUndo { get; set; }
        public string CurrentSnapshot { get; set; } = string.Empty;
    }
    private sealed class HistoryResponse
    {
        public bool Applied { get; set; }
        public ModeStateWire? RestoredLayout { get; set; }
        public PhotoResult[]? RestoredPhotos { get; set; }
        public string[] Undo { get; set; } = [];
        public string[] Redo { get; set; } = [];
    }
    private sealed class PrepareRequest
    {
        public PhotoWire[] Landscape { get; set; } = [];
        public PhotoWire[] Portrait { get; set; } = [];
        public ModeStateWire Layout { get; set; } = new();
        public int OutputWidth { get; set; }
        public PhotoWatermarkWire? Watermark { get; set; }
    }
    private sealed class PreparedJobDto
    {
        public string Key { get; set; } = string.Empty;
        public PhotoResult[] Photos { get; set; } = [];
        public BoundsResult Bounds { get; set; } = new();
        public double PixelsPerUnit { get; set; }
    }
    private sealed class PrepareResponse
    {
        public PreparedJobDto[] Jobs { get; set; } = [];
        public PhotoWatermarkResult? Watermark { get; set; }
    }

    private const int MaximumHistoryItems = 80;
    public static IReadOnlyList<string> ImageExtensions { get; } = Array.AsReadOnly(new[]
        { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif" });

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
        SummaryResponse response = PhotoNativeBridge.Execute<SummaryRequest, SummaryResponse>(
            "photo.layout.workspace.import-summary",
            new SummaryRequest { Sources = AllPhotos.Select(photo => photo.SourcePath).ToArray() });
        fullTooltip = response.FullTooltip ?? string.Empty;
        return response.Summary;
    }

    public string? GetOutputDirectory()
    {
        OutputDirectoryResponse response = PhotoNativeBridge.Execute<OutputDirectoryRequest, OutputDirectoryResponse>(
            "photo.layout.workspace.output-directory", new OutputDirectoryRequest
            {
                OutputDirectory = _settings.OutputDirectory,
                Sources = StoredPhotos.Select(photo => photo.SourcePath).ToArray()
            });
        return response.Directory;
    }

    public string GetPrintSizeHint(PhotoLayoutBounds bounds)
    {
        TextResponse response = PhotoNativeBridge.Execute<PrintHintRequest, TextResponse>(
            "photo.layout.workspace.print-hint", new PrintHintRequest
            {
                ActiveCount = Active.Count,
                Bounds = BoundsWire.From(bounds),
                Ppi = _settings.Ppi
            });
        return response.Text ?? string.Empty;
    }

    public PhotoLayoutBounds CalculateLayout() => PhotoLayoutBatchPlanner.ApplyLayout(Active.Select(tile => tile.Photo).ToArray(), Options);
    public (int Rows, int Columns) ResolveGrid() => PhotoLayoutBatchPlanner.ResolveGrid(Active.Count, Layout.Rows, Layout.Columns);

    public PhotoLayoutModeState WithGridDimension(bool changeRows, int value)
    {
        GridDimensionResponse response = PhotoNativeBridge.Execute<GridDimensionRequest, GridDimensionResponse>(
            "photo.layout.workspace.grid-dimension", new GridDimensionRequest
            {
                Rows = Layout.Rows,
                Columns = Layout.Columns,
                ChangeRows = changeRows,
                Value = value,
                ActiveCount = Active.Count
            });
        return Layout with { Rows = response.Rows, Columns = response.Columns };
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

    public string CaptureUndo()
        => PhotoNativeBridge.Execute<CaptureUndoRequest, SnapshotResponse>(
            "photo.layout.workspace.capture-undo", new CaptureUndoRequest
            {
                Layout = ModeStateWire.From(Layout),
                Photos = StoredPhotos.Select(PhotoWire.From).ToArray()
            }).Snapshot;

    public void RecordUndo(string snapshot)
    {
        HistoryResponse response = PhotoNativeBridge.Execute<RecordUndoRequest, HistoryResponse>(
            "photo.layout.workspace.record-undo", new RecordUndoRequest
            {
                Undo = _undoHistory.ToArray(),
                Redo = _redoHistory.ToArray(),
                Snapshot = snapshot ?? string.Empty
            });
        ReplaceHistory(response);
    }

    public bool ApplyHistory(bool undo)
    {
        HistoryResponse response = PhotoNativeBridge.Execute<ApplyHistoryRequest, HistoryResponse>(
            "photo.layout.workspace.apply-history", new ApplyHistoryRequest
            {
                Undo = _undoHistory.ToArray(),
                Redo = _redoHistory.ToArray(),
                IsUndo = undo,
                CurrentSnapshot = CaptureUndo()
            });
        if (!response.Applied || response.RestoredLayout is null) return false;
        ReplaceHistory(response);
        Layout = response.RestoredLayout.ToState();
        SetPhotos((response.RestoredPhotos ?? []).Select(PhotoResult.ToPhoto));
        return true;
    }

    private void ReplaceHistory(HistoryResponse response)
    {
        _undoHistory.Clear();
        _undoHistory.AddRange(response.Undo ?? []);
        _redoHistory.Clear();
        _redoHistory.AddRange(response.Redo ?? []);
    }

    public bool MovePhoto(IPhotoLayoutTile photo, int slot)
    {
        int from = photo is Tile tile ? Active.IndexOf(tile) : -1;
        MoveIndexResponse response = PhotoNativeBridge.Execute<MoveIndexRequest, MoveIndexResponse>(
            "photo.layout.workspace.move-index", new MoveIndexRequest
            {
                From = from,
                Slot = slot,
                Count = Active.Count
            });
        if (!response.Valid) return false;
        Tile moved = Active[from];
        Active.RemoveAt(from);
        Active.Insert(response.To, moved);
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
        ImportPlanResponse plan = PhotoNativeBridge.Execute<ImportPlanRequest, ImportPlanResponse>(
            "photo.layout.workspace.import-plan", new ImportPlanRequest
            {
                Inputs = inputs,
                KnownSources = StoredPhotos.Select(photo => photo.SourcePath).ToArray(),
                Extensions = ImageExtensions.ToArray()
            });
        string[] files = plan.Files ?? [];
        var additions = new List<PhotoLayoutPhoto>();
        int skipped = 0;
        foreach (string path in plan.Candidates ?? [])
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
        PrepareResponse response = PhotoNativeBridge.Execute<PrepareRequest, PrepareResponse>(
            "photo.layout.workspace.prepare-export", new PrepareRequest
            {
                Landscape = _landscape.Select(tile => PhotoWire.From(tile.Photo)).ToArray(),
                Portrait = _portrait.Select(tile => PhotoWire.From(tile.Photo)).ToArray(),
                Layout = ModeStateWire.From(Layout),
                OutputWidth = _settings.OutputWidth,
                Watermark = PhotoWatermarkWire.From(_watermark)
            });
        var jobs = new List<PhotoLayoutGroup>(response.Jobs.Length);
        foreach (PreparedJobDto job in response.Jobs)
        {
            PhotoLayoutPhoto[] photos = (job.Photos ?? []).Select(PhotoResult.ToPhoto).ToArray();
            Guid key = string.IsNullOrEmpty(job.Key) ? Guid.Empty : Guid.Parse(job.Key);
            jobs.Add(new PhotoLayoutGroup(key, photos, job.Bounds.ToBounds()) { PixelsPerUnit = job.PixelsPerUnit });
        }
        PhotoLayoutWatermark? watermark = response.Watermark is null
            ? null
            : PhotoWatermarkResult.ToWatermark(response.Watermark);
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
}
