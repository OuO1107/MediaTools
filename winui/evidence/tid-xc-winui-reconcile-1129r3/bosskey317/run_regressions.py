#!/usr/bin/env python3
"""把生产 RecoverEffects 原文编译到依赖替身中：只替换 OS 边界，不重写被测方法。"""
from pathlib import Path
from datetime import datetime
from zoneinfo import ZoneInfo
import argparse,hashlib,json,subprocess,sys
HERE=Path(__file__).resolve().parent
WINUI=HERE.parents[2]
DOTNET=Path('/home/hatch/workspace/fish/wt-mediatools-winui/winui/.tools/dotnet-10.0.100/dotnet')
def method(text, signature):
    start=text.index(signature); opening=text.index('{',start); depth=1; end=opening+1
    while depth:
        depth+=(text[end]=='{')-(text[end]=='}'); end+=1
    return text[start:end]
def main():
    parser=argparse.ArgumentParser();parser.add_argument('--baseline',action='store_true');args=parser.parse_args()
    work=HERE/(('regression-baseline-' if args.baseline else 'regression-')+datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')); work.mkdir()
    source=((HERE/'backups/src/MediaTools.Windows/BossKeyNative.cs') if args.baseline else (WINUI/'src/MediaTools.Windows/BossKeyNative.cs')).read_text()
    production=method(source,'public bool RecoverEffects(out string warning)')
    harness='''#nullable enable
using System; using System.Collections.Generic; using System.Diagnostics; using System.Linq;
using MediaTools.Windows.BossKey;
internal sealed class Probe {
 internal int Error, Sent; internal readonly List<TraySnapshot> _tray=new();
 internal sealed record TrayButton(nint Toolbar,int ExplorerPid,int Command,nint Owner,int OwnerPid,bool Hidden,long ExplorerStartTicks=0,string ExplorerPath="");
 internal sealed record TraySnapshot(TrayButton Button,BossKeyBinding Target,long ExplorerStartTicks);
 private sealed class Audio { public bool Restore(out string warning) { warning="";return true; } }
 private readonly Audio _audio=new();
 private List<TrayButton> ScanTray(out string warning) {warning="";return _tray.Select(s=>s.Button).ToList();}
 private bool IsWindow(nint window)=>true;
 private int ProcessIdentity(BossKeyBinding target)=>Error;
 private int TrayIdentity(TraySnapshot saved)=>Error;
 private bool ChangeTray(TraySnapshot saved,bool hide,out int error) {error=Error;if(error!=0)return false;Sent++;return true;}
 private bool Toolbar(nint window,uint message,nint command,nint hide,out nint result) {Sent++;result=1;return true;}
 private void Checkpoint() {}
''' + production + '''
 internal static int Main() {
 int failures=0;
 foreach(int error in new[]{5,87,1460,0,1400}) {
  using Process process=Process.GetCurrentProcess();
  var probe=new Probe{Error=error};
  probe._tray.Add(new(new(1,process.Id,3,4,process.Id,true,process.StartTime.ToUniversalTime().Ticks,"explorer.exe"),new(){ProcessId=process.Id},process.StartTime.ToUniversalTime().Ticks));
  bool ok=probe.RecoverEffects(out string warning);
  bool pass=error==0 ? ok&&probe.Sent==1&&probe._tray.Count==0 : error==1400 ? ok&&probe.Sent==0&&probe._tray.Count==0 : !ok&&probe.Sent==0&&probe._tray.Count==1&&warning.Length!=0;
  Console.WriteLine($"{(pass?"PASS":"FAIL")} identity={error}: sent={probe.Sent}, pending={probe._tray.Count}, ok={ok}");
  if(!pass)failures++;
 }
 return failures==0?0:1;
 }
}
'''
    generated=work/'NativeRecoveryProbe.cs'; generated.write_text(harness)
    output=work/'Probe.dll'
    refs=sorted((DOTNET.parent/'packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0').glob('*.dll'))
    files=[generated,WINUI/'src/MediaTools.Windows/BossKeyProtocol.cs']
    rsp=work/'compile.rsp';rsp.write_text('\n'.join(['-nologo','-nostdlib+','-target:exe','-langversion:14','-warnaserror+',f'-out:"{output}"']+[f'-reference:"{p}"' for p in refs]+[f'"{p}"' for p in files])+'\n')
    report={'task_id':'tid-xc-winui-bosskeyfix-1129r3','source_sha256':hashlib.sha256(source.encode()).hexdigest(),'production_method':production,'steps':[],'not_run':'不调用 Win32；被测方法为生产原文，依赖为替身。'}
    commands=[[str(DOTNET),str(DOTNET.parent/'sdk/10.0.100/Roslyn/bincore/csc.dll'),'-noconfig','@'+str(rsp)],[str(DOTNET),str(output)]]
    output.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions':{'tfm':'net10.0','framework':{'name':'Microsoft.NETCore.App','version':'10.0.0'}}}))
    rc=0
    for command in commands:
        result=subprocess.run(command,cwd=WINUI,text=True,capture_output=True,timeout=120)
        report['steps'].append({'command':command,'returncode':result.returncode,'output':result.stdout+result.stderr});print(result.stdout+result.stderr,end='')
        if result.returncode:rc=result.returncode;break
    report['result']='PASS_NON_WINDOWS_ONLY' if rc==0 else 'FAIL'
    (work/'report.json').write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n');print(work/'report.json')
    return rc
if __name__=='__main__':sys.exit(main())
