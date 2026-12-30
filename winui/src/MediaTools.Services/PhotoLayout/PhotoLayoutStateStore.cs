#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Core;
using MediaTools.Core.Logging;

namespace MediaTools.Services.PhotoLayout;

internal sealed class PhotoLayoutStateStore
{
    private sealed class StatePathsRequest { public string Directory { get; set; } = string.Empty; }
    private sealed class StatePathsResponse
    {
        public string StatePath { get; set; } = string.Empty;
        public string WatermarkStatePath { get; set; } = string.Empty;
        public string ExportSettingsPath { get; set; } = string.Empty;
        public string OrientationStatePath { get; set; } = string.Empty;
    }
    private sealed class PathRequest { public string Path { get; set; } = string.Empty; }
    private sealed class LayoutResponse { public ModeStateWire State { get; set; } = new(); public string Warning { get; set; } = string.Empty; }
    private sealed class PhotosResponse { public PhotoResult[] Photos { get; set; } = []; public string Warning { get; set; } = string.Empty; }
    private sealed class WatermarkResponse { public PhotoWatermarkResult Watermark { get; set; } = new(); public string Warning { get; set; } = string.Empty; }
    private sealed class ExportSettingsResponse { public ExportSettingsResult Settings { get; set; } = new(); public string Warning { get; set; } = string.Empty; }
    private sealed class SaveCanvasRequest
    {
        public string StatePath { get; set; } = string.Empty;
        public string OrientationPath { get; set; } = string.Empty;
        public PhotoWire[] Photos { get; set; } = [];
        public ModeStateWire Layout { get; set; } = new();
        public string? TestRoot { get; set; }
    }
    private sealed class SaveWatermarkRequest
    {
        public string Path { get; set; } = string.Empty;
        public PhotoWatermarkWire Watermark { get; set; } = new();
        public string? TestRoot { get; set; }
    }
    private sealed class SaveWatermarkResponse { public PhotoWatermarkResult Watermark { get; set; } = new(); }
    private sealed class SaveExportSettingsRequest
    {
        public string Path { get; set; } = string.Empty;
        public ExportSettingsWire Settings { get; set; } = new();
        public string? TestRoot { get; set; }
    }
    private sealed class SaveExportSettingsResponse { public ExportSettingsResult Settings { get; set; } = new(); }

    private readonly string _statePath;
    private readonly string _watermarkStatePath;
    private readonly string _exportSettingsPath;
    private readonly string _orientationStatePath;

    internal PhotoLayoutStateStore(string? directory)
    {
        string root = directory ?? AppPaths.AppFolder;
        StatePathsResponse paths = PhotoNativeBridge.Execute<StatePathsRequest, StatePathsResponse>(
            "photo.layout.state.paths", new StatePathsRequest { Directory = root });
        _statePath = paths.StatePath;
        _watermarkStatePath = paths.WatermarkStatePath;
        _exportSettingsPath = paths.ExportSettingsPath;
        _orientationStatePath = paths.OrientationStatePath;
    }

    private static string? TestRoot => AppPaths.IsTestIsolationEnabled ? AppPaths.TestRoot : null;

    internal PhotoLayoutModeState LoadLayout()
    {
        LayoutResponse response = PhotoNativeBridge.Execute<PathRequest, LayoutResponse>(
            "photo.layout.state.load-layout", new PathRequest { Path = _orientationStatePath });
        if (!string.IsNullOrEmpty(response.Warning)) AppLog.Warn("照片拼版", response.Warning);
        return response.State.ToState();
    }

    internal PhotoLayoutPhoto[] LoadPhotos()
    {
        PhotosResponse response = PhotoNativeBridge.Execute<PathRequest, PhotosResponse>(
            "photo.layout.state.load-photos", new PathRequest { Path = _statePath });
        if (!string.IsNullOrEmpty(response.Warning)) AppLog.Warn("照片拼版", response.Warning);
        return (response.Photos ?? []).Select(PhotoResult.ToPhoto).ToArray();
    }

    internal PhotoLayoutWatermark LoadWatermark()
    {
        WatermarkResponse response = PhotoNativeBridge.Execute<PathRequest, WatermarkResponse>(
            "photo.layout.state.load-watermark", new PathRequest { Path = _watermarkStatePath });
        if (!string.IsNullOrEmpty(response.Warning)) AppLog.Warn("照片拼版", response.Warning);
        return PhotoWatermarkResult.ToWatermark(response.Watermark);
    }

    internal PhotoLayoutExportSettings LoadExportSettings()
    {
        ExportSettingsResponse response = PhotoNativeBridge.Execute<PathRequest, ExportSettingsResponse>(
            "photo.layout.state.load-export-settings", new PathRequest { Path = _exportSettingsPath });
        if (!string.IsNullOrEmpty(response.Warning)) AppLog.Warn("照片拼版", response.Warning);
        var settings = new PhotoLayoutExportSettings();
        response.Settings.ApplyTo(settings);
        return settings;
    }

    internal void SaveCanvas(IEnumerable<PhotoLayoutPhoto> photos, PhotoLayoutModeState layout)
    {
        var request = new SaveCanvasRequest
        {
            StatePath = _statePath,
            OrientationPath = _orientationStatePath,
            Photos = photos.Select(PhotoWire.From).ToArray(),
            Layout = ModeStateWire.From(layout),
            TestRoot = TestRoot
        };
        try
        {
            PhotoNativeBridge.Execute<SaveCanvasRequest, NativeEmptyResponse>("photo.layout.state.save-canvas", request);
        }
        catch (PhotoNativeException error)
        {
            throw new IOException(error.Message, error);
        }
    }

    internal void SaveWatermark(PhotoLayoutWatermark watermark)
    {
        var request = new SaveWatermarkRequest
        {
            Path = _watermarkStatePath,
            Watermark = PhotoWatermarkWire.From(watermark),
            TestRoot = TestRoot
        };
        try
        {
            SaveWatermarkResponse response = PhotoNativeBridge.Execute<SaveWatermarkRequest, SaveWatermarkResponse>(
                "photo.layout.state.save-watermark", request);
            PhotoWatermarkResult.Apply(response.Watermark, watermark);
        }
        catch (PhotoNativeException error)
        {
            throw new IOException(error.Message, error);
        }
    }

    internal void SaveExportSettings(PhotoLayoutExportSettings settings)
    {
        var request = new SaveExportSettingsRequest
        {
            Path = _exportSettingsPath,
            Settings = ExportSettingsWire.From(settings),
            TestRoot = TestRoot
        };
        try
        {
            SaveExportSettingsResponse response = PhotoNativeBridge.Execute<SaveExportSettingsRequest, SaveExportSettingsResponse>(
                "photo.layout.state.save-export-settings", request);
            response.Settings.ApplyTo(settings);
        }
        catch (PhotoNativeException error)
        {
            throw new IOException(error.Message, error);
        }
    }
}
