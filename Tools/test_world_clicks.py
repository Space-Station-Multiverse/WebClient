#!/usr/bin/env python3
"""Regression test of world selection AND actual pickups in a real Chrome/WASM client.

Requires a running game server and a nearby, unobstructed SheetPlastic stack. Opaque test
points come from the source PNG and the quad actually emitted by the renderer, not the
click map or the selection algorithm. Each pickup is performed with Chrome mouse input,
and must remain in the active hand after a server-update interval.

python3 WebClient/Tools/test_world_clicks.py --web-url https://127.0.0.1:8891
"""
import argparse
import json
from pathlib import Path
import re
import subprocess
import tempfile
import time

from PIL import Image
from shot_probe import Browser


def invoke(browser, method, *args):
    expression = f"DotNet.invokeMethodAsync('SSMV.WebClient', {json.dumps(method)}"
    if args:
        expression += ', ' + ', '.join(json.dumps(arg) for arg in args)
    return browser.evaluate(expression + ')')


def hands(browser):
    return json.loads(invoke(browser, 'GetWorldClickHands'))


def render_data(browser, target):
    invoke(browser, 'GetWorldClickRenderData', target)
    browser.wait_for(f"(async()=>JSON.parse(await DotNet.invokeMethodAsync('SSMV.WebClient',"
                     f"'GetWorldClickRenderData',{target})).quad !== null)()", timeout=20)
    return json.loads(invoke(browser, 'GetWorldClickRenderData', target))


def project(data, x, y, width, height):
    # The recorded quad corners are top-left, top-right, bottom-left, bottom-right in NDC.
    q = data['quad']
    u, v = (x + .5) / width, (y + .5) / height
    nx = q[0] + u * (q[2] - q[0]) + v * (q[4] - q[0])
    ny = q[1] + u * (q[3] - q[1]) + v * (q[5] - q[1])
    w, h = data['size']
    return [(nx + 1) * w / 2, (1 - ny) * h / 2]


def scan(browser, target, data, image):
    points = [project(data, x, y, image.width, image.height)
              for y in range(image.height) for x in range(image.width)
              if image.getpixel((x, y))[3] >= 25]
    selected = invoke(browser, 'ScanWorldClickPoints', [n for p in points for n in p])
    failures = [p for p, uid in zip(points, selected) if uid != target]
    print(f"Opaque PNG pixels: {len(points) - len(failures)}/{len(points)} selected the stack", flush=True)
    if failures:
        raise AssertionError(f'{len(failures)} opaque rendered pixels missed; examples: {failures[:8]}')
    return len(points)


def run(browser, args):
    browser.call('Page.enable')
    browser.call('Runtime.enable')
    browser.call('Emulation.setDeviceMetricsOverride', {
        'width': args.width, 'height': args.height, 'deviceScaleFactor': 1, 'mobile': False,
    })
    if not args.attach:
        browser.call('Page.navigate', {'url': args.web_url.rstrip('/') + '/?autoconnect=1&bare=1'})
    ready = """(async()=> {
        const error = document.querySelector('#blazor-error-ui');
        if (error && error.style.display === 'block') return 'failed';
        try {
            return (await DotNet.invokeMethodAsync('SSMV.WebClient','GetPlayerPosDiag')).includes('pos=(')
                && (await DotNet.invokeMethodAsync('SSMV.WebClient','GetUiHitDiag',innerWidth/2,innerHeight/2))
                    .includes('ScalingViewport') ? 'ready' : 'loading';
        } catch { return 'loading'; }
    })()"""
    deadline = time.monotonic() + 300
    while time.monotonic() < deadline:
        status = browser.evaluate(ready)
        if status == 'ready':
            break
        if status == 'failed':
            raise RuntimeError('WebClient failed during startup:\n' + '\n'.join(browser.console_lines[-30:]))
        time.sleep(.5)
    else:
        raise TimeoutError('WebClient did not reach gameplay')
    time.sleep(2)
    cell = invoke(browser, 'GetPlasticCellDiag')
    match = re.search(r'uid=(\d+)', cell)
    assert match, f'No nearby plastic stack: {cell}'
    target = int(match[1])
    invoke(browser, 'SetWorldClickLegacyProjection', args.legacy_projection)
    invoke(browser, 'SetWorldClickRootViewport', args.root_viewport)
    time.sleep(.5)
    assert hands(browser)['active'] is None, 'Start this test with an empty active hand'
    data = render_data(browser, target)
    image_path = Path(__file__).resolve().parents[2] / 'Resources/Textures/Objects/Materials/Sheets/other.rsi'
    image = Image.open(image_path / (data['state'] + '.png')).convert('RGBA')
    drop_at = project(data, image.width / 2 - .5, image.height / 2 - .5, image.width, image.height)
    count = scan(browser, target, data, image)
    print('Query comparison:', invoke(browser, 'CompareWorldClickQueries', *drop_at, target), flush=True)

    # Cover every part of the stack, including its back sheets and lower/left edges.
    pickup_pixels = [(8, 6), (15, 6), (19, 9), (7, 15), (16, 16), (24, 16), (12, 26), (18, 27), (24, 25)]
    for i, (px, py) in enumerate(pickup_pixels):
        assert image.getpixel((px, py))[3] == 255, f'Test pixel {(px, py)} must be fully opaque'
        data = render_data(browser, target)
        point = project(data, px, py, image.width, image.height)
        browser.click(*point)
        browser.wait_for(f"(async()=>JSON.parse(await DotNet.invokeMethodAsync('SSMV.WebClient',"
                         f"'GetWorldClickHands')).active === {target})()", timeout=10)
        time.sleep(args.settle)
        assert hands(browser)['active'] == target, 'Pickup was rolled back after the server update'
        print(f'Pickup {i + 1}/{len(pickup_pixels)}: opaque PNG pixel {(px, py)} -> {point} PASS', flush=True)
        if args.screenshot and i == len(pickup_pixels) - 1:
            browser.screenshot(args.screenshot)
        # Leave the stack on the floor so the same test can be repeated at another size/build.
        browser.hover(*drop_at)
        browser.call('Input.dispatchKeyEvent', {'type': 'keyDown', 'key': 'q', 'code': 'KeyQ'})
        time.sleep(.06)
        browser.call('Input.dispatchKeyEvent', {'type': 'keyUp', 'key': 'q', 'code': 'KeyQ'})
        browser.wait_for("(async()=>JSON.parse(await DotNet.invokeMethodAsync('SSMV.WebClient',"
                         "'GetWorldClickHands')).active === null)()", timeout=10)
        time.sleep(args.settle)
        data = render_data(browser, target)
        count += scan(browser, target, data, image)
    print(f'PASS: {count} opaque-pixel selections and {len(pickup_pixels)} real Chrome pickups '
          f'at {args.width}x{args.height}', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--web-url', default='https://127.0.0.1:8891')
    parser.add_argument('--debug-port', type=int, default=9256)
    parser.add_argument('--attach', action='store_true')
    parser.add_argument('--width', type=int, default=1280)
    parser.add_argument('--height', type=int, default=720)
    parser.add_argument('--settle', type=float, default=1.5)
    parser.add_argument('--legacy-projection', action='store_true', help='A/B-test the previous renderer projection')
    parser.add_argument('--root-viewport', action='store_true', help='Reproduce GameplayState assigning the root viewport')
    parser.add_argument('--screenshot')
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='ssmv-world-click-', ignore_cleanup_errors=True) as profile:
        chrome = None
        browser = Browser(args.debug_port)
        try:
            if not args.attach:
                chrome = subprocess.Popen([
                    'google-chrome', '--headless=new', '--no-sandbox', '--disable-dev-shm-usage',
                    '--enable-gpu', '--ignore-gpu-blocklist', '--ignore-certificate-errors',
                    '--remote-allow-origins=*', f'--remote-debugging-port={args.debug_port}',
                    f'--user-data-dir={profile}', f'--window-size={args.width},{args.height}', 'about:blank',
                ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            for _ in range(100):
                try:
                    browser.connect()
                    break
                except Exception:
                    time.sleep(.1)
            try:
                run(browser, args)
            except Exception:
                if args.screenshot:
                    browser.screenshot(args.screenshot)
                raise
        finally:
            if browser.ws:
                try:
                    invoke(browser, 'StopWorldClickProbe')
                except Exception:
                    pass
                browser.ws.close()
            if chrome:
                chrome.terminate()
                try:
                    chrome.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    chrome.kill()
                    chrome.wait()


if __name__ == '__main__':
    main()
