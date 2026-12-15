from pathlib import Path
import datetime
import json
import statistics
import sys

root = Path(__file__).resolve().parents[3] / 'evidence/mediatools-perf-1216/ingest'
run = sys.argv[1] if len(sys.argv) > 1 else 'trial1'
sources = {side: f'{run}-{side}/perf-results.json' for side in ('baseline', 'after')}
data = [json.loads((root / name).read_text(encoding='utf-8-sig')) for name in sources.values()]
samples = [{row['name']: row for row in document['results']} for document in data]
rows = []


def record(index, key, field, scope, unit='ms', kind='实测'):
    before, after = [field(sample[key]) if callable(field) else sample[key][field] for sample in samples]
    assert before is not None and after is not None
    rows.append(dict(id=index, before=before, after=after, unit=unit, scope=scope, kind=kind))


meta = 'removable-metadata-and-destination-prepare'
move = 'sorter-same-volume-move-and-undo'
record(21, meta, 'removable_api_elapsed_ms', '检测已插入的可移动盘元数据，各发现一张。未计物理插入到系统通知。', kind='替代实测')
record(22, 'copy-progress', 'first_ms', '服务启动到首个枚举回调，计时分辨率 1ms')
record(23, meta, 'destination_prepare_ms', '创建自定义收卡目的地')
for index, name, label in [(24, 'small', '100×8 KiB'), (25, 'large', '1×64 MiB')]:
    assert samples[0][name]['source_hashes'] == samples[1][name]['source_hashes']
    record(index, name, lambda result: statistics.median(result['throughput_mib_s']), label + ' 同卷，含清单写入，三轮中位数', 'MiB/s')
record(26, 'copy-progress', 'persist_ms', '100 项清单重新原子持久化')
record(27, 'copy-progress', lambda result: result['updates'] * 1000 / result['elapsed_ms'], '100 项，服务层回调频率，未计 UI 刷新', '次/秒')
rows.append(dict(id=28, before='N/A', after='N/A', unit='', scope='IngestState 无暂停状态，IngestOptions 无暂停开关，另测取消后重拷见第 29、30 项', kind='源码证据'))
record(29, 'copy-cancel-retry', 'cancel_to_return_ms', '64 MiB 文件首个 4 MiB 块后请求取消到返回')
record(30, 'copy-cancel-retry', 'retry_elapsed_ms', '64 MiB 被取消项整件重拷。无字节断点续传。', kind='替代实测')
record(31, 'sha256-verify', 'sha_verify_elapsed_ms', '64 MiB 源和副本 SHA-256，均通过')
record(34, 'sequential-two-destination-copy-near-match-not-feature', lambda result: result['bytes_per_destination'] * 2 * 1000 / 1048576 / result['total_elapsed_ms'], 'IngestOptions 无第二备份。实测两次顺序收卡到不同目录的合计吞吐。', 'MiB/s', '替代实测')
record(35, 'sorter-identify-1000', 'cold_ms', '1000 项首次按后缀扫描，含隔离检查')
record(36, 'sorter-identify-1000', 'warm_ms', '1000 项复扫，包含后缀分类和目标生成')
record(37, 'suffix', 'elapsed_ms', '1000 项后缀整理，校验全部使用 Rename，含报告')
record(38, move, 'move_elapsed_ms', '方向快速，16 张照片同卷移动，含清单')
record(39, 'cross', 'elapsed_ms', 'CopyTemporary 从 C 盘只读复制 19704352 字节到 D 盘，计时外核 SHA，保留原件')
record(44, move, 'undo_elapsed_ms', '撤销 16 项方向整理，核对恢复数')
record(45, 'suffix-same-name-conflict-one-file', 'elapsed_ms', '1 项冲突，含报告，核对既有目标内容')
rows.append(dict(id=46, before={key: samples[0][key]['elapsed_ms'] for key in ('off','on')}, after={key: samples[1][key]['elapsed_ms'] for key in ('off','on')}, unit='ms', scope='100×8 KiB 实际收卡及后处理，关/开', kind='实测'))
record(102, 'copy-progress', 'regressions', '100 项四路并发收卡，正字节进度倒退次数', '次')
record(103, 'copy-cancel-retry', 'remnants', '取消后目标目录残留数，已独占重开源文件', '个')
assert len(rows) == len(set(row['id'] for row in rows)) == 22
summary = dict(at=datetime.datetime.now().astimezone().isoformat(), code_before=data[0]['source_revision'], code_after=data[1]['source_revision'], coverage=[row['id'] for row in rows], rows=rows, raw=dict(before=sources['baseline'], after=sources['after'], runner='tools/perf1216/ingest/Program.cs'))
(root / 'summary.json').write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding='utf-8')
print(len(rows), rows[17])
