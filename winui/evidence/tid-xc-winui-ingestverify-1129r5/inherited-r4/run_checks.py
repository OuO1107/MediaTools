#!/usr/bin/env python3
"""复用已审局部 Roslyn 运行器，r4 所有新增证据只写本目录。"""
from pathlib import Path
import runpy
import sys

HERE = Path(__file__).resolve().parent
runner = runpy.run_path(str(HERE.parent / "tid-xc-winui-ingestverify-1129r2/run_checks.py"))
main = runner["main"]
main.__globals__["EVIDENCE"] = HERE
main.__globals__["TASK"] = "tid-xc-winui-ingestverify-1129r4"

if __name__ == "__main__":
    sys.exit(main())
