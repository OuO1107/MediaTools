#!/usr/bin/env python3
"""生产 Prepare/TrayIdentity/ChangeTray 原文 + 可编排 OS 边界；保留改前负控。"""
from pathlib import Path
from datetime import datetime
from zoneinfo import ZoneInfo
import argparse,hashlib,json,subprocess,sys,runpy
HERE=Path(__file__).resolve().parent
WINUI=HERE.parents[2]
DOTNET=Path('/home/hatch/workspace/fish/wt-mediatools-winui/winui/.tools/dotnet-10.0.100/dotnet')
method=runpy.run_path(str(HERE/'run_regressions.py'))['method']
def main():
    parser=argparse.ArgumentParser();parser.add_argument('--baseline',action='store_true');args=parser.parse_args()
    work=HERE/(('race-baseline-' if args.baseline else 'race-')+datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f'));work.mkdir()
    file=(HERE/'backups/src/MediaTools.Windows/BossKeyNative.cs') if args.baseline else (WINUI/'src/MediaTools.Windows/BossKeyNative.cs')
    source=file.read_text();methods=method(source,'public string Prepare(BossKeyBinding[] windows, bool hideTray)')
    if not args.baseline:
        methods+='\n'+method(source,'private int TrayIdentity(TraySnapshot saved)')+'\n'+method(source,'private bool ChangeTray(TraySnapshot saved, bool hide, out int error)')
    harness='''#nullable enable
using System; using System.Collections.Generic; using System.Diagnostics; using System.Linq;
using MediaTools.Windows.BossKey;
internal sealed class RaceProbe {
 internal sealed record TrayButton(nint Toolbar,int ExplorerPid,int Command,nint Owner,int OwnerPid,bool Hidden,long ExplorerStartTicks=0,string ExplorerPath="");
 internal sealed record TraySnapshot(TrayButton Button,BossKeyBinding Target,long ExplorerStartTicks);
 private sealed class Audio { public string Mute(BossKeyBinding[] windows)=>""; }
 private readonly Audio _audio=new(); private readonly List<TraySnapshot> _tray=new();
 internal TrayButton Button; internal BossKeyBinding Target; internal int Sent=0,HostError=0,TargetError=0,OwnerPid=0,HostChecks=0;
 internal string ScanWarning=""; internal Action? AfterScan=null,AtSend=null;
 internal bool Missing=false; internal long HostStart; internal int HostPid; internal string HostPath;
 private RaceProbe() {
  using Process process=Process.GetCurrentProcess();long ticks=process.StartTime.ToUniversalTime().Ticks;
  Target=new(){Handle=1,ProcessId=process.Id,ProcessStartTicks=ticks,ProcessPath="target.exe",ClassName="Editor"};
  Button=new(111,process.Id,3,222,process.Id,false,ticks,"explorer.exe");
  OwnerPid=process.Id;HostPid=process.Id;HostStart=ticks;HostPath="explorer.exe";
 }
 private int Identity(BossKeyBinding window) {
  if(window.ClassName=="Editor")return TargetError;
  HostChecks++; if(HostError!=0)return HostError;
  return window.Handle==111&&window.ProcessId==HostPid&&window.ProcessStartTicks==HostStart&&window.ProcessPath==HostPath ? 0:1400;
 }
 private int ProcessIdentity(BossKeyBinding window)=>TargetError;
 internal bool ValidParent=true;
 private bool IsTrayToolbar(nint window)=>ValidParent&&window==111;
 internal int ReadError=0; internal Action? AfterRead=null;
 private bool ReadTrayButton(TraySnapshot saved,out bool hidden,out int error) {
  hidden=Button.Hidden;
  if(ReadError!=0){error=ReadError;return false;}
  bool same=Button.Command==saved.Button.Command&&Button.Owner==saved.Button.Owner&&Button.OwnerPid==saved.Target.ProcessId;
  error=same?0:1400;AfterRead?.Invoke();return same;
 }
 private bool WindowOwner(nint owner,int pid)=>owner==222&&pid==OwnerPid;
 private static uint GetWindowThreadProcessId(nint window,out uint pid){pid=(uint)Environment.ProcessId;return 1;}
 private static bool PostMessage(nint window,uint message,nint w,nint l)=>true;
 private static void EnumWindows(Func<nint,nint,bool> callback,nint value){}
 private static void EnumChildWindows(nint window,Func<nint,nint,bool> callback,nint value){}
 private List<TrayButton> ScanTray(out string warning) {warning=ScanWarning;var result=Missing?new List<TrayButton>():new List<TrayButton>{Button};AfterScan?.Invoke();return result;}
 private void Checkpoint(){}
 private bool Toolbar(nint window,uint message,nint command,nint hide,out nint result){AtSend?.Invoke();Sent++;result=1;return true;}
''' + methods + '''
 private static int _count,_failed;
 private static void Check(bool value,string label){_count++;if(!value)_failed++;Console.WriteLine((value?"PASS ":"FAIL ")+label);}
 internal static int Main(){
  var normal=new RaceProbe();normal.Prepare(new[]{normal.Target},true);Check(normal.Sent==1,"正常隐藏仍发出一次原按钮消息");
  var late=new RaceProbe();late.AfterScan=()=>late.HostError=5;late.Prepare(new[]{late.Target},true);
  Check(late.Sent==0,"隐藏：扫描后宿主身份不可核验不发消息");
#if !BASELINE
  var restore=new RaceProbe();restore.Button=restore.Button with{Hidden=true};
  Check(restore.ChangeTray(new(restore.Button,restore.Target,restore.Button.ExplorerStartTicks),false,out _)&&restore.Sent==1,"正常恢复仍发出一次原按钮消息");
  foreach(bool hide in new[]{true,false}) {
   foreach(string kind in new[]{"host-access","target-access","host-pid","host-start","host-path","owner-pid","command","owner","candidate-pid","candidate-start","candidate-path","candidate-owner-pid","scan-failed","target-after-scan","host-after-scan","reuse-after-scan","parent-chain","parent-after-scan","read-access","command-after-scan","owner-after-scan","identity-after-read"}) {
    var probe=new RaceProbe();probe.Button=probe.Button with{Hidden=!hide};var saved=new TraySnapshot(probe.Button,probe.Target,probe.Button.ExplorerStartTicks);
    switch(kind){
     case "host-access":probe.HostError=5;break;
     case "target-access":probe.TargetError=5;break;
     case "host-pid":probe.HostPid++;break;
     case "host-start":probe.HostStart++;break;
     case "host-path":probe.HostPath="other.exe";break;
     case "owner-pid":probe.OwnerPid++;break;
     case "command":probe.Button=probe.Button with{Command=99};break;
     case "owner":probe.Button=probe.Button with{Owner=999};break;
     case "candidate-pid":probe.Button=probe.Button with{ExplorerPid=999};break;
     case "candidate-start":probe.Button=probe.Button with{ExplorerStartTicks=999};break;
     case "candidate-path":probe.Button=probe.Button with{ExplorerPath="other.exe"};break;
     case "candidate-owner-pid":probe.Button=probe.Button with{OwnerPid=999};break;
     case "scan-failed":probe.Missing=true;probe.ScanWarning="扫描失败";break;
     case "target-after-scan":probe.AfterScan=()=>probe.TargetError=5;break;
     case "host-after-scan":probe.AfterScan=()=>probe.HostError=5;break;
     case "reuse-after-scan":probe.AfterScan=()=>probe.HostStart++;break;
     case "parent-chain":probe.ValidParent=false;break;
     case "parent-after-scan":probe.AfterScan=()=>probe.ValidParent=false;break;
     case "read-access":probe.ReadError=5;break;
     case "command-after-scan":probe.AfterScan=()=>probe.Button=probe.Button with{Command=99};break;
     case "owner-after-scan":probe.AfterScan=()=>probe.Button=probe.Button with{Owner=999};break;
     case "identity-after-read":probe.AfterRead=()=>probe.TargetError=5;break;
    }
    bool result=probe.ChangeTray(saved,hide,out int error);
    Check(!result&&probe.Sent==0&&error!=0,(hide?"隐藏":"恢复")+" 拒绝 "+kind);
    if(kind=="scan-failed")Check(error!=1400,"扫描失败不是原目标消失，不得按消失清账");
   }
  }
  var checkedTwice=new RaceProbe();checkedTwice.Button=checkedTwice.Button with{Hidden=true};
  checkedTwice.ChangeTray(new(checkedTwice.Button,checkedTwice.Target,checkedTwice.Button.ExplorerStartTicks),false,out _);
  Check(checkedTwice.HostChecks>=2,"变更前后两次核验宿主");
  var residual=new RaceProbe();residual.AtSend=()=>residual.HostStart++;residual.Prepare(new[]{residual.Target},true);
  Check(residual.Sent==1,"残余风险演示：最后核验后才复用仍可能送达，未宣称竞态消除");
#endif
  Console.WriteLine($"原文方法竞态断言 {_count}，失败 {_failed}；OS 为可编排替身，不是 Win32 实测。");return _failed==0?0:1;
 }
}
'''
    generated=work/'RaceProbe.cs';generated.write_text(harness);output=work/'Probe.dll'
    refs=sorted((DOTNET.parent/'packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0').glob('*.dll'))
    options=['-nologo','-nostdlib+','-target:exe','-langversion:14','-warnaserror+',f'-out:"{output}"']
    if args.baseline:options.append('-define:BASELINE')
    rsp=work/'compile.rsp';rsp.write_text('\n'.join(options+[f'-reference:"{p}"' for p in refs]+[f'"{p}"' for p in [generated,WINUI/'src/MediaTools.Windows/BossKeyProtocol.cs']])+'\n')
    output.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions':{'tfm':'net10.0','framework':{'name':'Microsoft.NETCore.App','version':'10.0.0'}}}))
    report={'task_id':'tid-xc-winui-bosskeyfix-1129r3','source':str(file),'source_sha256':hashlib.sha256(source.encode()).hexdigest(),'methods':methods,'steps':[]}
    code=0
    for command in [[str(DOTNET),str(DOTNET.parent/'sdk/10.0.100/Roslyn/bincore/csc.dll'),'-noconfig','@'+str(rsp)],[str(DOTNET),str(output)]]:
        result=subprocess.run(command,cwd=WINUI,capture_output=True,text=True,timeout=120);text=result.stdout+result.stderr;print(text,end='');report['steps'].append({'command':command,'returncode':result.returncode,'output':text})
        if result.returncode:code=result.returncode;break
    report['result']='PASS_NON_WINDOWS_ONLY' if code==0 else 'FAIL';(work/'report.json').write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n');print(work/'report.json');return code
if __name__=='__main__':sys.exit(main())
