import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync } from 'node:fs';
import { rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { once } from 'node:events';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';

const dom = readFileSync(new URL('../StarryUnrealManager/Services/FabPromotionDom.js', import.meta.url), 'utf8').trim();
const origin = 'https://www.fab.com';
const promo = '/limited-time-free';
const listing = '/listings/00000000-0000-0000-0000-000000000001';
const title = 'Synthetic asset';
const url = (path, site = origin) => site + path + '?lang=en';
const card = (path, name) => '<div class="fabkit-Stack-root nTa5u2sc"><a class="fabkit-Text--bold" aria-label="Asset" href="' +
    path + '">' + name + '</a></div>';

async function waitFor(read) {
    for (let tries = 0; tries < 100; tries++) {
        const value = await read();
        if (value) return value;
        await delay(100);
    }
    throw new Error('Synthetic Edge document did not load.');
}

test('Fab promotion list parser with synthetic pages and an isolated Edge profile', { timeout: 35000 }, async () => {
    const profile = mkdtempSync(join(tmpdir(), 'fab-promotion-test-'));
    const edge = spawn(join(process.env['ProgramFiles(x86)'], 'Microsoft/Edge/Application/msedge.exe'), [
        '--headless=new', '--no-first-run', '--disable-background-networking', '--disable-gpu',
        '--host-resolver-rules=MAP * ~NOTFOUND', '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'
    ], { windowsHide: true, stdio: 'ignore' });
    let socket;
    let closeBrowser = async () => {};
    try {
        const marker = join(profile, 'DevToolsActivePort');
        const port = await waitFor(() => existsSync(marker) && readFileSync(marker, 'utf8').split(/\r?\n/)[0]);
        const targets = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
        socket = new WebSocket(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
        await once(socket, 'open');
        const pending = new Map();
        let id = 0;
        let document;
        const call = (method, params) => new Promise((done, fail) => {
            pending.set(++id, { done, fail });
            socket.send(JSON.stringify({ id, method, params }));
        });
        socket.onmessage = ({ data }) => {
            const message = JSON.parse(data);
            if (pending.has(message.id)) {
                const { done, fail } = pending.get(message.id);
                pending.delete(message.id);
                if (message.error) fail(new Error(message.error.message));
                else done(message.result);
            }
            if (message.method === 'Fetch.requestPaused') {
                const { requestId, request } = message.params;
                const match = request.url === document?.url;
                void call('Fetch.fulfillRequest', { requestId, responseCode: match ? 200 : 404,
                    responseHeaders: [{ name: 'Content-Type', value: 'text/html; charset=utf-8' },
                        { name: 'Cache-Control', value: 'no-store' }], body: Buffer.from(match ? document.html : '').toString('base64') });
            }
        };
        // Edge can hand the browser over to another process, so cleanup asks the browser itself to close.
        closeBrowser = () => Promise.race([call('Browser.close').catch(() => {}), delay(2000)]);
        await call('Fetch.enable');
        const evaluate = async expression => {
            const response = await call('Runtime.evaluate', { expression, returnByValue: true });
            assert.equal(response.exceptionDetails, undefined);
            return response.result.value;
        };
        let index = 0;
        const probe = async (html, path = promo, site = origin) => {
            ++index;
            document = { url: url(path, site), html: '<!doctype html><link rel="canonical" href="' + url(path) + '">' +
                '<body data-fixture="' + index + '">' + html };
            await call('Page.navigate', { url: document.url });
            await waitFor(() => evaluate('document.body?.dataset.fixture === ' + JSON.stringify(String(index))));
            return evaluate(dom + '(' + JSON.stringify(path) + ')');
        };

        const heading = 'Limited-Time Free (Until December 15 at 9:59 AM ET';
        const region = '<main><div class="fabkit-Container-root"><h2 as="h1" class="fabkit-Heading--xl">' + heading +
            '</h2><div class="oeSuy4_9 vL3jJySf">' + card(listing, title) + '</div></div>' +
            card(listing.replace(/1$/, '2'), 'Unrelated offer') + '</main>';
        assert.deepEqual(await probe(region), { heading, items: [{ path: listing, name: title }] });
        assert.equal(await probe(region, promo, 'https://lookalike.invalid'), null);
        assert.equal(await probe(region.replace(heading, 'On Sale')), null);
    } finally {
        await closeBrowser();
        socket?.close();
        if (edge.exitCode === null && edge.pid) {
            const exited = once(edge, 'exit');
            edge.kill();
            await Promise.race([exited, delay(3000)]);
        }
        if (dirname(resolve(profile)) === resolve(tmpdir()))
            await rm(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 });
    }
});
