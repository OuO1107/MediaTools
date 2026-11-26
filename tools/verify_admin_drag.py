#!/usr/bin/env python3
"""管理员拖放源码接线检查；不执行 C#、OLE、UIPI 或 Windows GUI。"""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re

from verify_recognition_static import csharp_block_end, csharp_method


ROOT = Path(__file__).resolve().parents[1]
EVIDENCE = ROOT / "docs/evidence-xc-mediatools-drag-1127"
WINDOW = Path("src/MediaTools.App/MainWindow.cs")
BEFORE = ROOT / WINDOW.parent / "backups/tid-xc-mediatools-drag-1127/MainWindow.cs.bak"


def check_source(path: Path) -> dict:
    source = path.read_text(encoding="utf-8-sig")
    before = BEFORE.read_text(encoding="utf-8-sig")
    init_raw, init = csharp_method(source, "OnSourceInitialized")
    checks = []

    def check(ok: bool, label: str) -> None:
        checks.append({"passed": bool(ok), "check": label})

    def block(pattern: str, text: str) -> str:
        found = re.search(pattern + r"\s*\{", text)
        if not found:
            return ""
        start = found.end() - 1
        return text[start + 1:csharp_block_end(text, start)]

    filtered = block(r"if\s*\(filterReady\)", init)
    elevated = block(
        r"if\s*\(new WindowsPrincipal\(identity\)\.IsInRole\(WindowsBuiltInRole\.Administrator\)\)",
        filtered,
    )
    check("using System.Security.Principal;" in source,
          "导入真实 Windows 令牌/角色 API，未以启动方式或 manifest 猜测权限")
    check("using (WindowsIdentity identity = WindowsIdentity.GetCurrent())" in filtered,
          "身份读取在筛选成功后执行，身份句柄由 using 释放")
    check("NativeMethods.RevokeDragDrop(_windowHandle)" in elevated,
          "管理员分支撤销当前 HWND 的 OLE 接收注册（旧实现缺失点）")
    check(init.count("NativeMethods.RevokeDragDrop(") == elevated.count("NativeMethods.RevokeDragDrop(") == 1,
          "仅管理员分支调用一次撤销，普通权限不撤销 OLE")
    check("RevokeDragDrop" in filtered and "DragAcceptFiles" in filtered
          and filtered.index("RevokeDragDrop") < filtered.index("DragAcceptFiles"),
          "先撤销 OLE 再登记 Shell HDROP，均在 filterReady 守卫内")
    check("result < 0 && result != NativeMethods.DRAGDROP_E_NOTREGISTERED" in elevated
          and "Marshal.ThrowExceptionForHR(result)" in elevated,
          "识别 HRESULT 失败，容许已无 OLE 注册的幂等情况")
    check("DRAGDROP_E_NOTREGISTERED = unchecked((int)0x80040100)" in source,
          "未登记 HRESULT 使用 Windows 定义的 0x80040100")
    check(bool(re.search(r'\[DllImport\("ole32.dll", ExactSpelling = true, PreserveSig = true\)\]\s*'
                         r'internal static extern int RevokeDragDrop\(IntPtr hwnd\);', source)),
          "COM 互操作保留 HRESULT 为 int，不误声明为 BOOL/void")
    check("NativeMethods.DragAcceptFiles(_windowHandle, true);" in filtered
          and "_shellDropRegistered = true;" in filtered
          and filtered.index("DragAcceptFiles") < filtered.index("_shellDropRegistered = true"),
          "Shell 接收登记成功路径才设置清理标志")
    check("catch (Exception ex)" in filtered and 'AppLog.Warn("MainWindow"' in init_raw,
          "权限查询/撤销异常可见，未让拖放初始化异常终止窗口启动")
    check(init.rstrip().endswith("_context.BossKey.RegisterHotkey(_windowHandle);"),
          "老板键注册保持在拖放异常边界之外，无条件继续")
    check("return;" not in filtered,
          "拖放切换失败不会提前 return 绕过老板键注册")
    for method in ("WndProc", "OnWindowClosed", "HandleShellDrop", "CanAcceptFileDrop",
                   "OnFileDragOver", "OnFileDrop"):
        check(csharp_method(source, method)[0] == csharp_method(before, method)[0],
              f"{method} 与改前逐字一致，接收/释放/页面路由/老板键分支保持")

    hashes = json.loads((EVIDENCE / "entry-hashes.json").read_text())
    changed = [name for name, expected in hashes.items() if Path(name) != WINDOW
               and hashlib.sha256((ROOT / name).read_bytes()).hexdigest() != expected]
    check(not changed, "除主窗口外既有产品与验证文件哈希不变：" + ("、".join(changed) or "无额外改动"))
    check("SourceInitialized += OnSourceInitialized;" in source,
          "在 WPF 已创建并注册 HWND 的 SourceInitialized 时点切换，无延时竞态")
    return {"source": str(path), "passed": sum(x["passed"] for x in checks),
            "total": len(checks), "checks": checks,
            "boundary": "静态源码接线与不回退检查；未执行 C#，不证明真机拖放成功。"}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, default=ROOT / WINDOW)
    args = parser.parse_args()
    result = check_source(args.source)
    print(json.dumps(result, ensure_ascii=False, indent=2))
    return 0 if result["passed"] == result["total"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
