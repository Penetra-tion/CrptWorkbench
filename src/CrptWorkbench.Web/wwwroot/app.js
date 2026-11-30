(function () {
    const themeKey = "crpt-workbench-theme";
    const sidebarKey = "crpt-workbench-sidebar-collapsed";

    function preferredTheme() {
        const saved = localStorage.getItem(themeKey);
        if (saved === "light" || saved === "dark") return saved;
        return window.matchMedia?.("(prefers-color-scheme: light)").matches ? "light" : "dark";
    }

    function applyTheme(theme) {
        document.documentElement.dataset.theme = theme;
        document.documentElement.style.colorScheme = theme;
    }

    const initialTheme = preferredTheme();
    applyTheme(initialTheme);
    document.documentElement.classList.toggle("sidebar-initially-collapsed", localStorage.getItem(sidebarKey) === "true");

    const visibilityListeners = new Map();
    let nextVisibilityListener = 0;
    const jobSessionKey = "crpt-workbench-job-session-v1";
    const tabIdentityKey = "crpt-workbench-tab-identity-v1";
    const comparisonKey = "crpt-workbench-comparison-session-v1:";
    let jobSessionRead;
    let tabChannel;
    // sessionStorage is copied by Duplicate Tab and window.open. An already live
    // document claims its identity so the new tab starts its own job list.
    async function readJobSession() {
        if (!jobSessionRead) jobSessionRead = (async () => {
            let identity = sessionStorage.getItem(tabIdentityKey) || crypto.randomUUID();
            const instance = crypto.randomUUID();
            sessionStorage.setItem(tabIdentityKey, identity);
            let copied = false;
            tabChannel = new BroadcastChannel("crpt-workbench-job-tabs-v1");
            tabChannel.onmessage = function (event) {
                const message = event.data;
                if (message?.identity !== identity || message.instance === instance) return;
                if (message.type === "probe") tabChannel.postMessage({ type: "claimed", identity, instance, target: message.instance });
                else if (message.type === "claimed" && message.target === instance) copied = true;
            };
            tabChannel.postMessage({ type: "probe", identity, instance });
            await new Promise(resolve => setTimeout(resolve, 150));
            if (copied) {
                identity = crypto.randomUUID();
                sessionStorage.setItem(tabIdentityKey, identity);
                sessionStorage.removeItem(jobSessionKey);
                Object.keys(sessionStorage).filter(key => key.startsWith(comparisonKey)).forEach(key => sessionStorage.removeItem(key));
            }
        })();
        await jobSessionRead;
        return sessionStorage.getItem(jobSessionKey);
    }
    window.addEventListener("pagehide", () => { tabChannel?.close(); tabChannel = null; jobSessionRead = null; });

    window.crptWorkbench = {
        comparisonSession: {
            read: async function (scope) {
                await readJobSession();
                return { tabId: sessionStorage.getItem(tabIdentityKey), jobId: sessionStorage.getItem(comparisonKey + scope) };
            },
            write: function (scope, id) {
                if (id) sessionStorage.setItem(comparisonKey + scope, id);
                else sessionStorage.removeItem(comparisonKey + scope);
            }
        },
        trackComparisonText: function (id, receiver) {
            const element = document.getElementById(id);
            if (!element || element.comparisonTracked) return;
            element.comparisonTracked = true;
            element.addEventListener("input", () => receiver.invokeMethodAsync("ComparisonTextChanged").catch(() => {}));
        },
        jobSession: {
            read: readJobSession,
            write: function (value) { sessionStorage.setItem(jobSessionKey, value); }
        },
        getAppearance: function () {
            return {
                theme: document.documentElement.dataset.theme || initialTheme,
                sidebarCollapsed: localStorage.getItem(sidebarKey) === "true"
            };
        },
        toggleTheme: function () {
            const next = document.documentElement.dataset.theme === "dark" ? "light" : "dark";
            localStorage.setItem(themeKey, next);
            applyTheme(next);
            return next;
        },
        saveSidebar: function (collapsed) {
            localStorage.setItem(sidebarKey, collapsed ? "true" : "false");
            document.documentElement.classList.toggle("sidebar-initially-collapsed", collapsed);
        },
        getLocalFlag: function (key) {
            return localStorage.getItem(key) === "true";
        },
        setLocalFlag: function (key, value) {
            localStorage.setItem(key, value ? "true" : "false");
        },
        onVisible: function (receiver) {
            const id = ++nextVisibilityListener;
            const listener = () => {
                if (!document.hidden) receiver.invokeMethodAsync("RefreshVisibleBulkJobs").catch(() => {});
            };
            visibilityListeners.set(id, listener);
            document.addEventListener("visibilitychange", listener);
            return id;
        },
        removeVisibilityListener: function (id) {
            const listener = visibilityListeners.get(id);
            if (listener) document.removeEventListener("visibilitychange", listener);
            visibilityListeners.delete(id);
        },
        readText: function (id) {
            return new Blob([document.getElementById(id).value], { type: "text/plain;charset=utf-8" });
        },
        textIsEmpty: function (id) { return document.getElementById(id).value.length === 0; },
        copyText: async function (value) {
            await navigator.clipboard.writeText(value || "");
        },
        downloadText: function (name, value) {
            const url = URL.createObjectURL(new Blob(["\uFEFF", value], { type: "text/plain;charset=utf-8" }));
            const link = document.createElement("a");
            link.href = url;
            link.download = name;
            document.body.appendChild(link);
            link.click();
            link.remove();
            setTimeout(() => URL.revokeObjectURL(url), 1000);
        }
    };
})();
