import assert from 'node:assert/strict';
import { chromium } from 'playwright';

const { WORK, PORT, PORTWAY_SEED_PASSWORD, PORTWAY_SEED_TOKEN } = process.env;
const host = 'api.internal.companyname.com';
const base = `https://${host}`;
const fps = 25;
const view = { width: 1100, height: 680 };

const browser = await chromium.launch({ args: [`--host-resolver-rules=MAP ${host}:443 127.0.0.1:${PORT}`] });
const context = await browser.newContext({
    viewport: view,
    deviceScaleFactor: 2,
    ignoreHTTPSErrors: true,
    colorScheme: 'light',
    reducedMotion: 'reduce'
});
context.setDefaultTimeout(10000);
await context.addInitScript(() => sessionStorage.setItem('portway_promo_closed', '1'));
const page = await context.newPage();

let now = 0;
const shots = [];
const moves = [{ from: 0, to: 0, x: 640, y: 560 }];
const clicks = [];
const zooms = [{ from: 0, to: 0, scale: 1, x: 550, y: 340 }];

const hold = (ms) => (now += ms);
const snap = async (fade = 0, settle = 250) => {
    await page.waitForTimeout(settle);
    shots.push({ at: now, fade, png: (await page.screenshot()).toString('base64') });
};
const zoom = (scale, x, y, ms) => zooms.push({ from: now, to: now + ms, scale, x, y });
const moveTo = async (target, ms = 640) => {
    const box = await target.boundingBox();
    const x = box.x + Math.min(box.width / 2, 120);
    const y = box.y + box.height / 2;
    moves.push({ from: now, to: now + ms, x, y });
    hold(ms);
    await page.mouse.move(x, y);
    await snap(80);
    hold(120);
};
const click = async (target, fade = 160, settle = 500) => {
    await moveTo(target);
    clicks.push(now);
    await target.click();
    hold(100);
    await snap(fade, settle);
};
const type = async (text) => {
    for (const key of text) {
        await page.keyboard.type(key);
        hold(64);
        await snap(0, 60);
    }
};

for (let warmup = 0; warmup < 3; warmup++)
    await context.request.get(`https://localhost:${PORT}/api/WMS/WMS/Warehouses?$filter=Country eq 'NL'`, {
        headers: { Authorization: `Bearer ${PORTWAY_SEED_TOKEN}` }
    });
await page.goto(`${base}/_/login`);
await page.fill('#usernameInput', 'admin');
await page.fill('#passwordInput', PORTWAY_SEED_PASSWORD);
await page.click('#signInBtn');
await page.waitForURL('**/dashboard');
await page.goto(`${base}/_/endpoints`);
await page.getByText('Departments', { exact: true }).waitFor();
const version = page.locator('#sidebarVersion');
await version.filter({ hasText: /\d/ }).waitFor();
await version.evaluate((node) => (node.textContent = 'Production'));

await snap(0, 800);
hold(700);
await click(page.getByPlaceholder('Search endpoints'));
await type('wareh');
hold(250);
await click(page.getByText('Warehouses', { exact: true }).first(), 200, 900);
hold(1300);
const still = now;

await moveTo(page.locator('#topbarDocs'));
clicks.push(now);
await page.goto(`${base}/docs/tag/wmswarehouses/GET/api/%7Benv%7D/WMS/Warehouses`);
const test = page.getByRole('button', { name: /Test Request/ }).first();
await test.waitFor();
hold(100);
await snap(280, 1500);
hold(900);
await click(test, 240, 1000);
hold(300);

const dialog = page.getByRole('dialog').first();
await click(dialog.getByPlaceholder('Token').first());
await page.keyboard.insertText(PORTWAY_SEED_TOKEN);
hold(120);
await snap(80);
hold(250);
const filter = dialog.locator('tr').filter({ has: page.getByLabel('Include $filter in request') });
await click(filter.getByLabel('Value'));
await type("Country eq 'NL'");
hold(300);

const send = dialog.getByRole('button', { name: /^Send/ }).first();
await moveTo(send);
clicks.push(now);
const [response] = await Promise.all([
    page.waitForResponse((r) => r.url().includes('/api/WMS/WMS/Warehouses')),
    send.click()
]);
const { value } = await response.json();
assert.equal(response.status(), 200);
assert.ok(value.length > 0 && value.every((row) => row.Country === 'NL'), 'filtered rows expected');
hold(160);
await dialog.getByText('200 OK').waitFor();
await page.waitForTimeout(500);

const pane = await dialog.getByText('200 OK').evaluateHandle((node) => {
    while (node.scrollHeight <= node.clientHeight + 20 || !/auto|scroll/.test(getComputedStyle(node).overflowY))
        node = node.parentElement;
    return node;
});
const distance = await pane.evaluate((node) => node.scrollHeight - node.clientHeight);
const ease = (p) => (p < 0.5 ? 4 * p ** 3 : 1 - (2 - 2 * p) ** 3 / 2);
await pane.evaluate((node) => (node.scrollTop = 0));
await snap(80);
hold(200);
zoom(1.14, 550, 340, 1100);
for (let step = 1; step <= 25; step++) {
    await pane.evaluate((node, top) => (node.scrollTop = top), distance * ease(step / 25));
    hold(40);
    await snap(0, 20);
}
hold(3000);
zoom(1, 550, 340, 700);
moves.push({ from: now, to: now + 700, x: moves[0].x, y: moves[0].y });
hold(100);
shots.push({ at: now, fade: 500, png: shots[0].png });
hold(600);

const openStage = async (deviceScaleFactor) => {
    const stage = await browser.newPage({ viewport: { width: 1200, height: 795 }, deviceScaleFactor });
    await stage.setContent(`<!doctype html><style>
* { margin: 0; box-sizing: border-box; }
body { width: 1200px; height: 795px; overflow: hidden; background:
  radial-gradient(60% 70% at 12% 4%, #d3b3ea 0%, #d3b3ea00 100%),
  radial-gradient(55% 60% at 100% 100%, #cba6e6 0%, #cba6e600 100%),
  radial-gradient(60% 60% at 95% 0%, #f6effb 0%, #f6effb00 100%), #e7daf2; }
#window { position: absolute; left: 90px; top: 69px; width: 1020px; height: 657px; border-radius: 12px; overflow: hidden; background: #fff; }
#shade { position: absolute; left: 90px; top: 69px; width: 1020px; height: 657px; border-radius: 12px; box-shadow: 0 24px 56px -8px #3b1d4a59; }
#bar { height: 26px; background: #eee7f3; display: flex; align-items: center; gap: 7px; padding-left: 12px; }
#bar i { width: 8px; height: 8px; border-radius: 50%; background: #cdbfd8; }
#screen { position: relative; width: 1020px; height: 631px; }
#screen img { position: absolute; inset: 0; width: 100%; height: 100%; }
#cursor { position: absolute; left: 0; top: 0; width: 24px; height: 24px; transform-origin: 4px 3px; filter: drop-shadow(0 1px 2px #0006); }
#ring { position: absolute; width: 32px; height: 32px; margin: -16px; border-radius: 50%; background: #7b2d8e; }
#camera { position: absolute; inset: 0; }
</style><div id="camera"><div id="shade"></div><div id="window"><div id="bar"><i></i><i></i><i></i></div>
<div id="screen"><img id="under"><img id="over"><div id="ring"></div>
<svg id="cursor" viewBox="0 0 24 24"><path d="M4 3v16.5l4.3-4 2.7 6.2 3-1.3-2.7-6.1H17z" fill="#1c1220" stroke="#fff" stroke-width="1.5" stroke-linejoin="round"/></svg></div></div></div>`);
    await stage.evaluate(
        async (data) => {
            const images = await Promise.all(
                data.shots.map(async ({ png }) => {
                    const image = new Image();
                    image.src = `data:image/png;base64,${png}`;
                    await image.decode();
                    return image.src;
                })
            );
            const $ = (id) => document.getElementById(id);
            const ease = (p) => (p < 0.5 ? 4 * p ** 3 : 1 - (2 - 2 * p) ** 3 / 2);
            const at = (keys, time, props) => {
                const index = keys.findLastIndex((key) => key.from <= time);
                const key = keys[index];
                const previous = keys[index - 1] ?? key;
                const p = key.to > key.from ? ease(Math.min(1, (time - key.from) / (key.to - key.from))) : 1;
                return props.map((prop) => previous[prop] + (key[prop] - previous[prop]) * p);
            };
            const ratio = 1020 / data.width;
            window.render = async (time) => {
                const index = data.shots.findLastIndex((shot) => shot.at <= time);
                const { at: start, fade } = data.shots[index];
                $('under').src = images[Math.max(0, index - 1)];
                $('over').src = images[index];
                $('over').style.opacity = fade ? Math.min(1, (time - start) / fade) : 1;
                const [x, y] = at(data.moves, time, ['x', 'y']);
                const since = time - (data.clicks.findLast((click) => click <= time) ?? -1e9);
                const press = since < 200 ? 1 - 0.14 * Math.sin((Math.PI * since) / 200) : 1;
                $('cursor').style.transform = `translate(${x * ratio - 4}px, ${y * ratio - 3}px) scale(${press})`;
                $('ring').style.cssText =
                    `left:${x * ratio}px;top:${y * ratio}px;opacity:${since < 360 ? 0.28 * (1 - since / 360) : 0};transform:scale(${0.4 + Math.min(1, since / 360) * 0.8})`;
                const [scale, cx, cy] = at(data.zooms, time, ['scale', 'x', 'y']);
                $('camera').style.transformOrigin = `${90 + cx * ratio}px ${95 + cy * ratio}px`;
                $('camera').style.transform = `scale(${scale})`;
                await Promise.all([$('under').decode(), $('over').decode()]);
            };
        },
        { shots, moves, clicks, zooms, width: view.width }
    );
    return stage;
};

const poster = await openStage(2);
await poster.evaluate((time) => window.render(time), still);
await poster.addStyleTag({ content: '#cursor, #ring { display: none; }' });
await poster.screenshot({ path: `${WORK}/still.png` });

const stage = await openStage(1);
const frames = Math.floor((now / 1000) * fps);
for (let frame = 0; frame < frames; frame++) {
    await stage.evaluate((time) => window.render(time), (frame * 1000) / fps);
    await stage.screenshot({ path: `${WORK}/frames/${String(frame).padStart(4, '0')}.png` });
}
await browser.close();
console.log(`${frames} frames, ${(now / 1000).toFixed(1)} s`);
