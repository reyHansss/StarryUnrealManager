(function (path, title, clickUntil) {
    const origin = 'https://www.fab.com';
    const matches = url => url && url.origin === origin && !url.username && !url.password &&
        url.pathname === path && url.search === '?lang=en' && !url.hash;
    const text = el => el?.innerText?.trim().replace(/\s+/g, ' ') ?? '';
    const shown = el => !!el?.getClientRects().length && !el.closest('[aria-hidden="true"], [inert]') &&
        el.checkVisibility({ opacityProperty: true, visibilityProperty: true });
    const one = (root, selector, where = shown) => {
        const found = Array.from(root.querySelectorAll(selector)).filter(where);
        return found.length === 1 ? found[0] : null;
    };
    const canonical = one(document.head, 'link[rel="canonical"]', () => true);
    if (window !== window.top || !matches(location) || !canonical || !matches(new URL(canonical.href)))
        return null;

    if (path === '/limited-time-free') {
        // shortcut: these selectors match the published Fab layout, recheck the DOM if Fab changes it.
        const heading = one(document, 'main .fabkit-Container-root > h2[as="h1"].fabkit-Heading--xl',
            el => shown(el) && text(el).startsWith('Limited-Time Free (Until '));
        const region = heading && one(heading.parentElement, ':scope > .oeSuy4_9.vL3jJySf');
        if (!region || !region.children.length || region.children.length > 32)
            return null;
        const items = [];
        for (const card of region.children) {
            const link = card.matches('.fabkit-Stack-root.nTa5u2sc') &&
                one(card, 'a.fabkit-Text--bold[aria-label][href^="/listings/"]');
            if (!link || !/^\/listings\/[a-f\d]{8}(?:-[a-f\d]{4}){3}-[a-f\d]{12}$/i.test(link.getAttribute('href')) ||
                link.origin !== origin || !text(link) || text(link).length > 240)
                return null;
            items.push({ path: link.pathname, name: text(link) });
        }
        return { heading: text(heading), items };
    }

    if (Array.from(document.querySelectorAll('dialog[open], [role="dialog"], [aria-modal="true"], ' +
        'iframe[title*="captcha" i], iframe[src^="https://challenges.cloudflare.com/"]')).some(shown))
        return 'Blocked';
    const sidebar = one(document, 'main aside.uOXrHl_o > .fabkit-Surface-root.HWU4pjGN');
    const product = sidebar && one(sidebar, ':scope > .ny_JIXbd:first-child h1.fabkit-Heading-root');
    const panel = sidebar && one(sidebar, ':scope > .fabkit-Surface-root.ny_JIXbd:nth-child(2)');
    if (!panel || text(product) !== title)
        return null;

    // The signed-out listing renders a sign-in form next to the protected action, also on narrow screens.
    if (panel.querySelector('form[action="/social/login/epic/"]') ||
        one(document, 'nav button.fabkit-Avatar-root[aria-label="Sign in"]'))
        return 'SignedOut';

    const label = button => text(button.querySelector(':scope > .fabkit-Button-label'));
    const buttons = Array.from(panel.querySelectorAll('button.fabkit-Button-root')).filter(shown);
    const add = buttons.filter(button => label(button) === 'Add to My Library');
    const buy = buttons.filter(button => label(button) === 'Buy now' || label(button) === 'Add to cart');
    if (Array.from(panel.querySelectorAll('.fabkit-Typography-root, .fabkit-Badge-label'))
        .some(el => shown(el) && text(el) === 'Saved in My Library'))
        return add.length || buy.length ? null : 'Owned';
    if (add.length > 1 || (add.length && buy.length))
        return null;

    const license = panel.querySelector('#license-select');
    if (add.length) {
        const free = one(panel, ':scope > h2.fabkit-Heading-root', el => shown(el) && text(el) === 'Free');
        if (license)
            return 'ChooseLicense';
        const button = add[0];
        if (!free || button.type !== 'button' || button.matches(':disabled, [aria-disabled="true"]'))
            return null;
        if (Number.isFinite(clickUntil) && Date.now() < clickUntil) {
            const r = button.getBoundingClientRect();
            const hit = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
            if (!button.contains(hit))
                return 'Blocked';
            button.click();
            return 'Submitted';
        }
        return 'DirectFree';
    }

    if (buy.filter(button => label(button) === 'Buy now').length !== 1 || !license)
        return null;
    const price = text(one(license, '.fabkit-Text--lg.Izys96b3:not(del)'));
    const discount = one(license, '.fabkit-Badge-label', el => shown(el) && text(el) === '-100%');
    if (discount && ['Free*', '$0.00', 'US$0.00'].includes(price) && one(license, 'del'))
        return 'Discount';
    return /^(?:[A-Z]{2,3}\s*)?\p{Sc}\s*[\d.,]+$/u.test(price) && /[1-9]/.test(price) ? 'Paid' : null;
})
