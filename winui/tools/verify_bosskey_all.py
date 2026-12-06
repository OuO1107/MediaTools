#!/usr/bin/env python3
"""段5有界总入口：新合同/生产纯逻辑/csc/负控/前段现行回归；禁止Windows伪通过。"""
from datetime import datetime
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI=Path(__file__).resolve().parents[1]
ROOT=WINUI.parent
TASK='tid-xc-winui-s5-1127'


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main() -> int:
    now=datetime.now(ZoneInfo('Asia/Shanghai'))
    folder=WINUI/'evidence'/TASK/('checks-'+now.strftime('%Y%m%d-%H%M%S-%f'))
    folder.mkdir(parents=True)
    commands=[('bosskey-static',[sys.executable,'-I','-B','tools/verify_bosskey.py'])]
    for mode in ('logic','platform-types','ui-types'):
        commands.append(('bosskey-'+mode,[sys.executable,'-I','-B','tools/run_bosskey_checks.py','--mode',mode,'--report',str(folder/(mode+'.json'))]))
    commands.extend([
        ('s0-s1-s2-s3-s4-regression',[sys.executable,'-I','-B','tools/verify_timeline_all.py']),
        ('bosskey-negative-tests',[sys.executable,'-I','-B','-m','unittest','discover','-s','tools','-p','test_verify_bosskey.py','-v']),
        ('bosskey-python-types',['pyright',*[str('tools/'+p) for p in ('bosskey_contract.py','verify_bosskey.py','run_bosskey_checks.py','test_verify_bosskey.py','verify_bosskey_all.py')]])
    ])
    rows=[]
    for label,command in commands:
        try:
            run=subprocess.run(command,cwd=WINUI,text=True,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=540)
            code,text=run.returncode,run.stdout
        except (OSError,subprocess.TimeoutExpired) as error:
            code,text=-1,str(error)
        output=folder/(label+'.txt'); output.write_text(text)
        rows.append({'label':label,'command':command,'returncode':code,'output':str(output.relative_to(WINUI)),'sha256':digest(output)})
        print(f'{label}: {"PASS" if code==0 else "FAIL"} (rc={code})',flush=True)
    report={'task_id':TASK,'continued_by':'tid-xc-winui-s5r4-1127','at':now.isoformat(timespec='seconds'),'steps':rows,
            'result':'PASS_NON_WINDOWS_ONLY' if all(row['returncode']==0 for row in rows) else 'FAIL',
            'not_run':['Windows完整构建/XAML加载/分发','UAC与真实命名管道权限','全局热键/窗口隐藏恢复/看护拉起','普通权限拖放与双主题/DPI/窗口截图']}
    integrity={'sources_match_csc':True,'references_match_csc':True,'reports':{}}
    for mode in ('logic','platform-types','ui-types'):
        target=folder/(mode+'.json')
        if not target.is_file():
            integrity['sources_match_csc']=False; continue
        source=json.loads(target.read_text())
        integrity['reports'][mode]={'path':str(target.relative_to(WINUI)),'sha256':digest(target)}
        if source.get('result')!='PASS_NON_WINDOWS_ONLY':
            integrity['sources_match_csc']=False
        for relative,sha in source.get('sources',{}).items():
            if digest(ROOT/relative)!=sha:
                integrity['sources_match_csc']=False
        for relative,sha in source.get('references',{}).items():
            if digest(ROOT/relative)!=sha:
                integrity['references_match_csc']=False
    report['integrity']=integrity
    if not integrity['sources_match_csc'] or not integrity['references_match_csc']:
        report['result']='FAIL_STALE_CSHARP_EVIDENCE'
    archived={}
    for task in ('tid-xc-winui-s1-1127','tid-xc-winui-s2-1127','tid-xc-winui-s3-1127','tid-xc-winui-s4-1127'):
        source=WINUI/'evidence'/task
        for path in sorted(source.rglob('*')):
            if not path.is_file() or path.suffix not in {'.json','.txt'} or path.stat().st_mtime<now.timestamp():
                continue
            relative=Path(task)/path.relative_to(source)
            target=folder/'prior-stages'/relative
            target.parent.mkdir(parents=True,exist_ok=True); shutil.copy2(path,target)
            archived[str(relative)]=digest(target)
    report['prior_stage_evidence']=archived
    if not archived:
        report['result']='FAIL_NO_CURRENT_REGRESSION_EVIDENCE'
    target=folder/'summary.json'; target.write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n')
    print('证据：'+str(target.relative_to(WINUI)))
    return 0 if report['result']=='PASS_NON_WINDOWS_ONLY' else 1

if __name__=='__main__':
    sys.exit(main())
