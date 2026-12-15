from pathlib import Path
import json
import sys
import xml.etree.ElementTree as ET

WINUI = Path(__file__).resolve().parents[1]
PAGE_XAML = WINUI / "src/MediaTools.WinUI/Pages/BossKeyPage.xaml"
PAGE_CS = WINUI / "src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def inspect():
    tree = ET.parse(PAGE_XAML).getroot()
    code = PAGE_CS.read_text(encoding="utf-8-sig")
    parent_map = {child: parent for parent in tree.iter() for child in parent}

    def names_in_scope(parent):
        found = {}
        for node in parent:
            if node.tag in (P + "ControlTemplate", P + "DataTemplate"):
                names_in_scope(node)
                continue
            name = node.get(X + "Name")
            children = names_in_scope(node)
            if name:
                require(name not in children, "存在重复控件名称 " + name)
                children[name] = node
            require(not found.keys() & children.keys(), "同一作用域内存在重复控件名称")
            found.update(children)
        return found

    nodes = names_in_scope(tree)
    require(nodes["BossWorkspace"].tag == P + "ScrollViewer" and "BossLayout" in nodes, "缺少 Studio 工作区")
    require(all(name in nodes for name in ("DeskCanvas", "PresetList", "BoundWindowsList", "WindowPickerList")), "缺少微缩桌面、预设或多选")
    actions = {"StartButton": "OnStart", "StopButton": "OnStop", "RestoreButton": "OnRestore",
               "ToggleButton": "OnToggle", "RecordButton": "OnRecord", "ApplyCandidateButton": "OnApply",
               "DiscardCandidateButton": "OnDiscardCandidate", "RebindLegacyButton": "OnRebindLegacy"}
    for name, action in actions.items():
        button = nodes[name]
        require(button.tag == P + "Button" and button.get("Click") == action and button.get("Content"), name)
    preset_actions = {"PresetNameBox": None, "SavePresetButton": "OnSavePreset",
                      "RenamePresetButton": "OnRenamePreset", "DeletePresetButton": "OnDeletePreset"}
    for name, action in preset_actions.items():
        node = nodes[name]
        require(node.tag in (P + "TextBox", P + "Button"), name)
        current = node
        while current is not None:
            require(current.get("Visibility") != "Collapsed", name + " 被折叠隐藏")
            current = parent_map.get(current)
        if action:
            require(node.tag == P + "Button" and node.get("Click") == action and node.get("Content"), name)
        actions[name] = action
    require("PresetManagementBorder" in nodes, "场景管理区域缺少可见性验收锚点")
    require(nodes["PresetManagementBorder"].get("Visibility") != "Collapsed", "场景管理区域被隐藏")
    for text in ("button.Click += OnRecord", "AutomationProperties.SetName(button,", "HotkeyCapButton_",
                 "cancel.Click += OnRecord", "args.Key == VirtualKey.Escape", "state.HiddenCount",
                 "ToggleButton.Visibility = state.Connected && !state.Hidden", "RestoreButton.Visibility = state.Connected && state.Hidden",
                 "StartButton.Visibility = state.Connected ? Visibility.Collapsed", "StopButton.Visibility = state.Connected ? Visibility.Visible",
                 "_controller.Snapshot", 'CommandAsync("suspend")', 'CommandAsync("resume")', 'CommandAsync("apply", candidate)',
                 "_controller.Preferences.Save(candidate)", "_recordingGuard.CanComplete", "CompatibilityInfo.IsOpen = options.HideTray"):
        require(text in code, "缺少交互约束 " + text)
    for name, handler in {"ChooseWindowButton": "OnChooseWindow", "ClearOfflineButton": "OnClearOffline",
                          "PickerDoneButton": "OnWindowPickerCompleted", "PickerCancelButton": "OnWindowPickerCancelled"}.items():
        require(nodes[name].get("Click") == handler and ("void " + handler + "(") in code, "选择器接线错误 " + name)
        actions[name] = handler
    require(nodes["WindowPickerList"].get("SelectionMode") == "Multiple", "选择器应支持多选")
    home = (PAGE_CS.parent / "HomePage.xaml.cs").read_text(encoding="utf-8-sig")
    require("HeaderStatus.Text = state.Summary" in code and "BossState.Text = boss.Summary" in home, "首页和页头应共用状态映射")
    for condition in ("BossKeyTargets.ResolveAll", "BossKeyPacket.MaximumBindings", "BossKeyPacket.ValidateBindings(selected)",
                      "_pickerRoots.Clear()", "_existingPopups.Clear()", "WindowPickerList.ItemsSource = null", "_legacyDialog?.Hide()",
                      "_iconPending.Remove(path)", "_iconOrder.Dequeue()", "IconRetryMilliseconds"):
        require(condition in code, "缺少选择器或图标保护 " + condition)
    require(nodes["CompatibilityInfo"].get("IsOpen") == "False", "兼容提示应默认关闭")
    require("sampleBindings" not in code, "禁止用演示数据代替守护状态")
    return {"result": "PASS", "actions": len(actions), "scope": "Studio 老板键接线静态自检"}


if __name__ == "__main__":
    try:
        print(json.dumps(inspect(), ensure_ascii=False))
    except Exception as error:
        print(json.dumps({"result": "FAIL", "error": str(error)}, ensure_ascii=False))
        sys.exit(1)
