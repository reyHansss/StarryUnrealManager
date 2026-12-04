(function (path) {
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
})
