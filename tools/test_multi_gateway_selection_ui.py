"""Check the gateway actually shown and requested when the directory is unavailable."""
import os
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

WEB = Path(__file__).resolve().parents[1] / "web"
REMOTE = "1" * 32
ORIGIN = "https://safe-code.local"
BROWSER = os.environ.get("SAFECODE_TEST_BROWSER", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")

BRIDGE = """
window.calls = [];
window.directories = [];
const originalInterval = window.setInterval;
window.setInterval = function(callback, delay, ...rest) {
    if (delay === 30000) window.refreshDirectory = callback;
    return originalInterval.call(window, callback, delay, ...rest);
};
window.chrome = {webview: {postMessage(message) {
    const {action, gateway_target: target} = message.args || {};
    calls.push({action, target});
    const done = result => window.safeCodeNativeResponse({id:message.id, result});
    if (action === 'multi.list') directories.push(done);
    else if (action === 'list') queueMicrotask(() => done({enabled:true, keys:[], gatewayRevision:71}));
    else queueMicrotask(() => done({}));
}}};
"""


def check(browser, name, chosen):
    page = browser.new_page()
    try:
        page.route(ORIGIN + "/**", lambda route: route.fulfill(
            path=WEB / route.request.url.split("/")[-1].split("?")[0]))
        page.add_init_script(BRIDGE)
        page.goto(ORIGIN + "/gateway.html" + chosen)
        page.wait_for_function("window.directories?.length === 1")
        selector = page.locator("#gateway-selector")
        initial = selector.input_value()
        page.evaluate("directories.shift()({error:'目录暂不可用', status:503})")
        page.evaluate("refreshDirectory()")
        assert page.evaluate("directories.length") == 1, f"{name}: directory read did not retry, initial selection={initial}"
        assert initial == name
        directory = {"self":{"id":"self","name":"本地测试","online":True},
                     "children":[{"id":REMOTE, "name":"远端测试", "online":True, "scope":"manage"}]}
        page.evaluate("value => directories.shift()({value})", directory)
        expect(selector).to_have_value(name)
        expect(selector.locator("option:checked")).to_contain_text({
            REMOTE:"远端测试", "local":"本机网关", "all":"全部网关"}[name])
        if name == "all":
            expect(page.locator('.gateway-primary-actions')).to_be_hidden()
            expect(page.locator('.gateway-controls')).to_be_hidden()
            expect(page.locator('.mg-gear')).to_be_visible()
        assert page.evaluate("calls.some(row => row.action === 'list')") == (name != "all")
        if name == REMOTE:
            assert page.evaluate("id => calls.filter(row => row.action === 'list').every(row => row.target === id)", REMOTE)
            page.evaluate("refreshDirectory(); refreshDirectory()")
            page.evaluate("value => directories.pop()({value})", {**directory, "children":[]})
            page.evaluate("value => directories.shift()({value})", directory)
            expect(selector).to_have_value(name)
            expect(selector.locator("option:checked")).to_contain_text("授权已失效")
        if name == "all":
            expect(page.locator(".mg-panel")).to_contain_text("远端测试")
    finally:
        page.close()


if __name__ == "__main__":
    with sync_playwright() as p:
        with p.chromium.launch(executable_path=BROWSER) as browser:
            for selected, fragment in [(REMOTE, "#gateway=" + REMOTE), ("all", "#gateways"), ("local", "")]:
                check(browser, selected, fragment)
                print(selected, "directory recovery passed")
