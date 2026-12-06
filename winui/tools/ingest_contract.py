"""仅精确剥离段 3 的增补，保留旧外壳／整理页字节保护；任意额外改动仍失败。"""

SHELL_ITEM = '''      <NavigationViewItem Content="收卡台" Tag="ingest">
        <NavigationViewItem.Icon>
          <SymbolIcon Symbol="Download" />
        </NavigationViewItem.Icon>
      </NavigationViewItem>
'''
SHELL_EVENT = '''        private void OnContentNavigated(object sender, NavigationEventArgs args)
        {
            string? tag = args.SourcePageType == typeof(SorterPage) ? "sorter"
                : args.SourcePageType == typeof(IngestPage) ? "ingest" : null;
            if (tag is null) return;
            _syncingNavigation = true;
            try
            {
                foreach (object entry in Navigation.MenuItems)
                    if (entry is NavigationViewItem item && (item.Tag as string) == tag)
                        Navigation.SelectedItem = item;
            }
            finally { _syncingNavigation = false; }
            ContentFrame.BackStack.Clear();
        }

'''
SORTER_HANDOFF = '''            if (args.Parameter is string ingestRoot && !string.IsNullOrWhiteSpace(ingestRoot))
            {
                if (IsLocked)
                {
                    ShowPageError("未切换收卡目录", "整理页正在执行、选目录或确认撤销；当前目标未改变，请结束后回收卡台再点去整理。");
                }
                else SelectRoot(ingestRoot);
            }
'''
S3_CHANGED = {
    "src/MediaTools.WinUI/MainWindow.xaml", "src/MediaTools.WinUI/MainWindow.xaml.cs",
    "src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", "tools/verify_skeleton.py",
    "tools/test_verify_skeleton.py", "tools/verify_settings.py", "tools/test_verify_settings.py",
    "tools/verify_sorter.py",
}


def restore_additions(data, relative):
    """必须恰有规定增补，剥除后交给旧哈希保护；不是跳过整个文件。"""
    newline = "\r\n" if b"\r\n" in data else "\n"
    text = data.decode("utf-8").replace("\r\n", "\n")
    if relative.endswith("/MainWindow.xaml"):
        changes = [(SHELL_ITEM, ""), (' Navigated="OnContentNavigated"', "")]
    elif relative.endswith("/MainWindow.xaml.cs"):
        changes = [("using Microsoft.UI.Xaml.Navigation;\n", ""),
                   ("        private bool _syncingNavigation;\n", ""),
                   ("_syncingNavigation || ContentFrame is null", "ContentFrame is null"),
                   ('                "ingest" => typeof(IngestPage),\n', ""), (SHELL_EVENT, "")]
    elif relative.endswith("/Pages/SorterPage.xaml.cs"):
        changes = [(SORTER_HANDOFF, "")]
    else:
        return data
    for added, old in changes:
        if text.count(added) != 1:
            raise AssertionError("段零保护文件被改动：" + relative + "；段 3 精确增补不匹配")
        text = text.replace(added, old, 1)
    return text.replace("\n", newline).encode("utf-8")
