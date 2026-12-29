"""Makes setup/banner.png, the picture on the left of the installer, from the icon and the drawing of the app itself. Needs Chrome."""
import functools, http.server, os, threading
from playwright.sync_api import sync_playwright
HERE = os.path.dirname(os.path.abspath(__file__)); ROOT = os.path.join(HERE, '..')
STUB = "window.chrome=window.chrome||{};window.__h=[];window.chrome.webview={addEventListener:(t,f)=>__h.push(f),postMessage(){}}"
class Quiet(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *a): pass
server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), functools.partial(Quiet, directory=os.path.join(ROOT, 'ui')))
threading.Thread(target=server.serve_forever, daemon=True).start()
light = dict(Mode='Rainbow', Color='#2a7cff', Brightness=100, Speed=1, ByTemperature=False)
profile = dict(CpuCurve=[30, 36, 55, 82], CaseCurve=[25, 30, 48, 72], Light=light, Own={})
temp = lambda id, part, name, v: dict(id=id, part=part, name=name, value=v, limit=100, hot=85, status='')
drive = lambda size, free: dict(size=size, free=free, life=99)
STATE = dict(active='Gaming', profiles=dict(Gaming=profile), names=['Default', 'Gaming'], factory=dict(Gaming=profile), curveTemps=[30, 45, 60, 75], lightsEnabled=True, lights=[dict(Key='a', Label='Front fans', On=True)], allDark=False, keyboardOn=False, memoryAllowed=True, keepRunning=True, needsRestart=False, theme='dark', language='en', darkWithPc=True, frontFan='b', cooler='tower')
READING = dict(cpu=dict(temp=46, load=3), gpu=dict(temp=36, load=6), ram=dict(percent=41, used=6.6), idleHeaders=0, details=[], alerts=[], control=dict(fans=[], testing=False),
    temps=[temp('cpu', 'partCpu', 'CPU', 46), temp('gpu', 'partGpu', 'GPU', 36), dict(temp('k', 'partDrive0', 'SSD', 45), facts=drive(1000, 370)), dict(temp('s', 'partDrive1', 'SSD', 40), facts=drive(512, 438))],
    fans=[dict(id='a', name='CPU cooler', value=1395, source='board'), dict(id='b', name='Case fans', value=884, source='board'), dict(id='g', name='Graphics card', value=0, source='gpu')])
MESSAGES = [('system', [dict(title='RAM', rows=[['1', ''], ['2', '']])]), ('lights', dict(waiting=False, rival=False, memory=2, zones=[dict(key='a', name='a')])), ('state', STATE), ('places', dict(memory=['A2', 'B2'], free=[], sticks=[], drives={}, version='')), ('reading', READING)]
with sync_playwright() as p:
    browser = p.chromium.launch(executable_path='/usr/bin/google-chrome'); page = browser.new_page(viewport=dict(width=1280, height=780), device_scale_factor=2, color_scheme='dark', reduced_motion='reduce')
    page.add_init_script(STUB); page.goto(f'http://127.0.0.1:{server.server_port}/index.html')
    for kind, data in MESSAGES: page.evaluate('([t,d])=>__h.forEach(f=>f({data:{type:t,data:d}}))', [kind, data])
    page.wait_for_timeout(500); drawing = page.locator('#pc').screenshot(path='/tmp/banner-pc.png')
    import base64
    icon = open(os.path.join(ROOT, 'src', 'icon.svg'), encoding='utf-8').read().replace('width="256" height="256"', 'width="84" height="84"')
    page.set_viewport_size(dict(width=330, height=500))
    page.goto('about:blank'); page.set_content('<body style="margin:0;width:330px;height:500px;overflow:hidden;position:relative;background:linear-gradient(160deg,#1d2a36,#111417 62%);font-family:Segoe UI,Inter,sans-serif;color:#eceef0">'
        '<div style="position:absolute;inset:34px 0 auto;text-align:center">' + icon + '<div style="font-size:27px;font-weight:600;letter-spacing:-.02em;margin-top:10px">TermoGauge</div></div>'
        '<img style="position:absolute;left:28px;top:216px;height:350px;border-radius:12px;filter:drop-shadow(0 14px 26px #000b)" src="data:image/png;base64,' + base64.b64encode(drawing).decode() + '">'
        '<div style="position:absolute;inset:auto 0 0;height:70px;background:linear-gradient(#11141700,#111417)"></div></body>')
    page.wait_for_timeout(300); page.screenshot(path=os.path.join(HERE, 'banner.png'))
    browser.close()
