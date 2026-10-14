(function () {
    const state = {
        active: false,
        lastPing: 0,
        idleExpires: 0,
        absoluteExpires: 0,
        timer: null,
        expiring: false,
        handlers: []
    };

    function element(id) { return document.getElementById(id); }

    function loginUrl() {
        const returnUrl = location.pathname + location.search;
        return new URL("login?returnUrl=" + encodeURIComponent(returnUrl), document.baseURI).href;
    }

    function expire() {
        if (state.expiring) return;
        state.expiring = true;
        const form = element("session-timeout-form");
        if (form) form.requestSubmit();
        else location.replace(loginUrl());
    }

    async function ping(force) {
        if (!state.active || state.expiring) return;
        const now = Date.now();
        if (!force && now - state.lastPing < 60000) return;
        state.lastPing = now;
        const form = element("session-activity-form");
        if (!form) return;
        try {
            const response = await fetch(form.action, {
                method: "POST",
                body: new FormData(form),
                credentials: "same-origin",
                cache: "no-store",
                redirect: "follow",
                headers: { "X-Requested-With": "XMLHttpRequest" }
            });
            if (!response.ok || response.redirected || !(response.headers.get("content-type") || "").includes("application/json")) {
                expire();
                return;
            }
            const session = await response.json();
            state.idleExpires = Date.parse(session.idleExpiresUtc);
            state.absoluteExpires = Date.parse(session.absoluteExpiresUtc);
            if (!Number.isFinite(state.idleExpires) || !Number.isFinite(state.absoluteExpires)) expire();
            check();
        } catch {
            // A transient disconnect is handled by Blazor's reconnect UI. Recheck when the tab is visible again.
        }
    }

    function formatRemaining(milliseconds) {
        const seconds = Math.max(0, Math.ceil(milliseconds / 1000));
        const minutes = Math.floor(seconds / 60);
        return `${minutes}:${String(seconds % 60).padStart(2, "0")}`;
    }

    function check() {
        if (!state.active || state.expiring || !state.idleExpires || !state.absoluteExpires) return;
        const now = Date.now();
        const idleRemaining = state.idleExpires - now;
        const absoluteRemaining = state.absoluteExpires - now;
        const remaining = Math.min(idleRemaining, absoluteRemaining);
        if (remaining <= 0) { expire(); return; }
        const modal = element("session-warning");
        if (!modal) return;
        const show = remaining <= 5 * 60 * 1000;
        modal.hidden = !show;
        if (!show) return;
        const absoluteIsSooner = absoluteRemaining <= idleRemaining;
        const reason = element("session-warning-reason");
        const countdown = element("session-warning-countdown");
        const continueButton = element("session-continue-button");
        if (reason) reason.textContent = absoluteIsSooner
            ? "登入時間即將達到 2 小時上限，無法再延長。"
            : "因長時間未操作，工作階段即將結束。";
        if (countdown) countdown.textContent = formatRemaining(remaining);
        if (continueButton) continueButton.hidden = absoluteIsSooner;
    }

    function add(target, name, handler, options) {
        target.addEventListener(name, handler, options);
        state.handlers.push(() => target.removeEventListener(name, handler, options));
    }

    window.reportSession = {
        start: function () {
            this.stop();
            state.active = true;
            state.expiring = false;
            const activity = () => ping(false);
            add(document, "click", activity, true);
            add(document, "keydown", activity, true);
            add(document, "submit", activity, true);
            add(document, "touchend", activity, true);
            add(document, "visibilitychange", () => { if (!document.hidden) { check(); ping(false); } }, true);
            const continueButton = element("session-continue-button");
            if (continueButton) add(continueButton, "click", () => ping(true), false);
            const logoutButton = element("session-warning-logout");
            if (logoutButton) add(logoutButton, "click", () => element("session-logout-form")?.requestSubmit(), false);
            state.timer = window.setInterval(check, 1000);
            ping(true);
        },
        stop: function () {
            state.active = false;
            if (state.timer) window.clearInterval(state.timer);
            state.timer = null;
            for (const remove of state.handlers.splice(0)) remove();
            const modal = element("session-warning");
            if (modal) modal.hidden = true;
        }
    };
})();
