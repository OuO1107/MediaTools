#!/usr/bin/env python3
"""收卡页结构/状态/时序检查；不冒充原生 XAML 布局、截图或交互验收。"""
from datetime import datetime
import hashlib
import json
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
UI = ROOT / "winui/src/MediaTools.WinUI/Pages"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"


def section(text, name, next_name):
    return text[text.index(name):text.index(next_name, text.index(name))]


def main():
    cs_path = UI / "IngestPage.xaml.cs"
    xaml_path = UI / "IngestPage.xaml"
    cs = cs_path.read_text()
    xaml = xaml_path.read_text()
    tree = ET.fromstring(xaml)
    controls = {node.attrib[X + "Name"]: node for node in tree.iter() if X + "Name" in node.attrib}
    checks = {}
    checks["separate_copy_and_verification_summaries"] = all(name in controls for name in ("CopySummaryText", "VerificationSummaryText"))
    checks["separate_accessible_progress"] = all("AutomationProperties.Name" in controls[name].attrib for name in ("OperationProgress", "VerificationProgress"))
    complete = section(cs, "private async Task CompleteCopyAsync", "private async Task AutoOpenCopiedDirectoriesAsync")
    checks["copy_result_and_controls_before_background_verify"] = complete.index("ShowResult()") < complete.index("UpdateControls()") < complete.index("_service.VerifyAsync")
    checks["auto_open_does_not_wait_for_verification"] = complete.index("_service.VerifyAsync") < complete.index("await AutoOpenCopiedDirectoriesAsync") < complete.index("await verification")
    auto = section(cs, "private async Task AutoOpenCopiedDirectoriesAsync", "private async void OnContinueVerification")
    checks["auto_open_uses_all_copied_actual_directories"] = "_session?.AllCopied != true" in auto and "_session.Directories" in auto and "AllVerified" not in auto.replace("// 自动打开只看完整拷贝，不再等待 AllVerified；校验取消不撤销已经拷完的事实。", "")
    navigate = section(cs, "protected override void OnNavigatedFrom", "private void ShowPreview")
    checks["navigation_stops_display_only"] = "_timer.Stop()" in navigate and "Cancel(" not in navigate and "Dispose(" not in navigate
    opener = section(cs, "private async void OnOpenFolder", "private async Task OpenDirectoryAsync")
    checks["manual_open_available_during_verification"] = "IsBusy && !_verifying" in opener
    controls_code = section(cs, "private void UpdateControls()", "private async void OnStart")
    checks["incomplete_all_verified_can_continue"] = "_session.AllCopied" in controls_code and "VerificationState == IngestVerificationState.Incomplete" in controls_code
    checks["source_card_retention_visible"] = "保持原卡连接" in xaml and "源卡不在" in xaml
    checks["old_fingerprint_claim_removed"] = "拷贝时记录的源" not in cs and "不依赖源卡" not in cs
    checks["all_five_verification_states_present"] = all("IngestVerificationState." + state in cs for state in ("NotStarted", "Running", "Passed", "Failed", "Incomplete"))
    checks["bad_files_red_and_individual_retry"] = "SystemFillColorCriticalBrush" in xaml and 'Click="OnRetry"' in xaml and "FailureVisibility" in xaml
    checks["manifest_load_and_continue_native_picker"] = all(value in cs for value in ("FileOpenPicker", "LoadManifestAsync", "OnContinueVerification"))
    checks["new_hint_wraps"] = all(node.attrib.get("TextWrapping") == "Wrap" for node in tree.iter() if "保持原卡连接" in node.attrib.get("Text", ""))
    failures = [key for key, passed in checks.items() if not passed]
    result = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "result": "PASS_STATIC_ONLY" if not failures else "FAIL", "checks": checks, "failures": failures,
              "sources": {str(path.relative_to(ROOT)): hashlib.sha256(path.read_bytes()).hexdigest() for path in (cs_path, xaml_path)},
              "limitations": ["未真机构建", "未启动原生 WinUI", "未验证深浅色/缩放/窄窗布局，无真实界面截图"]}
    (HERE / "page-check.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(result, ensure_ascii=False, indent=2))
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
