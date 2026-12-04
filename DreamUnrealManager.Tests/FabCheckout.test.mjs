import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

// The checkout guard runs inside Fab's checkout page; here it gets a fake page and fake Epic payment requests.
const guard = readFileSync(new URL('../DreamUnrealManager/Services/FabCheckout.js', import.meta.url), 'utf8').trim();
const api = 'https://payment-website-pci.ol.epicgames.com/v2/purchase/';
const expected = { offerId: 'a'.repeat(32), namespace: 'b'.repeat(32) };

function order(change = () => {}) {
    const value = {
        orderStatus: 'PREVIEW', canQuickPurchase: true,
        lineOffers: [{ ...expected, quantity: 1, totalPrice: 0 }],
        totalPrice: 0, paymentCurrencyAmount: 0, redeemRewardAmount: 0, paymentItems: [],
        purchaseOrderPriceSummary: { purchasePrice: { totalPrice: { amount: 0 } }, orderPrice: { amount: 0 }, paymentAmount: { amount: 0 } }
    };
    change(value);
    return value;
}

const payload = { totalAmount: 0, redeemRewardAmount: 0, canQuickPurchase: true, storePaymentMethod: false, captchaToken: 'token', originatingRequest: 'x' };

function page(path = '/payment/web/purchase') {
    const sent = [];
    class Xhr {
        listeners = [];
        open(method, url) { this.url = url; }
        send(body) { sent.push({ url: this.url, body }); }
        addEventListener(type, handler) { this.listeners.push(handler); }
        respond(status, data) {
            Object.assign(this, { status, responseText: JSON.stringify(data) });
            for (const handler of this.listeners) handler();
        }
    }
    const window = { fetch: async () => ({ status: 200, clone: () => ({ json: async () => ({}) }) }) };
    window.top = window;
    const context = vm.createContext({ window, XMLHttpRequest: Xhr, URL, Request: class {}, location: { origin: 'https://www.fab.com', pathname: path, href: 'https://www.fab.com' + path, hash: '' },
        document: { getElementById: () => null, querySelectorAll: () => [] }, Date });
    vm.runInContext(`(${guard})(${JSON.stringify(expected)})`, context);
    const request = (name, body) => {
        const xhr = new Xhr();
        xhr.open('POST', api + name);
        xhr.send(JSON.stringify(body));
        return xhr;
    };
    const status = () => context.window.__starrryCheckout.step();
    return { request, sent, status, window: context.window };
}

test('a zero total order for the expected offer is let through once', () => {
    const fab = page();
    fab.request('order-preview', {}).respond(200, { orderResponse: order() });
    assert.equal(fab.status().status, 'ready');
    fab.request('confirm-order', payload);
    assert.throws(() => fab.request('confirm-order', payload), /unverified checkout/);
    assert.equal(fab.sent.filter(request => request.url.endsWith('confirm-order')).length, 1);
});

test('orders that are not exactly the one free offer are never submitted', () => {
    const unsafe = [
        o => o.lineOffers.push({ ...o.lineOffers[0] }),
        o => o.lineOffers[0].offerId = 'c'.repeat(32),
        o => o.lineOffers[0].namespace = 'c'.repeat(32),
        o => o.lineOffers[0].quantity = 2,
        o => o.lineOffers[0].totalPrice = 1,
        o => o.totalPrice = 0.01,
        o => o.paymentCurrencyAmount = '0',
        o => o.purchaseOrderPriceSummary.paymentAmount.amount = 1,
        o => o.purchaseOrderPriceSummary.purchasePrice.totalPrice.amount = 1,
        o => o.redeemRewardAmount = 5,
        o => o.walletBalanceUsed = 3,
        o => o.paymentItems.push({ amount: 0 }),
        o => o.canQuickPurchase = false,
        o => delete o.lineOffers
    ];
    for (const change of unsafe) {
        const fab = page();
        fab.request('order-preview', {}).respond(200, { orderResponse: order(change) });
        assert.equal(fab.status().status, 'unsafe', String(change));
        assert.throws(() => fab.request('confirm-order', payload), /unverified checkout/);
    }
});

test('submissions that would pay, spend rewards or save a payment method are stopped', () => {
    for (const change of [{ totalAmount: 1 }, { redeemRewardAmount: 2 }, { storePaymentMethod: true }, { paymentMethodId: 'card' }]) {
        const fab = page();
        fab.request('order-preview', {}).respond(200, { orderResponse: order() });
        assert.throws(() => fab.request('confirm-order', { ...payload, ...change }), /unverified checkout/, JSON.stringify(change));
        assert.equal(fab.status().status, 'unsafe');
    }
});

test('nothing is submitted before a preview, during a refresh or through an unknown purchase call', () => {
    const fab = page();
    assert.throws(() => fab.request('confirm-order', payload), /unverified checkout/);
    const other = page();
    other.request('order-preview', {}).respond(200, { orderResponse: order() });
    other.request('order-preview', {});
    assert.throws(() => other.request('confirm-order', payload), /unverified checkout/);
    const unknown = page();
    assert.throws(() => unknown.request('confirm-order-v2', payload), /unverified checkout/);
    assert.match(unknown.status().reason, /confirm-order-v2/);
});

test('the guard stays out of every other page', () => {
    const fab = page('/listings/x');
    assert.equal(fab.window.__starrryCheckout, undefined);
});
