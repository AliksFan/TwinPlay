// This function reads only video cards in the official desktop homepage feed.
(scroll => {
    if (window.top !== window || location.href !== 'https://www.bilibili.com/') return null;
    if (/验证|访问受限|请求异常/.test(document.title)) return { Blocked: true };
    const feed = document.querySelector('#app .bili-feed4-layout');
    const cards = Array.from(feed?.querySelectorAll('.bili-video-card.is-rcmd') || []);
    if (scroll) {
        cards[cards.length - 1]?.scrollIntoView({ block: 'end', behavior: 'instant' });
        window.scrollBy(0, innerHeight);
        return null;
    }

    const works = [];
    for (const card of cards) {
        const title = card.querySelector('.bili-video-card__info--tit');
        const link = title?.querySelector('a[href]');
        if (!link || link.origin !== location.origin || link.username || link.password ||
            !/^\/video\/BV[A-Za-z0-9]{10}\/?$/.test(link.pathname)) continue;
        const parts = new URLSearchParams(link.search).getAll('p');
        if (parts.length > 1 || parts.length === 1 && !/^[1-9][0-9]*$/.test(parts[0])) continue;
        const image = card.querySelector('.bili-video-card__image img');
        works.push({ Url: link.origin + link.pathname + '?p=' + (parts[0] || '1'),
            Title: (title.getAttribute('title') || link.textContent || '').trim().slice(0, 160),
            CoverUrl: image?.currentSrc || image?.src || null });
    }
    return { FeedPresent: !!feed, Cards: works };
})
