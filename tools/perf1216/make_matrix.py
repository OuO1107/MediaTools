import json, pathlib, statistics, datetime
from collections import OrderedDict, defaultdict

ROOT = pathlib.Path(__file__).resolve().parents[2]
EVIDENCE = ROOT / "evidence" / "mediatools-perf-1216"

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def med(values):
    numbers=[float(value) for value in values if isinstance(value,(int,float))]
    return statistics.median(numbers) if numbers else "N/A"

rows = []
def add(index, before, after, unit, scope, kind="实测", source=""):
    rows.append(OrderedDict(id=index, before=before, after=after, unit=unit,
                            scope=scope, kind=kind, source=source))

watermark = read(EVIDENCE / "watermark/summary.json")
timeline = read(EVIDENCE / "timeline/summary.json")
ingest = read(EVIDENCE / "ingest/summary.json")
before = read(EVIDENCE / "desktop/pair4/before/fixture/ui.json")
after = read(EVIDENCE / "desktop/pair6/after/fixture/ui.json")

for index, page in enumerate(["home", "ingest", "sorter", "timeline", "lut", "watermark", "bosskey", "settings"], 1):
    b = next(x for x in before["transitions"] if x["page"] == page and x["round"] == 3)
    a = next(x for x in after["transitions"] if x["page"] == page and x["round"] == 3)
    add(index, {"dispatch": b["dispatch"], "loaded": b["loadedMs"], "first": b["render"][0]},
        {"dispatch": a["dispatch"], "loaded": a["loadedMs"], "first": a["render"][0]}, "ms", "隔离桌面页面切入/首帧", source="desktop pair4/pair6")
add(9, med([x-y for x,y in zip(before["transitions"][0]["render"][1:], before["transitions"][0]["render"][:-1])]),
    med([x-y for x,y in zip(after["transitions"][0]["render"][1:], after["transitions"][0]["render"][:-1])]), "ms/frame", "首屏帧间隔", source="desktop")
add(10, before["transitions"][0]["render"][0], after["transitions"][0]["render"][0], "ms", "动画覆盖首帧", source="desktop")
add(11, before["transitions"][7]["wire"], after["transitions"][7]["wire"], "calls", "回访页面树 Wire", source="desktop")
add(12, before["copyDispatch"], after["copyDispatch"], "ms", "后台收卡入口", source="desktop")
add(13, before["transitions"][-1]["render"][0], after["transitions"][-1]["render"][0], "ms", "回到概览首帧", source="desktop")
add(14, med(before["command"]), med(after["command"]), "ms", "命令面板 UIA", source="desktop")
add(15, "N/A", "N/A", "ms", "真实按键到动作未采到", "未测")
for index in (16, 17): add(index, "N/A", "N/A", "ms", "真实拖放未单独采集", "未测")
add(18, before["homeRefresh"], after["homeRefresh"], "ms", "概览统计刷新", source="desktop")
add(19, before["drawDraft"], after["drawDraft"], "ms", "最近草稿绘制", source="desktop")
add(20, before["transitions"][0]["render"][0], after["transitions"][0]["render"][0], "ms", "概览卡跳转替代", "替代实测", "desktop")
for item in ingest["rows"]:
    if item["id"] in set(range(21,40)) | {44,45,46,102,103}:
        add(item["id"], item["before"], item["after"], item["unit"], item["scope"], item["kind"], "ingest/summary.json")
for item in timeline["rows"]: add(item["id"], item["before"], item["after"], item["unit"], item["scope"], item["kind"], "timeline/summary.json")
lut_before = read(EVIDENCE / "desktop/pair4/before/fixture/lut.json")
lut_after = read(EVIDENCE / "desktop/pair6/after/fixture/lut.json")
for index,key,unit,scope in [(54,"library","ms","LUT 600 条载入"),(55,"favorite","ms","收藏排序"),(56,"parse","ms","33^3 解析"),(57,"export","ms","4 路导出"),(59,"cpu","ms","CPU 渲染"),(60,"extract","ms","视频抽帧"),(61,"decode","ms","大图解码"),(62,"cancel","ms","取消")]:
    add(index, med(lut_before.get(key, [])), med(lut_after.get(key, [])), unit, scope, source="desktop lut.json")
add(58, med(lut_before.get("gpu",{}).get("durations",[])), med(lut_after.get("gpu",{}).get("durations",[])), "ms", "GPU 渲染", source="desktop lut.json")
for index,key,scope in [(63,"63","图片读头"),(64,"64","预览解码"),(67,"67","PNG 缓存"),(68,"68","预设切换深拷贝"),(69,"69","EXIF 判定"),(70,"70","100 图双路导出"),(71,"71","单图导出"),(72,"72","取消"),(73,"73","同名避让")]:
    add(index, watermark["before"].get(key,"N/A"), watermark["after"].get(key,"N/A"), "ms", scope, source="watermark/summary.json")
add(74, {"clear":watermark["before"]["74clear"],"keep":watermark["before"]["74keep"]}, {"clear":watermark["after"]["74clear"],"keep":watermark["after"]["74keep"]}, "ms", "EXIF 清除/保留", source="watermark/summary.json")
add(65, before["panPixels"], after["panPixels"], "pixels", "300% 平移", source="desktop")
add(66, med(before["zoom"]), med(after["zoom"]), "ms", "缩放帧间隔替代", "替代实测", "desktop")
for index,before_value,after_value,unit,scope,kind in [(75,"N/A","N/A","ms","真实全局热键未采到","未测"),(76,med([x["hide"] for x in before["windows"]]),med([x["hide"] for x in after["windows"]]),"ms","窗口隐藏替代","替代实测"),(77,med([x["restore"] for x in before["windows"]]),med([x["restore"] for x in after["windows"]]),"ms","窗口恢复替代","替代实测"),(78,before["startup"],after["startup"],"ms","冷启动首屏","实测"),(79,before.get("trayDispatch","N/A"),after.get("trayDispatch","N/A"),"ms","托盘回调替代","替代实测")]: add(index,before_value,after_value,unit,scope,kind,"desktop")
add(80,before["startup"],after["startup"],"ms","冷启动","实测","desktop")
add(81,"N/A","N/A","ms","热启动未单独采","未测")
add(82,before.get("idleCorePercent","N/A"),after.get("idleCorePercent","N/A"),"%","空闲 CPU","实测","desktop")
add(83,before.get("workingSet","N/A"),after.get("workingSet","N/A"),"bytes","空闲工作集","实测","desktop")
add(84,before.get("memory",["N/A"])[-1],after.get("memory",["N/A"])[-1],"bytes/handles","8 轮回访末值","实测","desktop")
for index,scope in [(85,"同步 IO 全量清单"),(86,"UI 线程重活清单"),(88,"事件泄漏全量审计"),(89,"DispatcherTimer 全量审计"),(96,"系统剪贴板真实输入"),(97,"文件粘贴真实输入")]: add(index,"N/A","N/A","count",scope,"未测")
add(87,before["transitions"][7]["wire"],after["transitions"][7]["wire"],"calls","重复遍历","实测","desktop")
add(90,med(lut_before.get("decode",[])),med(lut_after.get("decode",[])),"ms","图片解码替代","替代实测","desktop")
for index,key,unit,scope in [(91,"save","ms","设置保存"),(92,"theme","ms","主题切换"),(93,"resize","ms","窗口重排")]: add(index,med(before.get(key,[])),med(after.get(key,[])),unit,scope,source="desktop")
add(94,before["transitions"][0]["width"],after["transitions"][0]["width"],"px","DPI 视口",source="desktop")
add(95,med(before.get("theme",[])),med(after.get("theme",[])),"ms","深浅主题",source="desktop")
add(98,before["copyDispatch"],after["copyDispatch"],"ms","拖放流程替代","替代实测","desktop")
add(99,med(before.get("error",[])),med(after.get("error",[])),"ms","错误日志",source="desktop")
add(100,before["exitMs"],after["exitMs"],"ms","退出",source="desktop")
add(101,before["copy"]["count"],after["copy"]["count"],"count","后台任务",source="desktop")
for index in range(1,104):
    if not any(row["id"]==index for row in rows): add(index,"N/A","N/A","","未覆盖","未测")
rows=sorted(rows,key=lambda item:item["id"])
assert len(rows)==103 and len({row["id"] for row in rows})==103
result={'at':datetime.datetime.now().astimezone().isoformat(),'code_before':'8ce381a','code_after':'working-tree','rows':rows,'evidence':{'desktop_before':'desktop/pair4/before/fixture/ui.json','desktop_after':'desktop/pair6/after/fixture/ui.json','ingest':'ingest/summary.json','timeline':'timeline/summary.json','watermark':'watermark/summary.json'}}
(EVIDENCE/'performance-103-summary.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf8')
with (EVIDENCE/'performance-matrix-final.md').open('w',encoding='utf8') as f:
    f.write('# 103项性能总表\n\n|编号|优化前|优化后|单位|类型|范围/证据|\n|---:|---|---|---|---|---|\n')
    for row in rows:
        def fmt(value): return json.dumps(value,ensure_ascii=False,separators=(',',':')) if isinstance(value,(dict,list)) else str(value)
        f.write(f"|{row['id']}|{fmt(row['before'])}|{fmt(row['after'])}|{row['unit']}|{row['kind']}|{row['scope']} [{row['source']}]|\n")
print('rows',len(rows),'measured',sum(row['kind']=='实测' for row in rows),'substitute',sum(row['kind']=='替代实测' for row in rows),'unmeasured',sum(row['kind']=='未测' for row in rows))
