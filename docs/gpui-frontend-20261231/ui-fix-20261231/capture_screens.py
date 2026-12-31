"""Capture one screenshot per GPUI page on an isolated desktop (for side-by-side diff evidence)."""
import json, os, shutil, sys, time
from pathlib import Path
sys.dont_write_bytecode = True
sys.path.insert(0, 'D:/muse/gpui-gate-probe')
import desktop as gate

root = Path(sys.argv[1]).resolve()
out = Path(sys.argv[2]).resolve()
out.mkdir(parents=True, exist_ok=True)
exe = root / 'app' / 'MediaTools.WinUI.exe'
gate.root = root
pages = ['home', 'ingest', 'sorter', 'timeline', 'lut', 'watermark', 'photolayout',
         'convert', 'assetparser', 'bosskey', 'settings']
for key in pages:
    iso = root / ('isolated-shot-' + key)
    cfg = iso / 'Local/MediaTools.WinUI'
    cfg.mkdir(parents=True, exist_ok=True)
    (iso / 'drafts').mkdir(exist_ok=True)
    settings = {'Version': 1, 'ThemeMode': 'Light', 'Startup': {'MinimizeToTrayOnClose': False},
                'Updates': {'AutoCheckUpdates': False}, 'AiAccess': {'Enabled': False}}
    (cfg / 'settings.json').write_text(json.dumps(settings), encoding='utf8')
    os.environ.update(MEDIATOOLS_TEST_ROOT=str(iso), MEDIA_TOOLS_DISABLE_UPDATES='1',
                      MEDIA_TOOLS_DRAFT_ROOT=str(iso / 'drafts'),
                      MEDIATOOLS_SORTER_STATE=str(iso / 'sorter-state'),
                      MEDIA_TOOLS_TEST_NO_BOSSKEY='1')
    for k in ('MT_BACKEND_DLL', 'MT_MPV_DLL', 'MT_TEST_FFMPEG'):
        os.environ.pop(k, None)
    folder = 'ui-fix-' + key
    res = root / 'results' / folder
    if res.exists():
        shutil.rmtree(res)
    app = gate.Probe(str(exe), folder, ['--no-tray', '--page', key])
    try:
        if app.hwnd and not app.done():
            time.sleep(5)
            app.state('ready')
            app.shot(key)
    finally:
        if app.hwnd and not app.done():
            gate.u.PostMessageW(app.hwnd, 0x10, 0, 0)
        app.finish(8)
    shot = res / (key + '.png')
    if shot.exists():
        shutil.copy2(shot, out / ('new-' + key + '.png'))
        print('captured', key, shot.stat().st_size)
    else:
        print('MISSING', key)
