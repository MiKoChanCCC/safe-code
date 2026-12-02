"""Workspace phases, reduced motion and saved SSH profile switching through the normal UI."""
import argparse
import os
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1]
BRIDGE = """
window.__safeCodeDesktop = true;
window.__safeCodeAcceptance = true;
window.__safeCodeConnectionAcceptance = true;
window.calls = [];
window.holdConnect = true;
window.failDisconnect = false;
window.holdList = false;
window.saved = [
  {host:'192.0.2.18', username:'dev', port:22},
  {host:'192.0.2.18', username:'dev', port:2222},
  {host:'198.51.100.24', username:'ops', port:22}
];
window.chrome = {webview:{postMessage({id,op,args}) {
  window.calls.push({op,args});
  let result = null, error;
  const reply = () => safeCodeNativeResponse({id,result,error});
  if(op === 'notice.state') result = {accepted:true};
  if(op === 'services.preferences') result = {enabled:false,diagnosticsEnabled:false,confirmed:true};
  if(op === 'login.servers') {
    result = window.saved;
    if(window.holdList) { window.finishList = reply; return; }
  }
  if(op === 'connection.disconnect' && window.failDisconnect) error = '请先安全卸载目录，再切换服务器。';
  if(op === 'connect') {
    window.finishConnect = issue => {
      if(issue) {error = issue; reply();return;}
      const server = {hostname:args.port === 2222 ? 'atlas-build' : args.username === 'ops' ? 'studio-dev' : 'atlas-dev',
        osId:'ubuntu',osVersion:'24.04',username:args.username,assignedIps:[args.host],observedEgressIp:args.host,
        systemLocale:'en_US.UTF-8',timezone:'America/New_York',statuses:{account:true,localization:true}};
      result={server};reply();
    };
    if(!window.holdConnect)window.finishConnect();
    return;
  }
  if(op==='deployment.settings.get')result={accountSaved:true,localeRegion:'us_ny'};
  if(op==='resources')result={cpuPercent:18.4,memoryUsedBytes:3.2*1024**3,memoryTotalBytes:8*1024**3,diskUsedBytes:26*1024**3,diskTotalBytes:80*1024**3};
  if(op==='metrics')result={latencyMs:32,lossPercent:0};
  if(op==='ip.info')result={location:'美国 · 洛杉矶',city:'Los Angeles',regionCode:'us',score:86,geoSource:'fixture'};
  if(op==='environment.assess')result={riskScore:18,level:'low',message:'低风险'};
  if(op==='desktopKey.status')result={configured:false,running:false};
  if(op==='bridge.status')result={connected:false,running:false,configuration:''};
  queueMicrotask(reply);
}}};
"""


def run(evidence=None):
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=os.getenv('SAFECODE_TEST_BROWSER',
                                     '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'))
        for platform in ('windows', 'macos'):
            page = browser.new_page(viewport={'width': 820, 'height': 700}, device_scale_factor=1.5,
                                    reduced_motion='no-preference' if platform == 'windows' else 'reduce')
            errors = []
            page.on('pageerror', lambda error: errors.append(str(error)))

            def files(route):
                prefix = 'https://safe-code.local/'
                path = ROOT / route.request.url.removeprefix(prefix).split('?')[0]
                if route.request.url.startswith(prefix) and path.is_file():
                    route.fulfill(path=path)
                else:
                    route.abort()

            def capture(name):
                if evidence:
                    evidence.mkdir(parents=True, exist_ok=True)
                    page.screenshot(path=evidence / (platform+'-'+name+'.png'))

            page.route('**/*', files)
            page.add_init_script('window.__safeCodePlatform="'+platform+'";'+BRIDGE)
            page.goto('https://safe-code.local/web/index.html')
            page.wait_for_function('window.safeCodeNativeReady')
            page.locator('#ip').fill('192.0.2.18')
            page.locator('#username').fill('dev')
            page.locator('#password').fill('fixture')
            page.locator('#connect').click()
            page.wait_for_function("calls.some(m=>m.op==='connect')")
            assert page.locator('#workspace-screen > :visible').evaluate_all('els=>els.map(e=>e.id)') == ['connection-progress']
            assert page.evaluate("calls.filter(m=>m.op==='window.resize').at(-1).args.layout") == 'connecting'
            page.set_viewport_size({'width':535,'height':106 if platform=='windows' else 66})
            page.wait_for_function("() => {const r=document.querySelector('#connection-progress').getBoundingClientRect();return r.top>=0 && r.bottom<=innerHeight}")
            page.evaluate("new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)))")
            capture('connecting')
            page.set_viewport_size({'width':820,'height':700 if platform=='windows' else 660})
            page.evaluate("window.motion=[];const animate=Element.prototype.animate;Element.prototype.animate=function(k,o){motion.push({step:this.classList.contains('step'),delay:o.delay,origin:k[0].transform});return animate.call(this,k,o);};finishConnect()")
            expect(page.locator('#workspace-hostname')).to_have_text('atlas-dev')
            expect(page.locator('#switch-server')).to_be_visible()
            page.wait_for_function("calls.some(m=>m.op==='metrics')")
            steps = page.evaluate("motion.filter(m=>m.step)")
            if platform == 'windows':
                assert len(steps)==7 and steps[0]['delay'] < steps[-1]['delay'] and steps[0]['origin']=='translateX(-14px)'
            else:
                assert not page.evaluate('motion')
            page.wait_for_timeout(490)
            capture('deployment')
            page.locator('#maintenance-mode').click()
            page.wait_for_timeout(460)
            capture('maintenance')
            awaitable = page.locator('#server-switch-dialog')
            page.locator('#switch-server').click()
            expect(awaitable.locator('.server-option')).to_have_count(3)
            expect(awaitable.locator('.server-option').first).to_be_disabled()
            capture('picker')
            page.keyboard.press('Escape')
            expect(awaitable).to_be_hidden()
            assert not page.evaluate("calls.some(m=>m.op==='connection.disconnect')")
            page.evaluate("window.holdList=true")
            page.locator('#switch-server').click()
            page.locator('#server-switch-other').click()
            page.locator('#back').click()
            page.evaluate("finishList();window.holdList=false")
            expect(page.locator('#workspace-hostname')).to_have_text('atlas-dev')
            assert not page.evaluate("calls.some(m=>m.op==='connection.disconnect')")
            page.evaluate("window.failDisconnect=true")
            page.locator('#switch-server').click()
            awaitable.locator('.server-option').nth(1).click()
            expect(page.locator('#app-message-body')).to_contain_text('安全卸载')
            page.locator('#app-message-confirm').click()
            expect(page.locator('#workspace-hostname')).to_have_text('atlas-dev')
            page.evaluate("window.failDisconnect=false;window.holdConnect=false")
            page.locator('#switch-server').click()
            awaitable.locator('.server-option').nth(1).click()
            expect(page.locator('#workspace-hostname')).to_have_text('atlas-build')
            args=page.evaluate("calls.filter(m=>m.op==='connect').at(-1).args")
            assert args['savedProfile'] and 'password' not in args and args['port']==2222
            page.locator('#switch-server').click()
            awaitable.locator('.server-option').filter(has_text='198.51.100.24').click()
            expect(page.locator('#workspace-hostname')).to_have_text('studio-dev')
            page.locator('#switch-server').click()
            page.locator('#server-switch-other').click()
            page.locator('#ip').fill('203.0.113.64'); page.locator('#username').fill('dev')
            page.locator('#password').fill('temporary-fixture')
            page.evaluate("window.holdConnect=true")
            page.locator('#connect').click()
            page.wait_for_function("calls.filter(m=>m.op==='connect').at(-1).args.host==='203.0.113.64'")
            page.evaluate("finishConnect('服务器暂不可达，请重试。')")
            expect(page.locator('#retry-connect')).to_be_visible()
            assert page.locator('#workspace-screen > :visible').count()==1
            page.locator('#retry-connect').click()
            page.wait_for_function("calls.filter(m=>m.op==='connect'&&m.args.host==='203.0.113.64').length===2")
            page.locator('#cancel-connect').click()
            page.evaluate("finishConnect()")
            expect(page.locator('#connection-progress-text')).to_have_text('已取消连接。')
            page.locator('#edit-connection').click()
            expect(page.locator('#login-screen')).to_be_visible()
            expect(page.locator('#back')).to_have_text('重新连接上一台服务器')
            page.evaluate('window.holdConnect=false')
            page.locator('#back').click()
            expect(page.locator('#workspace-hostname')).to_have_text('studio-dev')
            assert not errors, errors
            page.close()
        browser.close()


if __name__ == '__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('--evidence',type=Path)
    run(parser.parse_args().evidence)
    print('Compact connection, entrance motion, saved profile selection, cancellation and retry passed on both UI paths.')
