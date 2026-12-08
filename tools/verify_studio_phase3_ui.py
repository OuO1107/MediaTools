"""阶段3真实窗口取证；复用项目既有 Cua 窗口适配器，不伪造页面数据。"""
import argparse
from datetime import datetime
import json
from pathlib import Path
import time
import verify_studio_phase2_ui as base
from studio_virtual_display import virtual_display
import ctypes

OUT=Path(__file__).resolve().parents[1]/'.git/studio-phase3/ui-final'

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--pid',required=True,type=int)
    parser.add_argument('--window-id',required=True,type=int)
    parser.add_argument('--case',choices=['matrix','picker','run','state'],default='matrix')
    args=parser.parse_args()
    base.OUT=OUT
    OUT.mkdir(parents=True,exist_ok=True)
    ui=base.UI(args.pid,args.window_id)
    ui.scope['session']='studio-phase3'
    display=virtual_display()
    left,top,right,bottom=display['work']
    ui.call('virtual-placement','set_window_frame',x=left+60,y=top+60,width=1770,height=1200)
    ui.scale=ctypes.windll.user32.GetDpiForWindow(ctypes.c_void_p(args.window_id))/96
    rect=ctypes.wintypes.RECT()
    ctypes.windll.user32.GetWindowRect(ctypes.c_void_p(args.window_id),ctypes.byref(rect))
    assert left<=rect.left<rect.right<=right and top<=rect.top<rect.bottom<=bottom
    (OUT/'virtual-display.json').write_text(json.dumps({'at':datetime.now().astimezone().isoformat(),
        'driver':'Cua Driver','display':display,'window_rect':[rect.left,rect.top,rect.right,rect.bottom],
        'dpi_scale':ui.scale},ensure_ascii=False,indent=2),encoding='utf-8')
    if args.case=='matrix':
        checks=[]
        for theme in ['Dark','Light']:
            ui.navigate('Settings',theme+'-settings')
            ui.click(theme+'-theme',element_id='Theme'+theme)
            for page,name in [('Ingest','ingest'),('Sorter','sorter-empty')]:
                label=f'{theme.lower()}-1180-{name}'
                ui.navigate(page,label+'-navigation')
                state=ui.state(label)
                title=ui.element(state,element_id='BreadcrumbText')['label']
                assert title=={'Ingest':'收卡台','Sorter':'素材整理'}[page]
                checks.append({'file':label+'.png','breadcrumb':title})
        (OUT/'matrix-results.json').write_text(json.dumps({'at':datetime.now().astimezone().isoformat(),'checks':checks},ensure_ascii=False,indent=2),encoding='utf-8')
    elif args.case=='picker':
        ui.navigate('Sorter','fixture-sorter')
        print(ui.click('fixture-pick',element_id='PickFolderButton')['tree_markdown'])
    elif args.case=='run':
        ui.navigate('Settings','run-settings')
        ui.click('run-dark',element_id='ThemeDark')
        ui.navigate('Sorter','run-sorter')
        state=ui.click('run-start',element_id='StartButton')
        deadline=time.monotonic()+60
        while not ui.element(state,element_id='StartButton').get('enabled'):
            assert time.monotonic()<deadline,'真实整理超时'
            time.sleep(.5)
            state=ui.state('run-poll')
        ui.click('grouped-select',label='按文件夹',role='RadioButton')
        state=ui.state('dark-1180-sorter-grouped')
        assert ui.element(state,element_id='BreadcrumbText')['label']=='素材整理'
        print(state['tree_markdown'])
    else:
        print(ui.state('manual-final')['tree_markdown'])

if __name__=='__main__':main()
