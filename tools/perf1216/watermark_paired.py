import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import statistics
import subprocess
import tarfile
from datetime import datetime
from PIL import Image

REPO = Path(__file__).resolve().parents[2]
OUT = REPO / 'evidence/mediatools-perf-1216/watermark-real-paired-ae9'
TEMPLATE = REPO / 'evidence/mediatools-perf-1216/watermark-real-samples-ae9bd48/tools/perf1216/watermark'
FIXTURE = Path('D:/muse/watermark-real-root-ae9bd48-1/fixture')

def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest().upper()

def run(command, cwd, env, log):
    with log.open('wb') as output:
        result = subprocess.run(list(map(str, command)), cwd=cwd, env=env, stdout=output,
            stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW, timeout=180)
    if result.returncode:
        raise RuntimeError(log.read_text(encoding='utf-8-sig', errors='replace')[-2400:])

def main():
    OUT.mkdir(parents=True, exist_ok=False)
    samples = []
    for source in sorted((FIXTURE/'photos').glob('*.jpg')):
        with Image.open(source) as image:
            samples.append(dict(name=source.name, sha256=digest(source), width=image.width,
                height=image.height, orientation=image.getexif().get(274,1)))
    assert len(samples)==25 and len({entry['sha256'] for entry in samples})==25
    (OUT/'source-manifest.json').write_text(json.dumps(samples,indent=2),encoding='utf-8')
    versions={}
    for side,revision in [('before','8ce381a'),('after','ae9bd48')]:
        commit=subprocess.check_output(['git','rev-parse',revision+'^{commit}'],cwd=REPO,text=True).strip()
        source=OUT/(side+'-src')
        source.mkdir()
        archive=subprocess.check_output(['git','archive','--format=tar',commit,'winui'],cwd=REPO)
        with tarfile.open(fileobj=io.BytesIO(archive)) as bundle:
            bundle.extractall(source,filter='data')
        runner=OUT/(side+'-runner')
        runner.mkdir()
        for name in ['Program.cs','WatermarkPerf.csproj']:
            shutil.copyfile(TEMPLATE/name,runner/name)
        test=OUT/(side+'-test')
        test.mkdir()
        shutil.copytree(FIXTURE,test/'fixture')
        reports=test/'reports'
        reports.mkdir()
        env=dict(os.environ,MEDIATOOLS_TEST_ROOT=str(test),MEDIATOOLS_PERF_REVISION=commit,
                 MEDIA_TOOLS_TEST_NO_BOSSKEY='1',MEDIA_TOOLS_DISABLE_UPDATES='1')
        build=['dotnet','build',runner/'WatermarkPerf.csproj','-c','Release','-p:Platform=x64',
               '-p:PerfSourceRoot='+str(source),'-m:1','--nologo','-v','minimal']
        if side=='before': build.append('-p:PerfBefore=true')
        run(build,REPO,env,OUT/(side+'-build.log'))
        executable=next((runner/'bin').rglob('WatermarkPerf.dll'))
        run(['dotnet',executable,test/'fixture',reports/'raw.json',str(1 if side=='before' else 2)],
             REPO,env,OUT/(side+'-run.log'))
        data=json.loads((reports/'raw.json').read_text(encoding='utf-8-sig'))
        assert data['revision']==commit
        assert {entry['name']:entry['sha256'] for entry in data['environment']['input_manifest']}=={entry['name']:entry['sha256'] for entry in samples}
        for entry in samples:
            assert digest(test/'fixture/photos'/entry['name'])==entry['sha256']
        source_files={str(path.relative_to(source)):digest(path) for path in (source/'winui/src').rglob('*.cs') if not {'bin','obj'}.intersection(path.parts)}
        versions[side]=dict(commit=commit,raw=str((reports/'raw.json').relative_to(OUT)),
            runner_sha256=digest(runner/'Program.cs'),source_files=source_files,data=data)
        (OUT/(side+'-partial.json')).write_text(json.dumps(versions[side],indent=2),encoding='utf-8')
        print(side,commit,'OK',flush=True)
    parsed={side:{item['scenario']:item for item in info['data']['measurements']} for side,info in versions.items()}
    exports={side:[item for item in info['data']['measurements'] if item['scenario']=='G70_export_100_jpeg'] for side,info in versions.items()}
    comparisons=[]
    reference={item['source_name']:item for item in exports['before'][0]['output_manifest']}
    for side in ['before','after']:
        for trial in exports[side]:
            actual={item['source_name']:item for item in trial['output_manifest']}
            assert set(actual)==set(reference)
            for name,entry in actual.items():
                comparison=dict(side=side,repetition=trial['repetition'],source_name=name,
                    source_sha256=entry['source_sha256'],baseline_output_sha256=reference[name]['output_sha256'],
                    output_sha256=entry['output_sha256'],matches=entry['output_sha256']==reference[name]['output_sha256'])
                comparisons.append(comparison)
    assert all(item['matches'] for item in comparisons)
    (OUT/'per-source-output-comparison.json').write_text(json.dumps(comparisons,indent=2),encoding='utf-8')
    rows=[]
    def add(index,scenario,field,unit,scope,divide=1):
        rows.append(dict(id=index,before=parsed['before'][scenario][field]/divide,
            after=parsed['after'][scenario][field]/divide,unit=unit,scope=scope,kind='实测'))
    add(42,'G42_43_thumb_system_cache_first_vs_cached','render_p50_ms','ms','25不同Windows照片 WinRT72px首取中位')
    add(43,'G42_43_thumb_system_cache_first_vs_cached','thumbnail_cached_p50_ms','ms','25不同Windows照片 OnlyIfCached中位')
    # 原运行器每个并发度各读一次，按串行条目报告队列与每张方向读头。
    for side in parsed:
        parsed[side]['queue_serial']=next(item for item in versions[side]['data']['measurements'] if item['scenario']=='G63_64_69_queue_expand_probe_100' and item['parallelism']==1)
    add(63,'queue_serial','elapsed_ms','ms','25照片路径展开和WIC读头；服务层非UI')
    add(64,'G64_full_resolution_preview_first_frame','elapsed_ms','ms','单张软件位图解码；非UI首帧')
    add(67,'G67_preset_save_cache_copy','elapsed_ms','ms','双PNG缓存复制三轮中位')
    add(68,'G68_preset_switch_10000','elapsed_ms','ms/op','100预设ID切换并全量深拷贝10000次均值',10000)
    add(69,'queue_serial','render_p50_ms','ms/image','25张WIC EXIF显示尺寸读头中位')
    rows.append(dict(id=70,before=statistics.median(item['elapsed_ms'] for item in exports['before']),
        after=statistics.median(item['elapsed_ms'] for item in exports['after']),unit='ms/25photos',
        scope='8ce381a单路与ae9bd48双路，各3轮，同25照片；150输出逐源名SHA一致',kind='实测'))
    add(71,'G71_single_export','elapsed_ms','ms','单图导出三轮中位')
    add(72,'G72_cancel_response','elapsed_ms','ms','RenderAsync返回Task后立即Cancel到取消异常；非批量中段取消')
    add(73,'G73_same_name_avoidance','elapsed_ms','ms','保留原占名文件，文本render替代回调，发布_1；一次')
    rows.append(dict(id=74,before={key:parsed['before']['G74_exif_clear_vs_keep'][field] for key,field in [('clear','elapsed_ms'),('keep','render_p95_ms')]},after={key:parsed['after']['G74_exif_clear_vs_keep'][field] for key,field in [('clear','elapsed_ms'),('keep','render_p95_ms')]},unit='ms',scope='同张图片清除/保留元数据完整render各一次',kind='实测'))
    summary=dict(at=datetime.now().astimezone().isoformat(),code_before=versions['before']['commit'],
        code_after=versions['after']['commit'],rows=rows,real_samples_count=25,input_unique_sha256=25,
        source_manifest='source-manifest.json',output_comparisons='per-source-output-comparison.json',
        output_comparison_count=len(comparisons),all_output_comparisons_match=True,
        raw={side:info['raw'] for side,info in versions.items()},runner_sha256={side:info['runner_sha256'] for side,info in versions.items()},
        limitations=['Windows Web 25文件含同场景不同分辨率壁纸；不声称25个独立摄影场景',
          '42/43为WinRT缓存读取，不是素材整理页缩略图UI', '64为位图解码，不是UI预览首帧',
          '72是渲染开始立即取消，不是批次中段取消', '74输入为Windows照片，原EXIF可能缺失；不声称相机/GPS完整保留'])
    (OUT/'summary.json').write_text(json.dumps(summary,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps(summary,ensure_ascii=False,indent=2))

if __name__=='__main__': main()
