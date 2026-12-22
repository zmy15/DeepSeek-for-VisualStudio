// 用户消息定位条：页面左侧竖向刻度条，每条用户消息对应一个刻度；
// 悬停刻度显示该消息的摘要预览卡，点击刻度平滑滚动到对应消息并短暂高亮。
// 由 Services\ChatHtmlService.Js.cs 的 BuildUserMessageRailJs() 注入；样式见 dark.css / light.css。
(function () {
    var RAIL_ID = 'user-msg-rail';
    var PREVIEW_ID = 'user-msg-preview';
    var FLASH_CLASS = 'user-msg-flash';
    var PREVIEW_MAX_TITLE = 40;
    var PREVIEW_MAX_BODY = 120;

    var rail = null;
    var preview = null;
    var previewTitle = null;
    var previewBody = null;
    var ticks = [];
    var rebuildTimer = null;
    var scrollScheduled = false;
    var lastSignature = '';

    function truncate(text, limit) {
        if (text.length <= limit) return text;
        return text.substring(0, limit) + '\u2026';
    }

    // 从消息 DOM 里提取摘要：首行为标题，其余行为正文预览（均做截断）
    function extractExcerpt(el) {
        var content = el.querySelector('.msg-content');
        var raw = (content ? content.textContent : el.textContent) || '';
        var parts = raw.split(/\r?\n/);
        var lines = [];
        for (var i = 0; i < parts.length; i++) {
            var line = parts[i].replace(/\s+/g, ' ').trim();
            if (line.length > 0) lines.push(line);
        }
        if (lines.length === 0) return { title: '', body: '' };

        var title = truncate(lines[0], PREVIEW_MAX_TITLE);
        var body = lines.slice(1).join(' ');
        if (body) body = truncate(body, PREVIEW_MAX_BODY);
        return { title: title, body: body };
    }

    function hidePreview() {
        if (preview) preview.classList.remove('visible');
    }

    function markActive(index) {
        for (var i = 0; i < ticks.length; i++) {
            if (i === index) ticks[i].tick.classList.add('active');
            else ticks[i].tick.classList.remove('active');
        }
    }

    function showPreview(index) {
        var entry = ticks[index];
        if (!entry || !preview) return;

        var excerpt = extractExcerpt(entry.el);
        if (previewTitle) previewTitle.textContent = excerpt.title;
        if (previewBody) {
            previewBody.textContent = excerpt.body;
            previewBody.style.display = excerpt.body ? 'block' : 'none';
        }

        preview.classList.add('visible');

        // 先显形再测尺寸，才能把卡片夹回视口内（靠右或靠下时自动翻转/上移）
        var rect = entry.tick.getBoundingClientRect();
        var width = preview.offsetWidth || 260;
        var height = preview.offsetHeight || 48;
        var left = rect.right + 10;
        if (left + width > window.innerWidth - 8) left = Math.max(8, rect.left - width - 10);
        var top = rect.top - 6;
        if (top + height > window.innerHeight - 8) top = window.innerHeight - height - 8;
        if (top < 8) top = 8;

        preview.style.left = left + 'px';
        preview.style.top = top + 'px';

        markActive(index);
    }

    function jumpToMessage(el) {
        hidePreview();
        el.scrollIntoView({ behavior: 'smooth', block: 'start' });

        // 先移除再强制回流，保证连续点同一条消息时高亮动画能重播
        el.classList.remove(FLASH_CLASS);
        void el.offsetWidth;
        el.classList.add(FLASH_CLASS);
        setTimeout(function () { el.classList.remove(FLASH_CLASS); }, 1200);
    }

    function bindTick(tick, index, el) {
        tick.addEventListener('mouseenter', function () { showPreview(index); });
        tick.addEventListener('mouseleave', hidePreview);
        tick.addEventListener('focus', function () { showPreview(index); });
        tick.addEventListener('blur', hidePreview);
        tick.addEventListener('click', function () { jumpToMessage(el); });
    }

    // 依据滚动位置标出当前所处的用户消息刻度
    function updateActive() {
        if (!ticks.length) return;

        var scrollTop = window.scrollY || 0;
        var offset = scrollTop + window.innerHeight * 0.3;
        var idx = 0;
        for (var i = 0; i < ticks.length; i++) {
            var top = ticks[i].el.getBoundingClientRect().top + scrollTop;
            if (top <= offset) idx = i;
        }
        markActive(idx);
    }

    function rebuild() {
        var container = document.getElementById('chat-container');
        if (!container || !rail) return;

        var msgs = container.querySelectorAll('.msg-wrapper.user');
        var scrollTop = window.scrollY || 0;
        var docHeight = Math.max(document.body.scrollHeight, 1);

        // 条数与文档高度都没变就不重建，避免流式追加时频繁重建打断悬停
        var signature = msgs.length + '|' + docHeight;
        if (signature === lastSignature) {
            updateActive();
            return;
        }
        lastSignature = signature;

        while (rail.firstChild) rail.removeChild(rail.firstChild);
        ticks = [];

        if (!msgs.length) {
            rail.classList.remove('visible');
            hidePreview();
            return;
        }

        for (var i = 0; i < msgs.length; i++) {
            var el = msgs[i];
            var absoluteTop = el.getBoundingClientRect().top + scrollTop;

            // 用百分比定位：条高即视口高度，窗口缩放后无需重算也能保持比例
            var ratio = absoluteTop / docHeight;
            if (ratio < 0) ratio = 0;
            if (ratio > 1) ratio = 1;

            var tick = document.createElement('button');
            tick.type = 'button';
            tick.className = 'user-msg-tick';
            tick.style.top = (ratio * 100) + '%';
            bindTick(tick, i, el);

            rail.appendChild(tick);
            ticks.push({ tick: tick, el: el });
        }

        rail.classList.add('visible');
        updateActive();
    }

    function scheduleRebuild() {
        if (rebuildTimer) return;
        rebuildTimer = setTimeout(function () {
            rebuildTimer = null;
            rebuild();
        }, 120);
    }

    function onScroll() {
        if (scrollScheduled) return;
        scrollScheduled = true;
        window.requestAnimationFrame(function () {
            scrollScheduled = false;
            updateActive();
        });
    }

    function ensureElements() {
        rail = document.getElementById(RAIL_ID);
        if (!rail) {
            rail = document.createElement('div');
            rail.id = RAIL_ID;
            rail.className = 'user-msg-rail';
            rail.setAttribute('role', 'navigation');
            rail.setAttribute('aria-label', 'My messages');
            document.body.appendChild(rail);
        }

        preview = document.getElementById(PREVIEW_ID);
        if (!preview) {
            preview = document.createElement('div');
            preview.id = PREVIEW_ID;
            preview.className = 'user-msg-preview';
            previewTitle = document.createElement('div');
            previewTitle.className = 'user-msg-preview-title';
            previewBody = document.createElement('div');
            previewBody.className = 'user-msg-preview-body';
            preview.appendChild(previewTitle);
            preview.appendChild(previewBody);
            document.body.appendChild(preview);
        } else {
            previewTitle = preview.querySelector('.user-msg-preview-title');
            previewBody = preview.querySelector('.user-msg-preview-body');
        }
    }

    function init() {
        if (!document.body) return;

        ensureElements();

        var container = document.getElementById('chat-container');
        if (container && typeof MutationObserver !== 'undefined') {
            // 流式追加（append-message.js）与整页重建都在容器内变化：统一防抖后重算刻度
            var observer = new MutationObserver(scheduleRebuild);
            observer.observe(container, { childList: true, subtree: true });
        }

        window.addEventListener('resize', scheduleRebuild);
        window.addEventListener('scroll', onScroll, { passive: true });

        rebuild();
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();
