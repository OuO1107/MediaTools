#!/usr/bin/env python3
"""静态门禁回归测试；只改 winui/evidence 下的隔离夹具，不编译或运行应用。"""

import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest
from unittest.mock import Mock, call, patch
import xml.etree.ElementTree as ET


SPEC = importlib.util.spec_from_file_location(
    "verify_skeleton", Path(__file__).with_name("verify_skeleton.py")
)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("无法加载同目录的 verify_skeleton.py")
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)
SOURCE_WINUI = VERIFY.WINUI
SOURCE_ROOT = VERIFY.ROOT
BASELINE = "fixture-baseline"


class VerifySkeletonTests(unittest.TestCase):
    def setUp(self):
        # 所有破坏性负控只操作副本；旧源码仅按字节读取，绝不执行。
        temporary = tempfile.TemporaryDirectory(
            prefix="test-verify-", dir=SOURCE_WINUI / "evidence"
        )
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.winui = self.root / "winui"
        self.winui.mkdir()
        shutil.copytree(SOURCE_WINUI / "src", self.winui / "src")
        # 老板键实页使用固定集成合同；只拷静态工具，不需要段 5 evidence 或前段门禁。
        (self.winui / "tools").mkdir()
        shutil.copy2(SOURCE_WINUI / "tools/bosskey_contract.py", self.winui / "tools/bosskey_contract.py")
        for name in ("Directory.Build.props", "MediaTools.WinUI.sln"):
            shutil.copy2(SOURCE_WINUI / name, self.winui / name)

        sources = set().union(*VERIFY.EXPECTED_LINKS.values()) | {
            "src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py",
            "src/MediaTools.Modules/Scripts/sort_manifest.py",
            "src/MediaTools.Modules/Scripts/jianying_resolve_pipeline.py",
            "src/MediaTools.Modules/Scripts/jianying_to_resolve.py",
        }
        self.baseline_data = {}
        for relative in sources:
            data = (SOURCE_ROOT / relative).read_bytes()
            destination = self.root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(data)
            self.baseline_data[relative] = data

        paths = patch.multiple(VERIFY, ROOT=self.root, WINUI=self.winui)
        paths.start()
        self.addCleanup(paths.stop)
        baseline_git = patch.object(VERIFY, "git", side_effect=self.read_baseline)
        baseline_git.start()
        self.addCleanup(baseline_git.stop)

    def read_baseline(self, *arguments):
        self.assertEqual(len(arguments), 2)
        self.assertEqual(arguments[0], "show")
        prefix = BASELINE + ":"
        self.assertTrue(arguments[1].startswith(prefix))
        return self.baseline_data[arguments[1][len(prefix):]]

    def project(self, name):
        return self.winui / "src" / name / (name + ".csproj")

    def rewrite_xml(self, path, change):
        tree = ET.parse(path)
        change(tree)
        tree.write(path, encoding="utf-8")

    def assert_rejected(self, message):
        with self.assertRaisesRegex(AssertionError, message):
            VERIFY.inspect(BASELINE)

    def test_valid_structure_and_sixteen_links(self):
        # 这里只确认结构正向路径；范围门禁由独立测试和真实 CLI 检查。
        with patch.object(VERIFY, "inspect_bosskey", wraps=VERIFY.inspect_bosskey) as bosskey:
            checks, linked = VERIFY.inspect(BASELINE)
        bosskey.assert_called_once_with(self.winui)
        self.assertEqual(len(checks), 7)
        self.assertTrue(any("五个业务页入口及独立老板键/agent合同" in item for item in checks))
        self.assertEqual(len(linked), 16)
        for project, expected in VERIFY.EXPECTED_LINKS.items():
            self.assertEqual(
                {item["path"] for item in linked if item["project"] == project},
                expected,
            )
        for item in linked:
            self.assertEqual(
                item["sha256"], VERIFY.digest(self.baseline_data[item["path"]])
            )

    def test_duplicate_scripts_are_rejected(self):
        def duplicate(tree):
            scripts = tree.findall("./ItemGroup/Content")
            scripts[1].attrib.update(scripts[0].attrib)

        self.rewrite_xml(self.project("MediaTools.Services"), duplicate)
        self.assert_rejected("必须各登记一次两份不同的整理脚本")

    def test_non_strict_package_versions_are_rejected(self):
        project = self.project("MediaTools.WinUI")
        original = project.read_bytes()
        cases = (
            ("Microsoft.WindowsAppSDK", "2.7.0"),
            ("Microsoft.WindowsAppSDK", "[2.7.0,)"),
            ("Microsoft.WindowsAppSDK", "*"),
            ("Microsoft.Windows.SDK.BuildTools", "10.0.26100.9457"),
            ("Microsoft.Windows.SDK.BuildTools", "[10.0.26100.9457,)"),
            ("Microsoft.Windows.SDK.BuildTools", "*"),
        )
        for package, version in cases:
            with self.subTest(package=package, version=version):
                project.write_bytes(original)
                self.rewrite_xml(
                    project,
                    lambda tree: tree.find(
                        f'./ItemGroup/PackageReference[@Include="{package}"]'
                    ).set("Version", version),
                )
                self.assert_rejected("NuGet 必须使用单版本闭区间")

    def test_script_publish_copy_is_required(self):
        self.rewrite_xml(
            self.project("MediaTools.Services"),
            lambda tree: tree.find("./ItemGroup/Content").set(
                "CopyToPublishDirectory", "Never"
            ),
        )
        self.assert_rejected("脚本不复制到发布输出")

    def test_linked_source_drift_is_rejected(self):
        source = self.root / "src/MediaTools.Core/AppPaths.cs"
        source.write_bytes(source.read_bytes() + "\n// 隔离负控：基线漂移。\n".encode())
        self.assert_rejected("链接源偏离安全基线")

    def test_linked_source_ui_dependency_is_rejected(self):
        source = self.root / "src/MediaTools.Core/AppPaths.cs"
        source.write_bytes(source.read_bytes() + b"\nusing System.Windows;\n")
        self.assert_rejected("链接源码引入 UI")

    def test_compile_wildcard_is_rejected(self):
        self.rewrite_xml(
            self.project("MediaTools.Shared"),
            lambda tree: tree.find("./ItemGroup/Compile").set("Include", "*.cs"),
        )
        self.assert_rejected("禁止 Compile 通配")

    def test_dependency_direction_is_enforced(self):
        self.rewrite_xml(
            self.project("MediaTools.Services"),
            lambda tree: tree.find("./ItemGroup/ProjectReference").set(
                "Include", r"..\MediaTools.Windows\MediaTools.Windows.csproj"
            ),
        )
        self.assert_rejected("MediaTools.Services 依赖方向错误")

    def test_agent_reference_is_build_only(self):
        project = self.project("MediaTools.WinUI")
        original = project.read_bytes()
        for value in (None, "true"):
            with self.subTest(reference_output_assembly=value):
                project.write_bytes(original)

                def change(tree):
                    reference = next(item for item in tree.findall("./ItemGroup/ProjectReference")
                                     if "MediaTools.BossKeyAgent" in item.attrib["Include"])
                    if value is None:
                        reference.attrib.pop("ReferenceOutputAssembly", None)
                    else:
                        reference.set("ReferenceOutputAssembly", value)

                self.rewrite_xml(project, change)
                self.assert_rejected("ReferenceOutputAssembly 必须显式为 false")
        project.write_bytes(original)
        self.rewrite_xml(
            project,
            lambda tree: ET.SubElement(
                next(item for item in tree.findall("./ItemGroup/ProjectReference")
                     if "MediaTools.BossKeyAgent" in item.attrib["Include"]),
                "ReferenceOutputAssembly",
            ),
        )
        self.assert_rejected("ReferenceOutputAssembly 必须显式为 false")

    def test_old_root_props_import_is_rejected(self):
        self.rewrite_xml(
            self.winui / "Directory.Build.props",
            lambda tree: ET.SubElement(tree.getroot(), "Import", Project="../Directory.Build.props"),
        )
        self.assert_rejected("禁止导入旧根 props")

    def test_elevated_ui_manifest_is_rejected(self):
        manifest = self.project("MediaTools.WinUI").parent / "app.manifest"
        self.rewrite_xml(
            manifest,
            lambda tree: tree.find(
                ".//{urn:schemas-microsoft-com:asm.v3}requestedExecutionLevel"
            ).set("level", "requireAdministrator"),
        )
        self.assert_rejected("MediaTools.WinUI 权限错误")

    def test_ingest_must_be_first_and_all_five_pages_required(self):
        shell = self.project("MediaTools.WinUI").parent / "MainWindow.xaml"
        def swap(tree):
            menu = tree.find(".//" + VERIFY.PRESENTATION + "NavigationView.MenuItems")
            first = menu[0]
            menu.remove(first)
            menu.insert(1, first)
        self.rewrite_xml(shell, swap)
        self.assert_rejected("五项导航错误")

    def test_ingest_missing_navigation_handler_is_rejected(self):
        code = self.project("MediaTools.WinUI").parent / "MainWindow.xaml.cs"
        code.write_text(code.read_text().replace('typeof(IngestPage)', 'typeof(Page)'))
        self.assert_rejected("IngestPage 未接导航")

    def test_page_business_content_is_rejected(self):
        # 老板键已是实页；原占位负控改为破坏当前页标题，不再禁止合法业务按钮。
        page = self.project("MediaTools.WinUI").parent / "Pages/BossKeyPage.xaml"
        self.rewrite_xml(
            page,
            lambda tree: next(node for node in tree.iter(VERIFY.PRESENTATION + "TextBlock")
                              if node.attrib.get("Text") == "老板键").set("Text", "负控标题"),
        )
        self.assert_rejected("BossKeyPage 缺少页名标题")

    def test_bosskey_contract_failure_is_not_ignored(self):
        with patch.object(VERIFY, "inspect_bosskey", side_effect=AssertionError("老板键独立合同负控")):
            self.assert_rejected("老板键独立合同负控")

    def test_malformed_extra_xml_is_rejected(self):
        (self.winui / "extra.props").write_text("<Project>", encoding="utf-8")
        with self.assertRaises(ET.ParseError):
            VERIFY.inspect(BASELINE)

    def test_scope_accepts_only_winui_changes(self):
        with patch.object(
            VERIFY, "git", side_effect=[b"winui/BUILD-ON-WINDOWS.md\0", b"winui/tools/new.py\0"]
        ) as command:
            VERIFY.verify_scope(BASELINE)
        self.assertEqual(command.call_args_list, [
            call("diff", "--name-only", "-z", BASELINE, "--"),
            call("ls-files", "--others", "--exclude-standard", "-z"),
        ])

    def test_scope_rejects_old_tracked_changes(self):
        with patch.object(VERIFY, "git", return_value=b"Directory.Build.props\0"):
            with self.assertRaisesRegex(AssertionError, "有 winui 以外受管文件被改动"):
                VERIFY.verify_scope(BASELINE)

    def test_scope_ignores_only_injected_live_rules(self):
        with patch.object(VERIFY, "git", side_effect=[b"", b".deja/live_rules.jsonl\0winui/tools/new.py\0"]):
            VERIFY.verify_scope(BASELINE)

    def test_scope_handles_chinese_and_newlines_without_weakening_guard(self):
        for prefix in ("winui/", "outside/"):
            with self.subTest(prefix=prefix):
                data = (prefix + "证据/含\n换行.py\0").encode()
                with patch.object(VERIFY, "git", side_effect=[b"", data]):
                    if prefix == "winui/":
                        VERIFY.verify_scope(BASELINE)
                    else:
                        with self.assertRaisesRegex(AssertionError, "winui 以外未跟踪新文件"):
                            VERIFY.verify_scope(BASELINE)

    def test_scope_rejects_untracked_bypass_files(self):
        for relative in ("outside.txt", ".deja/other.jsonl", ".deja/live_rules.jsonl.bak"):
            with self.subTest(path=relative):
                with patch.object(VERIFY, "git", side_effect=[b"", (relative + "\0").encode()]):
                    with self.assertRaisesRegex(AssertionError, "winui 以外未跟踪新文件"):
                        VERIFY.verify_scope(BASELINE)


class XamlFieldGenerationTests(unittest.TestCase):
    def test_page_and_unnamed_button_events_are_wired(self):
        # 纯内存夹具，不写生成文件，也不运行原生 UI；两个入口必须覆盖同样的真实委托。
        tree = ET.ElementTree(ET.fromstring('''
<Page xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
      x:Class="MediaTools.WinUI.Pages.BossKeyPage"
      PreviewKeyDown="OnPreviewKeyDown" Unloaded="OnUnloaded">
  <Grid>
    <TextBlock x:Name="StatusText" />
    <Button Click="OnToggle" />
  </Grid>
</Page>'''))
        for name in ("run_ingest_checks", "run_timeline_checks"):
            with self.subTest(tool=name):
                spec = importlib.util.spec_from_file_location(name, SOURCE_WINUI / "tools" / (name + ".py"))
                if spec is None or spec.loader is None:
                    raise RuntimeError("无法加载局部类型检查工具：" + name)
                runner = importlib.util.module_from_spec(spec)
                spec.loader.exec_module(runner)
                ui, target = Mock(), Mock()
                ui.rglob.return_value = [Path("BossKeyPage.xaml")]
                with patch.object(runner.ET, "parse", return_value=tree):
                    runner.generate_fields(ui, target)
                generated = target.write_text.call_args.args[0]
                self.assertIn("Microsoft.UI.Xaml.Controls.TextBlock StatusText = null!;", generated)
                self.assertIn("Microsoft.UI.Xaml.Controls.Page __wire0 = null!;", generated)
                self.assertIn("__wire0.PreviewKeyDown += OnPreviewKeyDown;", generated)
                self.assertIn("__wire0.Unloaded += OnUnloaded;", generated)
                self.assertIn("Microsoft.UI.Xaml.Controls.Button __wire3 = null!;", generated)
                self.assertIn("__wire3.Click += OnToggle;", generated)


if __name__ == "__main__":
    unittest.main()
