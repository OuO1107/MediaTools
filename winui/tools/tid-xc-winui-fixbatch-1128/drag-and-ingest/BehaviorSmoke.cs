#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

// 本文件的 UI/系统类型全部是隔离模拟。只运行真实页面方法和真实设置存储，不能代表原生事件到达或系统启动成功。
namespace Microsoft.UI.Xaml
{
    public enum Visibility { Visible, Collapsed }
    public class RoutedEventArgs : EventArgs { }
    public class Application { public static Application Current { get; set; } = null!; }
    public class DispatcherTimer
    {
        public TimeSpan Interval { get; set; }
        public event EventHandler<object>? Tick;
        public void Start() { }
        public void Stop() { }
    }
    public class Deferral
    {
        private readonly Action _complete;
        public Deferral(Action complete) { _complete = complete; }
        public void Complete() => _complete();
    }
    public class DragOverride { public string Caption { get; set; } = ""; public bool IsCaptionVisible { get; set; } }
    public class DragEventArgs : RoutedEventArgs
    {
        public DataPackageView DataView { get; set; } = new();
        public DataPackageOperation AcceptedOperation { get; set; }
        public bool Handled { get; set; }
        public DragOverride DragUIOverride { get; } = new();
        public int Deferrals { get; private set; }
        public int Completed { get; private set; }
        public Deferral GetDeferral() { Deferrals++; return new Deferral(() => Completed++); }
    }
}
namespace Microsoft.UI.Xaml.Navigation
{
    public enum NavigationCacheMode { Required }
    public class NavigationEventArgs : EventArgs { }
}
namespace Microsoft.UI.Xaml.Controls
{
    public class Control
    {
        private bool _enabled = true;
        public readonly List<bool> EnabledAssignments = new();
        public bool IsEnabled { get => _enabled; set { _enabled = value; EnabledAssignments.Add(value); } }
        public Visibility Visibility { get; set; }
    }
    public class Page : Control
    {
        public Navigation.NavigationCacheMode NavigationCacheMode { get; set; }
        public Frame Frame { get; } = new();
        public XamlRoot XamlRoot { get; } = new();
        protected virtual void OnNavigatedTo(Navigation.NavigationEventArgs args) { }
        protected virtual void OnNavigatedFrom(Navigation.NavigationEventArgs args) { }
    }
    public class XamlRoot { public Environment ContentIslandEnvironment { get; } = new(); }
    public class Environment { public int AppWindowId => 1; }
    public class Frame { public bool Navigate(Type type, object parameter) => true; }
    public class Grid : Control { }
    public class Border : Control { }
    public class ColumnDefinition : Control { }
    public class StackPanel : Control { }
    public class Button : Control { public object? Tag { get; set; } }
    public class CheckBox : Control { public bool? IsChecked { get; set; } }
    public class SelectionChangedEventArgs : RoutedEventArgs { }
    public class ComboBox : Control { public object? ItemsSource { get; set; } public object? SelectedItem { get; set; } }
    public class ListView : Control { public object? ItemsSource { get; set; } }
    public class TextBlock : Control { public string Text { get; set; } = ""; }
    public class InfoBar : Control
    {
        public bool IsOpen { get; set; }
        public string Title { get; set; } = "";
        public string Message { get; set; } = "";
    }
    public class ProgressBar : Control { public double Value { get; set; } public bool IsIndeterminate { get; set; } }
}
namespace Microsoft.Windows.Storage.Pickers
{
    public class FolderPicker
    {
        public FolderPicker(int id) { }
        public Task<global::Windows.Storage.StorageFolder?> PickSingleFolderAsync() => Task.FromResult<global::Windows.Storage.StorageFolder?>(null);
    }
}
namespace Windows.ApplicationModel.DataTransfer
{
    public enum DataPackageOperation { None, Copy }
    public static class StandardDataFormats { public const string StorageItems = "StorageItems"; }
    public class DataPackageView
    {
        public bool HasStorageItems { get; set; } = true;
        public IReadOnlyList<IStorageItem> Items { get; set; } = Array.Empty<IStorageItem>();
        public Task<IReadOnlyList<IStorageItem>>? Pending { get; set; }
        public bool Contains(string value) => HasStorageItems;
        public Task<IReadOnlyList<IStorageItem>> GetStorageItemsAsync() => Pending ?? Task.FromResult(Items);
    }
}
namespace Windows.Storage
{
    public interface IStorageItem { string Path { get; } }
    public sealed class StorageFolder : IStorageItem
    {
        public string Path { get; set; } = "";
        public static Task<StorageFolder> GetFolderFromPathAsync(string path) => Task.FromResult(new StorageFolder { Path = path });
    }
    public sealed class StorageFile : IStorageItem { public string Path { get; set; } = ""; }
}
namespace Windows.System
{
    public static class Launcher
    {
        public static readonly List<string> Calls = new();
        public static bool Result = true;
        public static Task<bool> LaunchFolderAsync(StorageFolder folder) { Calls.Add(folder.Path); return Task.FromResult(Result); }
    }
}
namespace MediaTools.WinUI
{
    internal sealed class App : Application { internal SettingsService Settings { get; set; } = null!; }
}
namespace MediaTools.WinUI.Pages
{
    internal sealed class SorterPage : Page { }
}

internal static class BehaviorSmoke
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _passed;
    private static void Check(string name, bool passed)
    {
        if (!passed) throw new InvalidOperationException("FAIL " + name);
        _passed++;
        Console.WriteLine("PASS " + name);
    }
    private static T Field<T>(IngestPage page, string name) => (T)typeof(IngestPage).GetField(name, Private)!.GetValue(page)!;
    private static void Set(IngestPage page, string name, object? value) => typeof(IngestPage).GetField(name, Private)!.SetValue(page, value);
    private static object? Call(IngestPage page, string name, params object[] args) => typeof(IngestPage).GetMethod(name, Private)!.Invoke(page, args);
    private static IngestPage NewPage(SettingsService settings)
    {
        Application.Current = new MediaTools.WinUI.App { Settings = settings };
        return new IngestPage();
    }
    private static DragEventArgs Drop(params IStorageItem[] items) => new() { DataView = new() { Items = items } };
    private static Task Auto(IngestPage page, bool enabled = true, bool cancelled = false) =>
        (Task)Call(page, "AutoOpenVerifiedDirectoriesAsync", enabled, cancelled)!;
    private static IngestSession Verified(string first, string second)
    {
        var session = new IngestSession { EnumerationComplete = true };
        session.Files.Add(new IngestFile { State = IngestState.Verified });
        session.Directories.Add(first);
        session.Directories.Add(second);
        session.ManifestPaths.Add(Path.Combine(first, "manifest.json"));
        return session;
    }
    public static async Task Main(string[] args)
    {
        string root = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(root);
        var store = new JsonSettingsStore(Path.Combine(root, "settings"));
        var settings = new SettingsService(store);
        IngestPage page = NewPage(settings);
        Check("默认勾选读取实际SettingsService", Field<CheckBox>(page, "OpenAfterBox").IsChecked == true);
        Field<CheckBox>(page, "OpenAfterBox").IsChecked = false;
        Call(page, "OnOpenAfterChanged", page, new RoutedEventArgs());
        Check("取消勾选真实落盘且Copy保留", !new SettingsService(store).Snapshot.IngestOpenOutputFolder);
        page = NewPage(new SettingsService(store));
        Check("重建页面恢复未勾选", Field<CheckBox>(page, "OpenAfterBox").IsChecked == false);
        Field<CheckBox>(page, "OpenAfterBox").IsChecked = true;
        Call(page, "OnOpenAfterChanged", page, new RoutedEventArgs());
        Check("勾选true真实落盘", new SettingsService(store).Snapshot.IngestOpenOutputFolder);

        var readOnly = NewPage(SettingsService.ReadOnly("模拟坏设置"));
        Field<CheckBox>(readOnly, "OpenAfterBox").IsChecked = false;
        Call(readOnly, "OnOpenAfterChanged", readOnly, new RoutedEventArgs());
        Check("只读设置禁用/回滚且错误可见", !Field<CheckBox>(readOnly, "OpenAfterBox").IsEnabled
              && Field<CheckBox>(readOnly, "OpenAfterBox").IsChecked == true && Field<InfoBar>(readOnly, "PageFeedback").IsOpen);
        string blocked = Path.Combine(root, "blocker");
        File.WriteAllText(blocked, "不是目录");
        var brokenSettings = new SettingsService(new JsonSettingsStore(Path.Combine(blocked, "settings")));
        var brokenPage = NewPage(brokenSettings);
        Field<CheckBox>(brokenPage, "OpenAfterBox").IsChecked = false;
        Call(brokenPage, "OnOpenAfterChanged", brokenPage, new RoutedEventArgs());
        Check("真实落盘失败回滚快照与勾选", brokenSettings.Snapshot.IngestOpenOutputFolder
              && Field<CheckBox>(brokenPage, "OpenAfterBox").IsChecked == true && Field<InfoBar>(brokenPage, "PageFeedback").IsOpen);

        var card = new RemovableCard(Path.Combine(root, "source-card"), "测试来源卡");
        Field<ComboBox>(page, "DriveSelector").SelectedItem = card;
        string destination = Path.Combine(root, "custom-output");
        var over = Drop(new StorageFolder { Path = destination });
        Call(page, "OnPageDragOver", page, over);
        Check("拖悬Copy提示明确设为目的地", over.Handled && over.AcceptedOperation == DataPackageOperation.Copy
              && over.DragUIOverride.Caption == "设为拷入目的地");
        var drop = Drop(new StorageFolder { Path = destination });
        Call(page, "OnPageDrop", page, drop);
        Check("有效单文件夹只设自定义目的地且未开工", Field<string>(page, "_customDestination") == destination
              && ReferenceEquals(Field<ComboBox>(page, "DriveSelector").SelectedItem, card)
              && Field<object?>(page, "_session") is null && Field<object?>(page, "_cancellation") is null
              && drop.Completed == 1 && drop.AcceptedOperation == DataPackageOperation.Copy);
        foreach (var rejected in new[] {
            Drop(), Drop(new StorageFile { Path = Path.Combine(root, "clip.mov") }),
            Drop(new StorageFolder { Path = destination }, new StorageFolder { Path = root }),
            Drop(new StorageFolder { Path = "" }), new DragEventArgs { DataView = new() { HasStorageItems = false } } })
        {
            Call(page, "OnPageDrop", page, rejected);
            Check("无效载荷不变更目标/无Copy/完成deferral", Field<string>(page, "_customDestination") == destination
                  && rejected.AcceptedOperation == DataPackageOperation.None && rejected.Deferrals == rejected.Completed
                  && Field<InfoBar>(page, "PageFeedback").IsOpen);
        }
        var pendingData = new TaskCompletionSource<IReadOnlyList<IStorageItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingDrop = Drop();
        pendingDrop.DataView.Pending = pendingData.Task;
        Call(page, "OnPageDrop", page, pendingDrop);
        var secondDrop = Drop(new StorageFolder { Path = root });
        Call(page, "OnPageDrop", page, secondDrop);
        Check("异步载荷等待中持有选择锁和deferral", Field<bool>(page, "_selectingDestination")
              && pendingDrop.Completed == 0 && secondDrop.Deferrals == 0 && !Field<Button>(page, "StartButton").IsEnabled);
        pendingData.SetResult(new IStorageItem[] { new StorageFolder { Path = destination } });
        for (int count = 0; count < 1000 && Field<bool>(page, "_selectingDestination"); count++) await Task.Delay(1);
        Check("异步载荷完成后释放选择锁和deferral", !Field<bool>(page, "_selectingDestination")
              && pendingDrop.Completed == 1 && Field<string>(page, "_customDestination") == destination);
        var failedDrop = Drop();
        failedDrop.DataView.Pending = Task.FromException<IReadOnlyList<IStorageItem>>(new IOException("模拟载荷读取失败"));
        Call(page, "OnPageDrop", page, failedDrop);
        Check("拖放读取异常显示HRESULT并完成deferral", failedDrop.Completed == 1
              && Field<InfoBar>(page, "PageFeedback").Message.Contains("0x") && Field<string>(page, "_customDestination") == destination);
        foreach (string busyField in new[] { "_opening", "_selectingDestination" })
        {
            Set(page, busyField, true);
            var busyDrop = Drop(new StorageFolder { Path = root });
            Call(page, "OnPageDrop", page, busyDrop);
            Check("交互锁拒绝拖放：" + busyField, busyDrop.Deferrals == 0 && Field<string>(page, "_customDestination") == destination);
            Set(page, busyField, false);
        }
        Call(page, "BeginOperation", "模拟收卡中");
        var busyOver = Drop(new StorageFolder { Path = root });
        Call(page, "OnPageDragOver", page, busyOver);
        var activeDrop = Drop(new StorageFolder { Path = root });
        Call(page, "OnPageDrop", page, activeDrop);
        Check("收卡中拒绝拖放并禁用选项", busyOver.AcceptedOperation == DataPackageOperation.None
              && activeDrop.Deferrals == 0 && !Field<CheckBox>(page, "OpenAfterBox").IsEnabled);
        Call(page, "EndOperation");

        string output1 = Path.Combine(root, "out1"), output2 = Path.Combine(root, "out2");
        var session = Verified(output1, output2);
        Set(page, "_session", session);
        Launcher.Calls.Clear();
        await Auto(page, enabled: false);
        await Auto(page, cancelled: true);
        Check("未勾选或晚到取消均不自动打开", Launcher.Calls.Count == 0);
        session.EnumerationComplete = false; await Auto(page); session.EnumerationComplete = true;
        session.Cancelled = true; await Auto(page); session.Cancelled = false;
        session.Error = "枚举失败"; await Auto(page); session.Error = "";
        session.ManifestError = "清单写入失败"; await Auto(page); session.ManifestError = "";
        session.ManifestPaths.Clear(); await Auto(page); session.ManifestPaths.Add("manifest");
        foreach (var state in new[] { IngestState.Pending, IngestState.Copying, IngestState.Conflict,
                 IngestState.Failed, IngestState.Cancelled, IngestState.Unsupported })
        {
            session.Files[0].State = state;
            await Auto(page);
            Check("非全核验状态不打开：" + state, Launcher.Calls.Count == 0);
        }
        session.Files[0].State = IngestState.Verified;
        session.Directories.Add(output1);
        Button startButton = Field<Button>(page, "StartButton");
        startButton.EnabledAssignments.Clear();
        await Auto(page);
        Check("全核验打开所有实际目录且去重", Launcher.Calls.Count == 2 && Launcher.Calls[0] == output1 && Launcher.Calls[1] == output2);
        Check("多目录打开全过程仅最后一次启控", startButton.EnabledAssignments.Count >= 3
              && startButton.EnabledAssignments[^1] && startButton.EnabledAssignments.GetRange(0,
                  startButton.EnabledAssignments.Count - 1).TrueForAll(value => !value));
        Launcher.Result = false;
        await Auto(page);
        Check("模拟Launcher拒绝仍保留核验成功并显示错误", session.AllVerified && Field<InfoBar>(page, "PageFeedback").Title == "打开文件夹失败");
        Console.WriteLine($"PASS {_passed} 组；仅模拟 UI 边界与真实设置IO，未调用 Windows/Explorer/WinUI。");
    }
}
