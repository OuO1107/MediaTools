"""复用阶段1回归，新增阶段2服务自测与页面资源门禁；旧断言保持原样。"""
from datetime import datetime
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
import verify_studio_shell as shared

ROOT = shared.ROOT
OUT = ROOT / '.git/studio-phase2'
BASELINE = 'f4944e4f6af22943b8ca414d0f7ef2d5df4d1128'


def scope_check():
    """补充跨提交范围审计；阶段1的 HEAD 工作区守卫原样保留。"""
    protected = ('src', 'baseline', 'winui/tests', 'winui/tools', 'winui/src/MediaTools.Services',
                 'winui/src/MediaTools.Shared', 'winui/src/MediaTools.Windows',
                 'tools/verify-theme-keys.ps1', 'tools/verify-resource-refs.ps1')
    changes = subprocess.check_output(['git', 'diff', '--name-status', BASELINE, '--', *protected],
                                      cwd=ROOT, text=True).splitlines()
    service_project = 'winui/src/MediaTools.Services/MediaTools.Services.csproj'
    permitted_new = {'winui/tests/UpdateServiceSelfTest.cs'} | {
        'winui/src/MediaTools.Services/Updates/' + name for name in ('SemVersion.cs', 'UpdateModels.cs',
        'DpapiTokenStore.cs', 'GitHubReleaseSource.cs', 'UpdateService.cs', 'UpdateInstaller.cs', 'Install-Update.ps1')}
    for row in changes:
        status, path = row.split('\t')
        assert status == 'M' and path == service_project or status == 'A' and path in permitted_new, '越界改动：' + row
    original = ET.fromstring(subprocess.check_output(['git', 'show', BASELINE + ':' + service_project], cwd=ROOT))
    current = ET.parse(ROOT / service_project).getroot()
    def items(tree, expression):
        return sorted((node.tag, tuple(sorted(node.attrib.items())), (node.text or '').strip())
                      for node in tree.findall(expression))
    assert items(original, './ItemGroup/ProjectReference') == items(current, './ItemGroup/ProjectReference'), '服务工程原引用被改写'
    old_compile = {node.attrib['Include'] for node in original.findall('./ItemGroup/Compile')}
    new_compile = {node.attrib['Include'] for node in current.findall('./ItemGroup/Compile')}
    expected = {'Updates\\' + Path(path).name for path in permitted_new if path.endswith('.cs') and '/Updates/' in path}
    assert old_compile <= new_compile and new_compile - old_compile == expected, '服务显式闭包被修改'
    assert items(original, './PropertyGroup/*') == items(current, './PropertyGroup/*'), '服务构建属性被改写'
    return {'result': 'PASS', 'baseline': BASELINE, 'old_algorithms_changed': 0,
            'old_assertions_changed': 0, 'protected_changes': changes}


def page_check():
    token_tree = ET.parse(shared.APP / 'Themes/StudioTokens.xaml').getroot()
    keys = {node.attrib[shared.X + 'Key'] for node in token_tree.iter() if shared.X + 'Key' in node.attrib}
    refs = set()
    for name in ('HomePage', 'SettingsPage'):
        path = shared.APP / 'Pages' / (name + '.xaml')
        text = path.read_text(encoding='utf-8')
        ET.fromstring(text)
        refs.update(re.findall(r'\{(?:StaticResource|ThemeResource)\s+(Studio[^}\s]+)', text))
        assert not re.search(r'#[0-9a-fA-F]{6,8}', text), '页面出现硬编码色'
    assert refs <= keys, '页面悬空资源：' + repr(refs - keys)
    return {'result': 'PASS', 'pages': 2, 'hardcoded_colors': 0, 'dangling_refs': 0, 'studio_refs': len(refs)}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--update-only', action='store_true')
    args = parser.parse_args()
    shared.EVIDENCE = OUT
    OUT.mkdir(parents=True, exist_ok=True)
    pages = page_check()
    scope = scope_check()
    print(json.dumps(pages, ensure_ascii=False), flush=True)
    print(json.dumps(scope, ensure_ascii=False), flush=True)
    results = []
    if not args.update_only:
        for name in ('verify-theme-keys', 'verify-resource-refs'):
            results.append(shared.run(name, [shutil.which('pwsh'), '-NoProfile', '-File', 'tools/' + name + '.ps1']))
        results.append(shared.run('sorter-undo', [sys.executable, '-X', 'utf8', '-B', 'tools/verify_sorter_undo.py', '--evidence-root', OUT / ('undo-' + datetime.now().strftime('%Y%m%d-%H%M%S')), '--case', 'all']))
        results.append(shared.sorter_c2())
    names = ('UpdateServiceSelfTest',) if args.update_only else ('BossKeyAutoControllerSelfTest', 'SorterPageSupportSelfTest', 'TimelinePageSupportSelfTest', 'StudioShellSelfTest', 'UpdateServiceSelfTest')
    results += shared.csharp_checks(names)
    (OUT / ('results-update.json' if args.update_only else 'results-regressions.json')).write_text(json.dumps({'at': shared.stamp(), 'pages': pages, 'scope': scope, 'commands': results}, ensure_ascii=False, indent=2), encoding='utf-8')
    return int(any(row['exit_code'] for row in results))


if __name__ == '__main__':
    sys.exit(main())
