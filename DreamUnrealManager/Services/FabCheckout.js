(function (expected) {
    // Runs before Fab's checkout page (AddScriptToExecuteOnDocumentCreated) and only in that page. It watches the page's
    // requests to Epic's payment service: the order passes only when it is exactly the expected offer at a zero total,
    // paid with nothing. step() is polled by the app; it ticks required agreements and presses the free checkout button.
    if (window !== window.top || location.origin !== 'https://www.fab.com' || location.pathname !== '/payment/web/purchase')
        return;
    const api = 'https://payment-website-pci.ol.epicgames.com/v2/purchase/';
    const known = ['initialize', 'order-preview', 'confirm-order'];
    const state = { status: 'loading', reason: '', order: null, submitted: false, confirm: '', clicked: false, readySince: 0, ticked: [] };
    const zero = value => value === 0;

    function stop(reason) {
        if (state.status !== 'unsafe')
            Object.assign(state, { status: 'unsafe', reason });
    }

    // The order as Epic previews it: one line, the expected offer, every total exactly 0, no payment and no rewards.
    function orderProblem(order) {
        if (!order || typeof order !== 'object')
            return '读不出结算单';
        if (order.orderStatus !== 'PREVIEW')
            return `结算单状态是 ${order.orderStatus}`;
        const lines = order.lineOffers;
        if (!Array.isArray(lines) || lines.length !== 1)
            return `结算单里有 ${Array.isArray(lines) ? lines.length : 0} 件商品，应该只有这一件`;
        const line = lines[0];
        if (line?.offerId !== expected.offerId || line?.namespace !== expected.namespace)
            return '结算单里的商品或许可和要领的不一致';
        if (line.quantity !== 1)
            return `结算单数量是 ${line.quantity}`;
        if (!zero(line.totalPrice))
            return `结算单小计是 ${line.totalPrice}，不是 0`;
        if (!zero(order.totalPrice))
            return `结算单合计是 ${order.totalPrice}，不是 0`;
        const summary = order.purchaseOrderPriceSummary;
        if (!zero(order.paymentCurrencyAmount) || !zero(summary?.paymentAmount?.amount))
            return '结算单应付金额不是 0';
        if (!zero(summary?.purchasePrice?.totalPrice?.amount) || !zero(summary?.orderPrice?.amount))
            return '结算单价格汇总不是 0';
        if (!zero(order.redeemRewardAmount))
            return '结算单会扣 Epic 奖励';
        if (!Array.isArray(order.paymentItems) || order.paymentItems.length !== 0)
            return '结算单带有支付方式';
        if (order.canQuickPurchase !== true)
            return '结算单不能直接完成';
        for (const [key, value] of Object.entries(order))
            if (/reward|wallet|balance|credit/i.test(key) && typeof value === 'number' && value !== 0)
                return `结算单会扣除 ${key}`;
        return '';
    }

    // The submission itself: the previewed safe order, sent once, for 0, without rewards and without a payment method.
    function confirmProblem(body) {
        if (state.status === 'unsafe')
            return state.reason;
        if (state.submitted)
            return '重复提交';
        if (!state.order || orderProblem(state.order))
            return '结算单还没确认是 0 元';
        let payload;
        try { payload = JSON.parse(typeof body === 'string' ? body : ''); } catch { return '读不出提交内容'; }
        if (!payload || typeof payload !== 'object')
            return '读不出提交内容';
        if (payload.totalAmount !== 0)
            return `提交的金额是 ${payload.totalAmount}，不是 0`;
        if (payload.redeemRewardAmount !== 0)
            return '提交会扣 Epic 奖励';
        if (payload.storePaymentMethod !== false)
            return '提交会保存支付方式';
        for (const [key, value] of Object.entries(payload)) {
            if (/amount|price|reward|wallet|balance|credit/i.test(key) && typeof value === 'number' && value !== 0)
                return `提交内容的 ${key} 不是 0`;
            if (/payment/i.test(key) && key !== 'storePaymentMethod' && value !== null && value !== undefined && value !== '' &&
                value !== false && !(Array.isArray(value) && value.length === 0))
                return `提交内容带有支付信息（${key}）`;
        }
        return '';
    }

    function previewed(status, data) {
        if (status !== 200)
            return stop(`读取结算单失败（HTTP ${status}）`);
        state.order = data?.orderResponse ?? null;
        const problem = orderProblem(state.order);
        if (problem)
            return stop(problem);
        if (state.status === 'loading') {
            state.status = 'ready';
            state.readySince = Date.now();
        }
    }

    function confirmed(status, data) {
        state.confirm = status === 200 ? String(data?.orderResponse?.orderStatus ?? '没有状态') : `HTTP ${status}`;
        state.status = 'done';
    }

    // Requests the guard does not know are stopped too: an unknown purchase call is treated as unsafe.
    function check(url, body) {
        if (!url.startsWith(api))
            return '';
        const name = url.slice(api.length).split(/[?#]/)[0];
        if (!known.includes(name)) {
            stop(`结算页调用了不认识的接口 ${name}`);
            return state.reason;
        }
        if (name === 'order-preview' && state.status !== 'unsafe' && !state.submitted)
            Object.assign(state, { status: 'loading', order: null });
        if (name !== 'confirm-order')
            return '';
        const problem = confirmProblem(body);
        if (problem) {
            stop(problem);
            return problem;
        }
        state.submitted = true;
        state.status = 'confirming';
        return '';
    }

    const urls = new WeakMap();
    const open = XMLHttpRequest.prototype.open;
    const send = XMLHttpRequest.prototype.send;
    XMLHttpRequest.prototype.open = function (method, url, ...rest) {
        urls.set(this, new URL(url, location.href).href);
        return open.call(this, method, url, ...rest);
    };
    XMLHttpRequest.prototype.send = function (body) {
        const url = urls.get(this) ?? '';
        const problem = check(url, body);
        if (problem)
            throw new Error('Starrry stopped an unverified checkout: ' + problem);
        const read = handler => this.addEventListener('loadend', () => {
            let data = null;
            try { data = this.responseType === 'json' ? this.response : JSON.parse(this.responseText); } catch { }
            handler(this.status, data);
        }, { once: true });
        if (url === api + 'order-preview')
            read(previewed);
        else if (url === api + 'confirm-order')
            read(confirmed);
        return send.call(this, body);
    };
    const originalFetch = window.fetch;
    window.fetch = async function (input, init) {
        const url = new URL(input instanceof Request ? input.url : String(input), location.href).href;
        const body = init?.body ?? (input instanceof Request && url.startsWith(api) ? await input.clone().text() : undefined);
        const problem = check(url, body);
        if (problem)
            throw new TypeError('Starrry stopped an unverified checkout: ' + problem);
        const response = await originalFetch.call(this, input, init);
        if (url === api + 'order-preview' || url === api + 'confirm-order') {
            let data = null;
            try { data = await response.clone().json(); } catch { }
            (url === api + 'order-preview' ? previewed : confirmed)(response.status, data);
        }
        return response;
    };

    const shown = element => element.getClientRects().length > 0 &&
        element.checkVisibility({ opacityProperty: true, visibilityProperty: true });
    const text = element => (element?.innerText ?? element?.textContent ?? '').replace(/\s+/g, ' ').trim();
    const AGREEMENT = /terms|eula|end user licen[cs]e|licen[cs]e agreement|privacy|refund policy|条款|协议|许可|隐私/i;
    const NOT_AGREEMENT = /marketing|newsletter|e-?mail|offers|promotion|subscribe|save|remember|payment|card|wallet|reward|营销|订阅|保存|记住|支付|奖励|余额/i;
    const PAYING = /\bpay\b|place order|buy now|purchase|付款|支付|购买|下单/i;

    function label(field) {
        const id = field.id && document.querySelector(`label[for="${CSS.escape(field.id)}"]`);
        const named = (field.getAttribute('aria-labelledby') ?? '').split(/\s+/).filter(Boolean)
            .map(part => text(document.getElementById(part))).join(' ');
        return text(field.closest('label')) || text(id) || field.getAttribute('aria-label') || named || text(field.parentElement);
    }

    const isChecked = field => field.tagName === 'INPUT' ? field.checked : field.getAttribute('aria-checked') === 'true';

    function step() {
        if (state.status === 'ready' && !state.clicked) {
            const root = document.getElementById('purchase-app-root');
            const captcha = Array.from(document.querySelectorAll('iframe')).find(frame => shown(frame) &&
                frame.getBoundingClientRect().width > 40 && /captcha|talon|arkose/i.test(`${frame.src} ${frame.title}`));
            if (captcha)
                stop('需要人机验证');
            else if (root && location.hash.startsWith('#/free-checkout'))
                press(root);
            else if (Date.now() - state.readySince > 30000)
                stop('结算页没有进入免费结算');
        }
        else if (state.clicked && state.status !== 'unsafe' && state.status !== 'done') {
            const challenge = Array.from(document.querySelectorAll('iframe')).find(frame => shown(frame) &&
                frame.getBoundingClientRect().width > 40 && /captcha|talon|arkose/i.test(`${frame.src} ${frame.title}`));
            if (challenge && !state.submitted)
                stop('需要人机验证');
        }
        return { status: state.status, reason: state.reason, submitted: state.submitted, confirm: state.confirm, ticked: state.ticked };
    }

    // Every visible control has to be known: required agreements are ticked, anything else stops the checkout.
    function press(root) {
        const controls = Array.from(root.querySelectorAll(
            'input, select, textarea, [role="checkbox"], [role="radio"], [role="switch"], [role="combobox"], [role="textbox"], [contenteditable="true"]'))
            .filter(field => shown(field) && !(field.tagName === 'INPUT' && field.type === 'hidden'));
        for (const field of controls) {
            const box = field.tagName === 'INPUT' ? field.type === 'checkbox' : field.getAttribute('role') === 'checkbox';
            const name = label(field).slice(0, 80);
            if (!box)
                return stop(`结算页有不认识的输入项「${name || field.tagName.toLowerCase()}」`);
            if (!AGREEMENT.test(name) || NOT_AGREEMENT.test(name))
                return stop(`结算页有不认识的勾选项「${name}」`);
            if (!isChecked(field)) {
                field.click();
                if (!isChecked(field))
                    return stop(`没能勾选「${name}」`);
                state.ticked.push(name);
            }
        }
        const buttons = Array.from(root.querySelectorAll('button')).filter(shown);
        const paying = buttons.find(button => PAYING.test(text(button)));
        if (paying)
            return stop(`结算页有付款按钮「${text(paying).slice(0, 40)}」`);
        const add = buttons.filter(button => text(button).toLowerCase() === 'add to library');
        if (add.length !== 1 || add[0].disabled) {
            if (Date.now() - state.readySince > 30000)
                stop('结算页没有可以按的「Add to library」按钮');
            return;
        }
        state.clicked = true;
        state.status = 'clicked';
        add[0].click();
    }

    window.__starrryCheckout = { step };
})
