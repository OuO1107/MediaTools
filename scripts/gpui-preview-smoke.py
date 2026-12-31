from pathlib import Path
import sys,os,datetime,json,subprocess,shutil,hashlib,time,uuid,struct
sys.dont_write_bytecode=True
sys.path.insert(0,'D:/muse/gpui-gate-probe')
import desktop as gate
root=Path(sys.argv[1]).resolve()
exe=root/'app/MediaTools.WinUI.exe'
logs=root/(sys.argv[2] if len(sys.argv)>2 else 'logs');logs.mkdir(exist_ok=True);gate.root=root
cfgroot=root/'isolated';cfg=cfgroot/'Local/MediaTools.WinUI';cfg.mkdir(parents=True)
lib=Path('D:/muse/perf-test-lib');inputs=cfgroot/'输入 素材';inputs.mkdir();out=cfgroot/'out';out.mkdir()
os.environ.update(MEDIATOOLS_TEST_ROOT=str(cfgroot),MEDIA_TOOLS_DISABLE_UPDATES='1',MEDIA_TOOLS_DRAFT_ROOT=str(cfgroot/'drafts'),MEDIATOOLS_SORTER_STATE=str(cfgroot/'sorter-state'),MEDIA_TOOLS_TEST_NO_BOSSKEY='1')
for key in ('MT_BACKEND_DLL','MT_MPV_DLL','MT_TEST_FFMPEG'):os.environ.pop(key,None)
# External tools are resolved from the machine environment (WinGet PATH and
# %LocalAppData%\MediaTools\Dependencies), matching the WinUI convention.
assert 'sorter-state' == Path(str(cfgroot/'sorter-state')).name
def sha(path):
    with Path(path).open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def note(event,**data):
    row=dict(time=datetime.datetime.now().astimezone().isoformat(timespec='seconds'),event=event,**data)
    with (logs/'smoke.jsonl').open('a',encoding='utf8') as f:print(json.dumps(row,ensure_ascii=False,default=str),file=f)
    print(event,str(data)[:190],flush=True)
errors=[]
def check(name,cond):
    note('check',name=name,passed=bool(cond))
    if not cond:errors.append(name)
note('start',command=sys.argv,cwd=root,exe=exe,exe_sha256=sha(exe),isolation=cfgroot,desktop=gate.name,path=os.environ['PATH'])
settings={'Version':1,'ThemeMode':'Light','Startup':{'MinimizeToTrayOnClose':False},'Updates':{'AutoCheckUpdates':False},'FutureUnknown':{'keep':173},'AiAccess':{'Enabled':False}}
seed=json.dumps(settings).encode();config=cfg/'settings.json';config.write_bytes(seed)
# 保留已有 WinUI 窗口与托盘，使用独立桌面、配置目录和无托盘入口。
app=gate.Probe(str(exe),'preview',['--no-tray'])
try:
    check('GPUI window',app.hwnd and not app.done())
    if app.hwnd and not app.done():
        time.sleep(5);app.state('ready');app.shot('preview')
finally:
    if app.hwnd and not app.done():gate.u.PostMessageW(app.hwnd,0x10,0,0)
    rc=app.finish(8)
for name in ('controller.jsonl','app.log','preview.png'):
    if (app.folder/name).exists():shutil.copy2(app.folder/name,logs/name)
records=[json.loads(x) for x in (logs/'controller.jsonl').read_text().splitlines()]
check('GPUI clean close and nonblank capture',rc==0 and not any(r['event']=='timeout' for r in records) and any(r['event']=='PrintWindow' and r['ok'] and r['rows']>0 and max(b-a for a,b in r['ranges'])>24 for r in records))
backups=list((cfg/'backups').glob('settings.before-gpui-*.json'))
check('backup preserved',len(backups)==1 and backups[0].read_bytes()==seed)
def run(command,stdin=b'',prefix='process',expected=0):
    result=subprocess.run(command,input=stdin,capture_output=True,creationflags=subprocess.CREATE_NO_WINDOW,timeout=95,cwd=root)
    note('process',args=command,code=result.returncode,stdout_bytes=len(result.stdout),stderr_bytes=len(result.stderr))
    (logs/(prefix+'.stdout')).write_bytes(result.stdout);(logs/(prefix+'.stderr')).write_bytes(result.stderr)
    check(prefix+' exit',result.returncode==expected)
    return result.stdout
for name,exe_name in [('helper','MediaTools.EncryptedMusicHelper.exe'),('worker','decrypt-worker/MediaTools.DecryptWorker.exe')]:
    raw=run([str(exe.parent/exe_name)],prefix=name,expected=2)
    if name=='helper':check('helper usage JSON',bool(raw) and isinstance(json.loads(raw),dict))
def rust_process_only(rel,name):
    folder=exe.parent/rel
    return folder.is_dir() and sorted(p.name for p in folder.iterdir())==[name] and (folder/name).stat().st_size>0
check('agent files',rust_process_only('bosskey','MediaTools.BossKeyAgent.exe') and rust_process_only('decrypt-worker','MediaTools.DecryptWorker.exe') and not (exe.parent/'bosskey/MediaTools.BossKeyAgent.dll').exists() and not (exe.parent/'bosskey/MediaTools.BossKeyAgent.runtimeconfig.json').exists())
for name in ('ffmpeg','ffprobe'):
    located=shutil.which(name)
    assert located and not Path(located).is_relative_to(exe.parent), (name,located)
    raw=run([located,'-version'],prefix=name)
    check(name+' version',bool(raw) and (name+' version 8.').encode() in raw)
def call(i,name,**kw):return dict(jsonrpc='2.0',id=i,method='tools/call',params=dict(name=name,arguments=kw))
def mcp(tag,reqs,extra=()):
    packet=''.join(json.dumps(r,ensure_ascii=False,default=str)+'\n' for r in reqs).encode('utf8')
    (logs/(tag+'.stdin.jsonl')).write_bytes(packet)
    raw=run([str(exe),'--mcp',*extra],stdin=packet,prefix=tag)
    answers=[json.loads(x) for x in raw.splitlines()]
    check(tag+' RPC order and notification silence',[r['id'] for r in answers]==[r['id'] for r in reqs if 'id' in r] and all(r['jsonrpc']=='2.0' for r in answers))
    check(tag+' presence cleared',not (cfg/'mcp-state.json').exists())
    d={}
    for r in answers:
        res=r.get('result',{});r_id=r['id'];d[r_id]=res.get('structuredContent',res)
        if 'structuredContent' in res:note('response',id=r_id,ok=d[r_id].get('ok'),tool=d[r_id].get('tool'),errorCode=d[r_id].get('errorCode'),msg=d[r_id].get('message','')[:130])
    return d
locked=mcp('disabled',[call(1,'get_ingest_status')]);check('AI disabled',locked[1].get('errorCode')=='AI_ACCESS_DISABLED')
a=inputs/'样片 A.jpg';b=inputs/'样片 B.jpg';shutil.copyfile(lib/'SorterInput/images/design/renders/img_1080p_0002_0102.jpg',a);shutil.copyfile(a,b)
sort_dir=cfgroot/'SorterInput';sort_dir.mkdir();original=sort_dir/'测试.jpg';shutil.copyfile(a,original);src_hash=sha(original)
wav=inputs/'wave.wav';shutil.copyfile(lib/'_perf/rust-svc-20261230/input/wave-test.wav',wav)
cube=inputs/'warm.cube';shutil.copyfile(lib/'_perf/warm-grade.cube',cube)
project=cfgroot/'drafts/normal';project.mkdir(parents=True);draft=project/'draft_content.json';media=project/'素材';media.mkdir()
drafts=lib/'_perf/rust-svc-20261230/resolve-ab/root';doc=json.loads((drafts/'Drafts/good/normal/draft_content.json').read_bytes())
for key in ('videos','audios'):
    for clip in doc['materials'][key]:
        name=Path(clip['path']).name;target=media/name
        if not target.exists():shutil.copyfile(drafts/'Media'/name,target)
        clip['path']=str(target)
draft.write_text(json.dumps(doc,ensure_ascii=False),encoding='utf8')
uid=uuid.uuid4().hex;logo=uuid.uuid4().hex+'.png';wm=cfgroot/'Local/MediaTools/Watermarks'/uid;wm.mkdir(parents=True)
shutil.copyfile(lib/'_perf/rust-ctrl-20261230/image/baseline/fixtures/stamp.png',wm/logo)
w,h=struct.unpack('>II',(wm/logo).read_bytes()[16:24]);slot=dict(CachedFileName=logo,OriginalFileName='stamp.png',Width=w,Height=h)
settings['AiAccess']['Enabled']=True;settings['Watermark']=dict(ActivePresetId=uid,Presets=[dict(Id=uid,Name='测试',OverlayMode=1,Opacity=1.0,LandscapeSlot=slot,PortraitSlot=slot)])
config.write_text(json.dumps(settings),encoding='utf8')
reqs=[dict(jsonrpc='2.0',id=1,method='initialize',params=dict(protocolVersion='2025-06-18',clientInfo=dict(name='PreviewSmoke',version='1'))),dict(jsonrpc='2.0',method='notifications/initialized'),dict(jsonrpc='2.0',id=2,method='ping'),dict(jsonrpc='2.0',id=3,method='tools/list'),call(4,'get_ingest_status'),call(5,'convert_format',inputs=[wav],target='flac',outputDirectory=out/'audio'),call(6,'create_photo_layout',inputs=[a,b],mode='horizontal',format='jpg',outputWidth=1080,outputDirectory=out/'layout',useSavedWatermark=False),call(7,'split_lut',action='inspect',inputPath=cube),call(8,'split_lut',action='export',inputPath=cube,mode='original',outputPath=out/'copied.cube',targetSize=17),call(9,'apply_watermark',inputs=[a],outputFormat='png',outputDirectory=out/'watermark'),call(10,'convert_timeline',action='list_drafts',inputPath=project.parent),call(11,'convert_timeline',action='convert',inputPath=draft,outputDirectory=cfgroot/'TimelineOutput',outputTypes='audio_df'),call(12,'parse_media',url='无效地址'),call(13,'sort_media',directory=sort_dir,mode='extension')]
d=mcp('enabled',reqs,['--config-dir',str(cfg)])
check('initialize',d[1].get('serverInfo',{}).get('version')=='1.0.140-gpui-preview');check('ping',d[2]=={});check('list',len(d[3].get('tools',[]))==9)
for i in (4,5,6,7,8,9,10,11,13):check('tool #'+str(i),d[i].get('ok')==True)
check('external tools ready',d[4].get('toolsReady') and d[4].get('missingTools')==[])
check('FLAC header',any(p.read_bytes()[:4]==b'fLaC' for p in (out/'audio').rglob('*.flac')))
check('layout output',any(p.read_bytes()[:2]==b'\xff\xd8' for p in (out/'layout').rglob('*.jpg')))
check('LUT data',d[7].get('sourceSize')==33 and d[8].get('outputSize')==17 and (out/'copied.cube').exists() and any(v['passed'] and v.get('maxChannelError') is not None for v in d[8].get('verifications',[])))
check('watermark PNG',any(p.read_bytes()[1:4]==b'PNG' for p in (out/'watermark').rglob('*.png')))
check('timeline result',d[10].get('projectCount')==1 and Path(d[11].get('finalXml','')).is_file())
check('draft timestamp',d[10]['projects'][0]['modified']==datetime.datetime.fromtimestamp(draft.stat().st_mtime,datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'))
check('destination bytes',d[4].get('destination',{}).get('totalBytes',0)>0 and d[4]['destination']['availableBytes']>0)
check('offline parser refusal',d[12].get('errorCode')=='INVALID_URL')
check('dry run keeps bytes',d[13].get('dryRun') and d[13].get('totalFiles')==1 and original.is_file() and sha(original)==src_hash)
if 'dry run keeps bytes' not in errors:
    real=mcp('sort',[call(14,'sort_media',directory=sort_dir,mode='extension',dryRun=False)])[14]
    check('sort manifest',real.get('ok') and real.get('copied')==1 and not original.exists() and Path(real.get('manifestPath','')).is_file())
    undo=mcp('undo',[call(15,'undo_sort')])[15]
    check('undo via shared settings',undo.get('ok') and original.exists() and sha(original)==src_hash)
    note('sort_digest',before=src_hash,after=sha(original) if original.exists() else None)
check('unknown preserved',json.loads(config.read_bytes()).get('FutureUnknown')==settings['FutureUnknown'])
for file in list(out.rglob('*'))+list((cfgroot/'TimelineOutput').rglob('*')):
    if file.is_file():note('output',path=file.relative_to(root),size=file.stat().st_size,sha256=sha(file))
note('complete',errors=errors,exit_code=int(bool(errors)))
sys.exit(int(bool(errors)))
