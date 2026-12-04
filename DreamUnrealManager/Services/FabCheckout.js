(function (expected) {
    // Runs before Fab's checkout page (AddScriptToExecuteOnDocumentCreated) and only in that page. It watches the page's
    // requests to Epic's payment service and checks the free checkout page before pressing Add to library.
    if (window !== window.top || location.origin !== 'https://www.fab.com' || location.pathname !== '/payment/web/purchase')
        return;
    const api = 'https://payment-website-pci.ol.epicgames.com/v2/purchase/';
    const previews = ['initial-preview', 'redo-initial-preview', 'order-preview'];
    const readMethods = ['GET', 'HEAD', 'OPTIONS'];
    // Epic estimates the reward on this endpoint. It does not redeem one.
    const estimateReward = 'get-earn-reward';
    const billingMessage = '结算页要求填写账单地址，请在网页里完成一次';
    const orderSent = window.sessionStorage?.getItem('starrryCheckoutSubmitted') === '1';
    const state = { status: orderSent ? 'confirming' : 'loading', reason: '', order: null, freeCheckout: false, offerTitle: expected.title, submitted: orderSent, confirm: '', clicked: false, readySince: 0 };
    const requests = new Set();
    let previewSequence = 0;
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
        if (state.freeCheckout ? !state.clicked : orderProblem(state.order))
            return '结算单还没确认是 0 元';
        let payload;
        try { payload = JSON.parse(typeof body === 'string' ? body : ''); } catch { return '读不出提交内容'; }
        if (!payload || typeof payload !== 'object')
            return '读不出提交内容';
        // Epic omits totalAmount when the verified free checkout skips the preview.
        if (payload.totalAmount !== 0 && !(state.freeCheckout && payload.totalAmount === undefined))
            return `提交的金额是 ${payload.totalAmount}，不是 0`;
        if (payload.redeemRewardAmount !== 0)
            return '提交会扣 Epic 奖励';
        if (payload.storePaymentMethod !== false)
            return '提交会保存支付方式';
        for (const [key, value] of Object.entries(payload)) {
            if (/amount|price|reward|wallet|balance|credit/i.test(key) && typeof value === 'number' && value !== 0)
                return `提交内容的 ${key} 不是 0`;
            if (/payment|billingAccount|gatewayType|includeAccountBalance/i.test(key) && key !== 'storePaymentMethod' &&
                value !== null && value !== undefined && value !== '' &&
                value !== false && !(Array.isArray(value) && value.length === 0))
                return `提交内容带有支付信息（${key}）`;
        }
        return '';
    }

    function initialized(status, data) {
        if (status !== 200 || state.status !== 'loading' || previewSequence !== 0 ||
            data?.purchasePricing?.isTotalPriceZero !== true || data.isSubscription || data.blockPurchaseInfo?.block)
            return;
        const line = data.lineOffers?.[0];
        const offers = Object.values(data.offers ?? {});
        const offer = offers[0];
        if (data.lineOffers?.length !== 1 || line?.offerId !== expected.offerId || line.namespace !== expected.namespace ||
            line.quantity !== 1 || offers.length !== 1 || offer?.id !== expected.offerId || offer.namespace !== expected.namespace)
            return;
        const offerTitle = typeof offer.title === 'string' ? offer.title : expected.title;
        Object.assign(state, { status: 'ready', freeCheckout: true, offerTitle, readySince: Date.now() });
    }

    function previewed(status, data, sequence) {
        if (sequence !== previewSequence || state.submitted || state.status === 'unsafe')
            return;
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

    function check(name, method, body) {
        if (name === null || (name === 'initialize' && (method === 'GET' || method === 'POST')) ||
            (method === 'POST' && name === estimateReward))
            return '';
        if (method === 'POST' && previews.includes(name)) {
            if (state.status !== 'unsafe' && !state.submitted)
                Object.assign(state, { status: 'loading', order: null, freeCheckout: false });
            return '';
        }
        if (name === 'confirm-order' && method === 'POST') {
            const problem = confirmProblem(body);
            if (problem) {
                stop(problem);
                return problem;
            }
            window.sessionStorage?.setItem('starrryCheckoutSubmitted', '1');
            state.submitted = true;
            state.status = 'confirming';
            return '';
        }
        const request = `${method} /v2/purchase/${name}`;
        if (requests.size < 24)
            requests.add(request.slice(0, 200));
        if (readMethods.includes(method) && name !== 'confirm-order')
            return '';
        stop(name.startsWith('address/') ? billingMessage : `结算页调用了不认识的写入接口 ${request}`);
        return state.reason;
    }

    function purchasePath(url) {
        return url.startsWith(api) ? url.slice(api.length).split(/[?#]/)[0] : null;
    }

    function responseHandler(name, method) {
        if (name === 'initialize' && (method === 'GET' || method === 'POST'))
            return initialized;
        if (method !== 'POST')
            return null;
        if (previews.includes(name)) {
            const sequence = ++previewSequence;
            return (status, data) => previewed(status, data, sequence);
        }
        return name === 'confirm-order' ? confirmed : null;
    }

    const requestsByXhr = new WeakMap();
    const open = XMLHttpRequest.prototype.open;
    const send = XMLHttpRequest.prototype.send;
    XMLHttpRequest.prototype.open = function (method, url, ...rest) {
        const result = open.call(this, method, url, ...rest);
        requestsByXhr.set(this, { name: purchasePath(new URL(url, location.href).href), method: String(method).toUpperCase() });
        return result;
    };
    XMLHttpRequest.prototype.send = function (body) {
        const { name, method } = requestsByXhr.get(this) ?? { name: null };
        const problem = check(name, method, body);
        if (problem)
            throw new Error('Starrry stopped an unverified checkout: ' + problem);
        const handler = responseHandler(name, method);
        if (handler)
            this.addEventListener('loadend', () => {
                let data = null;
                try { data = this.responseType === 'json' ? this.response : JSON.parse(this.responseText); } catch { }
                handler(this.status, data);
            }, { once: true });
        return send.call(this, body);
    };
    const originalFetch = window.fetch;
    window.fetch = async function (input, init) {
        const isRequest = input instanceof Request;
        const name = purchasePath(new URL(isRequest ? input.url : String(input), location.href).href);
        const method = String(init?.method ?? (isRequest ? input.method : 'GET')).toUpperCase();
        let body = init?.body;
        if (name === 'confirm-order' && method === 'POST' && body == null && isRequest)
            body = await input.clone().text();
        const problem = check(name, method, body);
        if (problem)
            throw new TypeError('Starrry stopped an unverified checkout: ' + problem);
        const handler = responseHandler(name, method);
        const response = await originalFetch.call(this, input, init);
        if (handler) {
            let data = null;
            try { data = await response.clone().json(); } catch { }
            handler(response.status, data);
        }
        return response;
    };

    const shown = element => element.getClientRects().length > 0 &&
        element.checkVisibility({ opacityProperty: true, visibilityProperty: true });
    const normalize = value => value.replace(/\s+/g, ' ').trim();
    const text = element => normalize(element?.innerText ?? element?.textContent ?? '');
    const SECURITY = /security check|verify you are human|confirm you are human|安全检查|人机验证/i;
    const BILLING_REQUIRED = /(?:enter|add|provide|confirm) (?:your )?(?:billing (?:address|location)|postal code)|填写账单地址|请输入邮政编码/i;
    const BILLING_FIELD = /billing[-_ ](?:address|location)|(?:postal|zip)[-_ ]?code|street address|账单地址|邮政编码/i;
    const ZERO_PRICE = /^(?:(?:[A-Z]{1,3}\s*)?\p{Sc}|[A-Z]{3})\s*0(?:[.,]0+)?$|^0(?:[.,]0+)?\s*(?:\p{Sc}|[A-Z]{3})$/u;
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
        const root = document.getElementById('purchase-app-root');
        const challenge = state.status !== 'unsafe' && state.status !== 'done' && !state.submitted && (
            SECURITY.test(text(document.body)) || Array.from(document.querySelectorAll('iframe')).some(frame =>
                shown(frame) && frame.getBoundingClientRect().width > 40 && /captcha|talon|arkose|challenge/i.test(frame.src + ' ' + frame.title)));
        if (challenge) {
            state.readySince = Date.now();
        } else if (!state.submitted && state.status !== 'unsafe' && BILLING_REQUIRED.test(text(root))) {
            stop(billingMessage);
        } else if (state.status === 'ready' && !state.clicked) {
            if (root && /^#\/free-checkout(?:[/?]|$)/.test(location.hash))
                press(root);
            else if (Date.now() - state.readySince > 30000)
                stop('结算页没有进入免费结算');
        }
        const observedRequests = [...requests];
        requests.clear();
        return { status: state.status, reason: state.reason, submitted: state.submitted, confirm: state.confirm, challenge, requests: observedRequests };
    }

    function showsFreeOrder(root) {
        const title = normalize(state.offerTitle ?? '');
        if (!title)
            return false;
        return Array.from(root.querySelectorAll('span, p, div, h1, h2, h3')).some(element => {
            const price = element.nextElementSibling;
            return !element.childElementCount && text(element) === title && shown(element) &&
                price && ZERO_PRICE.test(text(price)) && shown(price);
        });
    }

    // Every visible control has to be known: required agreements are ticked, anything else stops the checkout.
    function press(root) {
        const controls = Array.from(root.querySelectorAll(
            'input, select, textarea, [role="checkbox"], [role="radio"], [role="switch"], [role="combobox"], [role="textbox"], [contenteditable="true"]'))
            .filter(field => shown(field) && !(field.tagName === 'INPUT' && field.type === 'hidden'));
        for (const field of controls) {
            const box = field.tagName === 'INPUT' ? field.type === 'checkbox' : field.getAttribute('role') === 'checkbox';
            const name = label(field).slice(0, 80);
            if (!box && (BILLING_FIELD.test(name) || BILLING_FIELD.test(field.getAttribute('data-test-id') ?? '') ||
                /(?:^|\s)(?:billing|postal-code|street-address|address-line[123])(?:\s|$)/i.test(field.autocomplete ?? '')))
                return stop(billingMessage);
            if (!box)
                return stop(`结算页有不认识的输入项「${name || field.tagName.toLowerCase()}」`);
            if (!AGREEMENT.test(name) || NOT_AGREEMENT.test(name))
                return stop(`结算页有不认识的勾选项「${name}」`);
            if (!isChecked(field)) {
                field.click();
                if (!isChecked(field))
                    return stop(`没能勾选「${name}」`);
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
        if (!showsFreeOrder(root)) {
            if (Date.now() - state.readySince > 30000)
                stop('结算页没有显示可核对的商品和 0 元价格');
            return;
        }
        state.clicked = true;
        state.status = 'clicked';
        add[0].click();
    }

    window.__starrryCheckout = { step };
})
