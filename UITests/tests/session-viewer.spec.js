const { test, expect } = require('@playwright/test');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const securityHeadersSource = readFileSync(join(__dirname, '../../VibeRails/Middleware/SecurityHeadersMiddleware.cs'), 'utf8');
const desktopCsp = [...securityHeadersSource.split('internal const string ContentSecurityPolicy =')[1].split('private readonly')[0].matchAll(/"([^"]*)"/g)].map(match => match[1]).join('');
const started = Date.UTC(2026,8,30);
const envelope = {
    session: { id:'fixture', cli:'codex', startedUtc:new Date(started).toISOString(), endedUtc:new Date(started+60000).toISOString(), sessionDisplayName:'Replay fixture' },
    sessionLogs: [
        { id:1,timestampUtc:new Date(started).toISOString(),rawBytes:Buffer.from('First screen\r\n').toString('base64') },
        { id:2,timestampUtc:new Date(started+10000).toISOString(),rawBytes:Buffer.from('\x1b[2J\x1b[HNext screen <img src=x onerror=alert(1)>').toString('base64') }
    ],
    terminalSessionLogs:[],
    userInputs:[{id:1,sequence:1,timestampUtc:new Date(started+2000).toISOString(),inputText:'Make it readable',fileChanges:[{id:1,filePath:'example.js',diffContent:'--- a/example.js\n+++ b/example.js\n+const works = true;',linesAdded:1,linesDeleted:0}]}]
};
async function shell(page, csp = '', headers = {}) {
    await page.route('**/fixture', route => route.fulfill({ headers, contentType:'text/html',body:`<!doctype html><html><head>${csp}</head><body style="margin:0"><div id="host" style="height:950px"></div><div id="second" style="height:850px"></div></body></html>` }));
    await page.goto('/fixture');
}
async function mount(page, options = {}, recording = envelope) {
    await page.evaluate(async ({envelope,options}) => {
        const {mountSessionViewer} = await import('/session-replay/viewer.mjs');
        const {createEnvelopeSource} = await import('/session-replay/envelope.mjs');
        window.viewer = mountSessionViewer(document.getElementById('host'), {request:createEnvelopeSource(envelope),sessionId:'fixture',...options});
        await viewer.ready;
    }, {envelope:recording,options});
    return page.frameLocator('#host iframe');
}
async function stubReplayClipboard(page, { reject = false, allowFallback = false } = {}) {
    const inner = page.frames().find(frame => frame.url() === 'about:srcdoc');
    await inner.evaluate(({reject, allowFallback}) => {
        window.clipboardWrites = [];
        Object.defineProperty(navigator, 'clipboard', { value: { async writeText(value) {
            if (reject) throw new DOMException('Clipboard write denied', 'NotAllowedError');
            window.clipboardWrites.push(value);
        } } });
        document.execCommand = command => {
            const field = document.activeElement;
            if (!allowFallback || command !== 'copy' || field.tagName !== 'TEXTAREA') return false;
            window.clipboardWrites.push(field.value.slice(field.selectionStart, field.selectionEnd));
            return true;
        };
    }, {reject, allowFallback});
    return inner;
}

test('desktop copies the screen or the selected terminal text with the button and shortcuts', async ({page}) => {
    await shell(page);
    const frame = await mount(page);
    const inner = await stubReplayClipboard(page);
    const copy = frame.locator('#copy-terminal');
    const clipboard = () => inner.evaluate(() => window.clipboardWrites);
    await copy.click();
    await expect(copy).toHaveText('Copied');
    await expect.poll(clipboard).toEqual(['First screen']);
    await expect(copy).toHaveText('Copy screen');

    const screen = frame.locator('#terminal .xterm-screen');
    await screen.dblclick({position:{x:10,y:6}});
    await expect(copy).toHaveText('Copy selection');
    await copy.click();
    await expect.poll(clipboard).toEqual(['First screen', 'First']);

    await screen.dblclick({position:{x:10,y:6}});
    await page.keyboard.press('ControlOrMeta+c');
    await expect.poll(clipboard).toEqual(['First screen', 'First', 'First']);
    await page.keyboard.press('ControlOrMeta+a');
    await page.keyboard.press('ControlOrMeta+Shift+c');
    await expect.poll(clipboard).toEqual(['First screen', 'First', 'First', expect.stringContaining('First screen')]);
    expect(await page.evaluate(() => viewer.getState().position)).toBe(started);
});

test('Copy screen follows xterm scrollback and preserves logical line breaks', async ({page}) => {
    const wrappedLine = '  ' + 'x'.repeat(124);
    const lines = [wrappedLine, '', ...Array.from({length:30}, (_, index) => `Line ${index + 1}`)];
    const recording = {...envelope, sessionLogs:[{
        ...envelope.sessionLogs[0], rawBytes:Buffer.from(`\x1b[32m${lines.join('\r\n')}\x1b[0m`).toString('base64')
    }]};
    await shell(page);
    const frame = await mount(page, {}, recording);
    const inner = await stubReplayClipboard(page);
    const copy = frame.getByRole('button', {name:'Copy screen'});
    await copy.click();
    await expect.poll(() => inner.evaluate(() => window.clipboardWrites[0])).toBe(lines.slice(2).join('\n'));
    await frame.locator('#terminal .xterm-screen').hover({position:{x:20,y:20}});
    await page.mouse.wheel(0, -1000);
    await expect(frame.locator('#terminal .xterm-rows').first()).toContainText('xxxxxxxxxx');
    await frame.locator('#copy-terminal').click();
    await expect.poll(() => inner.evaluate(() => window.clipboardWrites[1])).toBe(lines.slice(0, 29).join('\n'));
});

test.describe('touch replay', () => {
    test.use({hasTouch:true, viewport:{width:320,height:740}});

    test('keeps a selection through playback and copies plain text from the readable snapshot', async ({page}) => {
        await shell(page);
        const frame = await mount(page);
        const inner = await stubReplayClipboard(page);
        const screen = frame.locator('#html-screen');
        const copy = frame.locator('#copy-terminal');
        await expect.poll(() => copy.evaluate(button => button.getBoundingClientRect().height)).toBeGreaterThanOrEqual(44);
        await expect(frame.locator('#html-geometry')).toContainText('120 × 30');
        await screen.evaluate(element => {
            const line = element.querySelector('.html-line span').firstChild;
            getSelection().setBaseAndExtent(line, 0, line, 5);
        });
        await expect(copy).toHaveText('Copy selection');
        await page.evaluate(async () => { await viewer.setSpeed('max'); await viewer.play(); });
        await expect(frame.locator('#playback-status')).toHaveText('End of recording');
        await expect(screen).toContainText('First screen');
        await copy.tap();
        await expect.poll(() => inner.evaluate(() => window.clipboardWrites)).toEqual(['First']);
        await screen.evaluate(() => getSelection().removeAllRanges());
        await expect(screen).toContainText('Next screen');
        await expect(copy).toHaveText('Copy screen');
        await copy.press('Enter');
        await expect.poll(() => inner.evaluate(() => window.clipboardWrites)).toEqual(['First', 'Next screen <img src=x onerror=alert(1)>']);
    });
});

test('clipboard denial falls back to copying or presents selected text for manual copy', async ({page}) => {
    await shell(page);
    const frame = await mount(page);
    const inner = await stubReplayClipboard(page, {reject:true, allowFallback:true});
    const copy = frame.locator('#copy-terminal');
    await copy.click();
    await expect(copy).toHaveText('Copied');
    await expect(copy).toBeFocused();
    expect(await inner.evaluate(() => window.clipboardWrites)).toEqual(['First screen']);

    await inner.evaluate(() => { document.execCommand = () => false; });
    await copy.click();
    const dialog = frame.getByRole('dialog', {name:'Copy terminal text'});
    await expect(dialog).toBeVisible();
    await expect(dialog.locator('pre')).toBeFocused();
    expect(await inner.evaluate(() => getSelection().toString())).toBe('First screen');
    await dialog.getByRole('button', {name:'Close details'}).click();
    await expect(copy).toBeFocused();
});

test('independent instances, patch/events, playback, rewind and complete disposal', async ({page}) => {
    const errors=[]; page.on('pageerror',error=>errors.push(error.message));
    await shell(page);
    const frame = await mount(page);
    await expect(frame.locator('#session-title')).toHaveText('Replay fixture');
    await expect(frame.locator('#tokens-saved')).toHaveText('Unavailable');
    await expect(frame.locator('.html-preview')).toHaveCount(0);
    await page.evaluate(async envelope => {
        const {mountSessionViewer}=await import('/session-replay/viewer.mjs');
        const {createEnvelopeSource}=await import('/session-replay/envelope.mjs');
        window.other=mountSessionViewer(document.getElementById('second'),{request:createEnvelopeSource(envelope),sessionId:'fixture'});
        await other.ready;
        await viewer.seek(viewer.getState().started+10000);
    }, envelope);
    await expect(frame.locator('#position')).toHaveText('00:10');
    await expect(page.frameLocator('#second iframe').locator('#position')).toHaveText('00:00');
    await frame.locator('.file-row').click();
    await expect(frame.locator('#editor')).toBeVisible();
    await frame.locator('#events-tab').click();
    await frame.locator('.activity-row').first().click();
    await expect(frame.locator('#event-body')).toContainText('Make it readable');
    await page.evaluate(async()=>{await viewer.seek(viewer.getState().started);await viewer.setSpeed('max');await viewer.play();});
    await expect(frame.locator('#playback-status')).toHaveText('End of recording');
    expect(await page.evaluate(()=>{const state=viewer.getState();return [state.position===state.end,state.playing,state.frameIndex===state.frameCount];})).toEqual([true,false,true]);
    await page.evaluate(async()=>{await viewer.seek(viewer.getState().started);});
    await expect(frame.locator('#position')).toHaveText('00:00');
    await page.evaluate(()=>{viewer.dispose();viewer.dispose();other.dispose();});
    await expect(page.locator('iframe')).toHaveCount(0);
    await mount(page);
    await expect(page.frameLocator('#host iframe').locator('#play')).toBeEnabled();
    expect(errors).toEqual([]);
});
// A CLI in its dark mode, on a light theme: each word in a color that would vanish there, then two that would not.
const paleWords = { truecolor: '\x1b[38;2;255;255;255m', indexed: '\x1b[38;5;231m', paper: '\x1b[38;2;250;252;253m', muted: '\x1b[38;2;153;153;153m',
    // The default background becomes the ink under SGR 7. A drawing glyph must not exempt the rest of its row from contrast.
    reverse: '\x1b[7;38;5;231m', heading: '\x1b[38;5;231m── ', label: '\x1b[38;2;255;255;255m│ ',
    turned: '\x1b[7;38;2;55;55;55;48;2;255;255;255m', plain: '\x1b[48;2;34;92;43m', boxed: '\x1b[48;2;55;55;55;38;2;255;255;255m', usual: '' };
for (const width of [1280, 390]) test(`a light terminal theme keeps a dark-mode CLI's pale text readable in the replay at ${width}px`, async ({page}) => {
    await page.setViewportSize({width,height:844});
    await page.addInitScript(() => localStorage.setItem('viberails_terminal_theme', 'salar'));
    await shell(page);
    const frame = await mount(page, {}, {...envelope, sessionLogs:[{ id:1,timestampUtc:new Date(started).toISOString(),
        rawBytes:Buffer.from(Object.entries(paleWords).map(([word, color]) => `${color}${word}\x1b[0m`).join('\r\n')).toString('base64') }]});
    // The color of a word and what is behind it, as computed by the browser.
    const colors = (screen, word) => frame.locator(`${screen} span`, {hasText:word}).first().evaluate(element => {
        let paper = element;
        while (getComputedStyle(paper).backgroundColor === 'rgba(0, 0, 0, 0)') paper = paper.parentElement;
        return [getComputedStyle(element).color, getComputedStyle(paper).backgroundColor];
    });
    const contrast = pair => {
        const [dark, light] = pair.map(color => color.match(/\d+/g).map(value => value/255).map(value => value <= .04045 ? value/12.92 : ((value+.055)/1.055)**2.4))
            .map(([r,g,b]) => .2126*r+.7152*g+.0722*b).sort((a,b) => a-b);
        return (light+.05)/(dark+.05);
    };
    // On a phone the HTML screen is the one people see, and xterm.js is still there to compare it with.
    const screen = width > 720 ? '#terminal .xterm-rows' : '#html-screen';
    await expect(frame.locator(screen)).toBeVisible();
    await expect(frame.locator(screen)).toContainText('usual');
    for (const word of Object.keys(paleWords)) {
        const pair = await colors(screen, word);
        expect(contrast(pair), `${word}: ${pair.join(' on ')}`).toBeGreaterThanOrEqual(4.5);
        expect(pair, `${word} is what xterm.js draws`).toEqual(await colors('#terminal .xterm-rows', word));
    }
    expect(await colors(screen, 'boxed')).toEqual(['rgb(255, 255, 255)', 'rgb(55, 55, 55)']);
    expect(await colors(screen, '──')).toEqual(['rgb(255, 255, 255)', 'rgb(250, 252, 253)']);
});

test('recording library and replay use the chat title ahead of a linked Board card', async ({page}) => {
    await shell(page);
    await page.evaluate(async envelope => {
        const {mountSessionViewer}=await import('/session-replay/viewer.mjs');
        const {createEnvelopeSource}=await import('/session-replay/envelope.mjs');
        const source=createEnvelopeSource(envelope);
        window.chatTitle=envelope.session.sessionDisplayName;
        window.viewer=mountSessionViewer(document.getElementById('host'),{
            sessionId:'fixture',library:true,request:async (path,options)=>{
                const result=await source(path,options);
                if(path==='/api/sessions/fixture') return {...result,
                    session:{...result.session,title:window.chatTitle},
                    cards:[{key:'VIBE-123',title:'The broader Board story',selection:''}]};
                return result;
            }});
        await viewer.ready;
    },envelope);
    const frame=page.frameLocator('#host iframe');
    await frame.locator('#browse').click();
    await expect(frame.locator('.session-option strong')).toHaveText('Replay fixture');
    await frame.locator('.session-option').click();
    await expect(frame.locator('#session-title')).toHaveText('Replay fixture');
    await expect(frame.locator('#board')).toHaveText('VIBE-123');
    await expect(frame.locator('#board')).toHaveAttribute('title','VIBE-123: The broader Board story');
    await page.evaluate(async()=>{window.chatTitle='';await viewer.reload();});
    await expect(frame.locator('#session-title')).toHaveText('The broader Board story');
});

test('compact replay fits desktop hosts and keeps both inspector tabs and their footers reachable', async ({page}) => {
    await shell(page);
    await page.evaluate(() => {
        document.getElementById('host').style.height = '100dvh';
        document.getElementById('second').remove();
    });
    const frame = await mount(page);
    const inner = page.frames().find(f => f.url() === 'about:srcdoc');
    for (const size of [{width:1477,height:800},{width:1280,height:600},{width:900,height:740},{width:1920,height:1080}]) {
        await page.setViewportSize(size);
        await expect.poll(() => inner.evaluate(() => {
            const main = document.querySelector('main'), workspace = document.querySelector('.workspace');
            const bounds = workspace.getBoundingClientRect();
            return document.documentElement.scrollHeight <= innerHeight + 1
                && document.documentElement.scrollWidth <= innerWidth
                && main.scrollHeight <= main.clientHeight + 1
                && bounds.bottom <= innerHeight && bounds.height >= innerHeight * .5;
        })).toBe(true);
        for (const selector of ['#copy-id','#reload','#browse','#skip-idle','.legend','.tool-strip','#capture-notes','#copy-terminal','.terminal-footer']) {
            await expect(frame.locator(selector)).toBeInViewport();
        }
        for (const tab of ['code','events']) {
            await frame.locator(`#${tab}-tab`).click();
            await expect(frame.locator(`#${tab}-panel .list-heading`)).toBeInViewport();
            await expect(frame.locator(`#${tab}-panel .list-footer`)).toBeInViewport();
            expect(await frame.locator(`#${tab}-panel`).evaluate(panel => panel.scrollHeight <= panel.clientHeight + 1)).toBe(true);
        }
    }
    await frame.locator('#code-tab').click();
    await frame.locator('.file-row').click();
    await expect(frame.locator('#editor .view-lines')).toContainText('const works = true;');
    await frame.locator('#file-search').fill('missing');
    await expect(frame.locator('#file-list')).toHaveText('No files match this filter.');
    await frame.locator('#file-search').clear();
    await frame.locator('#expand-panel').click();
    await expect(frame.locator('#expand-panel')).toHaveAttribute('aria-expanded','true');
    await page.keyboard.press('Escape');
    await expect(frame.locator('#expand-panel')).toHaveAttribute('aria-expanded','false');
    await frame.locator('#capture-notes').click();
    await expect(frame.locator('#detail-dialog')).toBeVisible();
    await expect(frame.locator('#detail-body')).toContainText('Session: fixture');
});

test('token savings display full and compact captures, zero, reloads and missing measurements', async ({page}) => {
    await shell(page);
    await page.evaluate(async envelope => {
        const {mountSessionViewer}=await import('/session-replay/viewer.mjs');
        const {createEnvelopeSource}=await import('/session-replay/envelope.mjs');
        window.recording = envelope;
        window.recording.proxyExchanges = [{sessionId:'fixture',charsBefore:50000,charsAfter:600},
            {sessionId:'another',charsBefore:999999,charsAfter:0}];
        window.replaySource = createEnvelopeSource(recording);
        window.viewer=mountSessionViewer(document.getElementById('host'),{
            sessionId:'fixture',request:(...args)=>window.replaySource(...args)});
        await viewer.ready;
    },envelope);
    const frame = page.frameLocator('#host iframe');
    await expect(frame.locator('#tokens-saved')).toHaveText('≈ 12,350');
    await expect(frame.locator('#tokens-saved')).toHaveAttribute('title', /4 characters per token/);
    await page.screenshot({path:'test-results/session-replay-savings-desktop.png',fullPage:false});
    await page.setViewportSize({width:390,height:844});
    await expect(frame.locator('#tokens-saved')).toBeVisible();
    const inner=page.frames().find(f=>f.url()==='about:srcdoc');
    expect(await inner.evaluate(()=>document.documentElement.scrollWidth<=innerWidth)).toBe(true);
    await page.screenshot({path:'test-results/session-replay-savings-mobile.png',fullPage:false});
    for (const [sizes, expected] of [[[{sessionId:'fixture',charsBefore:400,charsAfter:0}], '≈ 100'],
        [[{sessionId:'fixture',charsBefore:20,charsAfter:20}], '≈ 0'], [[], 'Unavailable']]) {
        await page.evaluate(async sizes => {
            const {createEnvelopeSource}=await import('/session-replay/envelope.mjs');
            delete recording.proxyExchanges;
            recording.proxySavings = sizes;
            window.replaySource = createEnvelopeSource(recording);
            await viewer.reload();
        }, sizes);
        await expect(frame.locator('#tokens-saved')).toHaveText(expected);
    }
});

test('mobile readable screen, safe text, narrow layout and 3-second sampling', async ({page})=>{
    await page.setViewportSize({width:390,height:844});
    await shell(page); const frame=await mount(page);
    await expect(frame.locator('.html-replay')).toBeVisible();
    await expect(frame.locator('#terminal-viewport')).not.toBeVisible();
    await expect(frame.locator('#html-screen')).toContainText('First screen');
    await page.evaluate(async()=>{await viewer.seek(viewer.getState().started+10000);});
    await expect(frame.locator('#html-screen')).toContainText('<img src=x onerror=alert(1)>');
    await expect(frame.locator('#html-screen img')).toHaveCount(0);
    await page.evaluate(()=>viewer.setSkipIdle(false));
    await page.evaluate(async()=>{await viewer.seek(viewer.getState().started);await viewer.setSpeed(10);await viewer.play();});
    await expect.poll(()=>page.evaluate(()=>viewer.getState().position)).toBeGreaterThan(started+10000);
    await expect(frame.locator('#html-screen')).toContainText('First screen');
    await expect(frame.locator('#html-screen')).toContainText('Next screen',{timeout:5000});
    await page.evaluate(()=>viewer.pause());
    const inner=page.frames().find(f=>f.url()==='about:srcdoc');
    expect(await inner.evaluate(()=>document.documentElement.scrollWidth<=innerWidth)).toBe(true);
    await page.setViewportSize({width:320,height:700});
    expect(await inner.evaluate(()=>document.documentElement.scrollWidth<=innerWidth)).toBe(true);
    await page.screenshot({path:'test-results/session-replay-mobile.png',fullPage:false});
});
test('stale load and teardown cancel pending data without resurfacing content', async({page})=>{
    await shell(page); await mount(page);
    await page.evaluate(async()=>{
        const {mountSessionViewer}=await import('/session-replay/viewer.mjs');
        window.aborted=false;
        viewer.dispose();
        window.viewer=mountSessionViewer(document.getElementById('host'),{sessionId:'pending',request:(_path,{signal})=>new Promise((resolve,reject)=>{
            window.requestStarted=true;signal.addEventListener('abort',()=>{window.aborted=true;reject(new DOMException('Aborted','AbortError'));});
        })});
    });
    await expect.poll(()=>page.evaluate(()=>window.requestStarted)).toBe(true);
    await page.evaluate(()=>viewer.dispose());
    await expect.poll(()=>page.evaluate(()=>window.aborted)).toBe(true);
    await expect(page.locator('iframe')).toHaveCount(0);
});
test('srcdoc works under the webview content policy',async({page})=>{
    await shell(page,`<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; base-uri 'self'">`);
    const frame=await mount(page);await expect(frame.locator('#play')).toBeEnabled();
});

test('replay initializes under the desktop response security headers', async ({page}) => {
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.route('**/*', async route => {
        const response = await route.fetch();
        await route.fulfill({ response, headers: { ...response.headers(),
            'content-security-policy': desktopCsp,
            'x-content-type-options': 'nosniff',
            'x-frame-options': 'SAMEORIGIN' } });
    });
    await shell(page, '', { 'content-security-policy': desktopCsp,
        'x-content-type-options': 'nosniff', 'x-frame-options': 'SAMEORIGIN' });
    const frame = await mount(page);
    await expect(frame.locator('#play')).toBeEnabled();
    expect(errors).toEqual([]);
});
test('a new load supersedes an initial request and stale failure cannot replace it',async({page})=>{
    await shell(page);
    await page.evaluate(async envelope=>{
        const {mountSessionViewer}=await import('/session-replay/viewer.mjs');
        const {createEnvelopeSource}=await import('/session-replay/envelope.mjs');
        const source=createEnvelopeSource(envelope);
        window.viewer=mountSessionViewer(document.getElementById('host'),{sessionId:'old',request:(path,options)=>{
            if(path==='/api/sessions/old') return new Promise((resolve,reject)=>{
                window.initialPending=true;
                options.signal.addEventListener('abort',()=>{window.initialAborted=true;setTimeout(()=>reject(new Error('Late old failure')),30);});
            });
            return source(path,options);
        }});
    },envelope);
    await expect.poll(()=>page.evaluate(()=>window.initialPending)).toBe(true);
    await page.evaluate(()=>viewer.load('fixture'));
    await page.evaluate(()=>viewer.ready);
    await expect.poll(()=>page.evaluate(()=>window.initialAborted)).toBe(true);
    await expect(page.frameLocator('#host iframe').locator('#session-title')).toHaveText('Replay fixture');
    await expect(page.frameLocator('#host iframe').locator('#notice')).not.toHaveClass(/error/);
    await expect(page.frameLocator('#host iframe').locator('#notice')).not.toContainText('Late old failure');
});
test('desktop entry point carries tab auth, honors comment seek past end and closes on Escape',async({page})=>{
    await shell(page);
    const requests=[];
    await page.route('**/api/v1/session-replay/**',async route=>{
        requests.push(route.request().headers()['viberails_tab']);
        const path=new URL(route.request().url()).pathname;
        if(path.endsWith('/frames')) return route.fulfill({json:{items:[{id:1,at:started,data:'RG9uZQ==',cols:80,rows:24}],next:1,done:true}});
        return route.fulfill({json:{session:{id:'fixture',cli:'codex',title:'Fixture',started,ended:started+60000,directory:''},cards:[],prompts:[],changes:[],geometry:[],frameSource:'enriched',frameCount:1,frameBytes:4,frameMaxId:1,proxyMaxId:0,end:started+60000,notes:[]}});
    });
    await page.evaluate(async started=>{
        sessionStorage.setItem('viberails_tab','test-tab');
        const {showReplayModal}=await import('/js/modules/session-viewer.js');
        window.modal=await showReplayModal('fixture',{seekToUtc:started+100000});
    },started);
    expect(requests.every(token=>token==='test-tab')).toBe(true);
    const frame=page.frameLocator('iframe[data-session-replay]');
    await expect(frame.locator('#playback-status')).toHaveText('End of recording');
    expect(await page.evaluate(()=>modal.viewer.getState().playing)).toBe(false);
    await frame.locator('#expand-panel').click();
    await page.keyboard.press('Escape');
    await expect(page.locator('iframe')).toHaveCount(1);
    await expect(frame.locator('#expand-panel')).toHaveAttribute('aria-expanded','false');
    await page.keyboard.press('Escape');
    await expect(page.locator('iframe')).toHaveCount(0);
});
test('newer uploads expose their captured model, tool arguments and request/response bodies',async({page})=>{
    await shell(page);
    await page.evaluate(async envelope=>{
        const {mountSessionViewer}=await import('/session-replay/viewer.mjs');
        const {createEnvelopeSource}=await import('/session-replay/envelope.mjs');
        envelope.proxyExchanges=[{id:'capture',sessionId:'fixture',createdUtc:new Date(envelope.session.startedUtc).toISOString(),
            provider:'openai',method:'POST',path:'/responses',statusCode:200,elapsedMs:123,
            requestBefore:'{"model":"uploaded-model","reasoning":{"effort":"high"}}',requestAfter:'{"model":"uploaded-model"}',
            responseBody:JSON.stringify({output:[{type:'function_call',call_id:'call',name:'read_file',arguments:'{"path":"example.js"}'}]})}];
        window.viewer=mountSessionViewer(document.getElementById('host'),{request:createEnvelopeSource(envelope),sessionId:'fixture'});
        await viewer.ready;
    },envelope);
    const frame=page.frameLocator('#host iframe');
    await expect(frame.locator('#model')).toHaveText('uploaded-model');
    await expect(frame.locator('#effort')).toHaveText('high');
    await frame.locator('#events-tab').click();
    await frame.locator('.activity-row').filter({hasText:'read_file'}).click();
    await expect(frame.locator('#event-body')).toContainText('example.js');
    await frame.getByRole('button',{name:'Response',exact:true}).click();
    await expect(frame.locator('#event-body')).toContainText('function_call');
});

test('one full view: no view switch, the inspector always shows, and Max replaces 100x',async({page})=>{
    await shell(page);
    const frame=await mount(page);
    await expect(frame.locator('#view-simple, #view-advanced, .view-switch')).toHaveCount(0);
    for(const id of ['#inspector-panel','.metadata','.tool-strip','#timeline-markers','#skip-idle']) await expect(frame.locator(id)).toBeVisible();
    // Tom Select moves the selected option within the native select, so compare the set.
    expect(Object.fromEntries(await frame.locator('#speed option').evaluateAll(options=>options.map(option=>[option.value,option.textContent]))))
        .toEqual({1:'1× speed',2:'2× speed',5:'5× speed',10:'10× speed',25:'25× speed',max:'Max speed'});
    expect(await page.evaluate(async()=>{try{await viewer.setSpeed(100);return 'accepted';}catch(error){return error.name;}})).toBe('RangeError');
    expect(await page.evaluate(()=>'setView' in viewer)).toBe(false);
    // Choosing Max in the picker plays from the playhead straight to the end.
    await frame.locator('.play-controls .ts-control').click();
    await frame.locator('#speed-ts-dropdown [data-value="max"]').click();
    await expect(frame.locator('#speed')).toHaveValue('max');
    await frame.locator('#play').click();
    await expect(frame.locator('#playback-status')).toHaveText('End of recording');
    await expect(frame.locator('#position')).toHaveText(await frame.locator('#total').textContent());
    await expect(frame.locator('#play')).toContainText('Play');
});
// Review of VB-PRTTC-153 (finding R3): Max reached the end timestamp while frames at that instant
// were still past its byte boundary, then stopped there and never wrote them.
test('max speed plays a final timestamp group larger than its byte budget to the last frame',async({page})=>{
    await page.setViewportSize({width:390,height:844});
    await shell(page);
    await page.evaluate(async started=>{
        const {mountSessionViewer}=await import('/session-replay/viewer.mjs');
        const {createEnvelopeSource}=await import('/session-replay/envelope.mjs');
        const at=offset=>new Date(started+offset).toISOString(), line='x'.repeat(4094)+'\r\n';
        // 159 frames of 4 KiB share the final instant: about 2.5 ticks of the 256 KiB budget.
        const sessionLogs=[{id:1,timestampUtc:at(0),rawBytes:btoa('initial\r\n')}];
        for(let id=2;id<=160;id++) sessionLogs.push({id,timestampUtc:at(10000),rawBytes:btoa(id===160?'TAIL_SENTINEL\r\n':line)});
        const envelope={session:{id:'end-batch',cli:'codex',startedUtc:at(0),endedUtc:at(10000),sessionDisplayName:'End batch'},sessionLogs,terminalSessionLogs:[],userInputs:[]};
        window.viewer=mountSessionViewer(document.getElementById('host'),{request:createEnvelopeSource(envelope),sessionId:'end-batch'});
        await viewer.ready; await viewer.setSpeed('max'); await viewer.play();
    },started);
    const frame=page.frameLocator('#host iframe');
    await expect(frame.locator('#playback-status')).toHaveText('End of recording');
    expect(await page.evaluate(()=>{const state=viewer.getState();return {playing:state.playing,atEnd:state.position===state.end,frameIndex:state.frameIndex,frameCount:state.frameCount};}))
        .toEqual({playing:false,atEnd:true,frameIndex:160,frameCount:160});
    await expect(frame.locator('#html-screen')).toContainText('TAIL_SENTINEL');
});
