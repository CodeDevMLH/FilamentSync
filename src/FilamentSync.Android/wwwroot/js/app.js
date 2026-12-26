window.bambuman = {
    // Where the page was before a read brought the edit card up, to go back there once it closes.
    scrollBeforeEdit: null,

    // Focus a freshly read spool's weight field with its value selected, then bring its card — and the message about
    // the read above it — to the top of the screen: the keyboard that opens next shrinks the web view and would
    // otherwise cover most of the card.
    focusSpoolEdit: function (input) {
        if (!input) return;

        // Only the first read of a run of reads remembers the position; the card is already up for the next ones.
        if (!document.body.classList.contains("editing")) window.bambuman.scrollBeforeEdit = window.scrollY;

        // Leave room below the card so it can scroll all the way up, whatever follows it on the page.
        document.body.classList.add("editing");

        input.focus({ preventScroll: true });
        if (typeof input.select === "function") input.select();

        const card = input.closest(".card") || input;

        // The success / error / info banners sit right above the card; include them so the outcome stays in view.
        const target = () => {
            let element = card;

            while (element.previousElementSibling && element.previousElementSibling.classList.contains("banner")) element = element.previousElementSibling;

            return element;
        };

        const scroll = () => target().scrollIntoView({ block: "start", behavior: "smooth" });

        scroll();

        // Again once the keyboard has opened and the view has been resized, and once more for a message that arrives
        // after the card.
        setTimeout(scroll, 400);
        setTimeout(scroll, 900);
    },

    // The edit card closed (save or cancel): drop the keyboard and go back to where the page was before the read.
    blur: function () {
        document.body.classList.remove("editing");

        if (document.activeElement && typeof document.activeElement.blur === "function") document.activeElement.blur();

        const top = window.bambuman.scrollBeforeEdit;
        window.bambuman.scrollBeforeEdit = null;

        if (top === null) return;

        window.scrollTo({ top: top });

        // Again once the keyboard has closed and the view has its full height back.
        setTimeout(() => window.scrollTo({ top: top }), 350);
    },

    clearEditing: function () {
        document.body.classList.remove("editing");
    },

    // Interactive 2D Saturation/Value color pad with smooth touch & mouse dragging.
    initColorPad: function (pad, dotNetRef) {
        if (!pad || pad._colorPadBound) return;
        pad._colorPadBound = true;

        const update = (clientX, clientY) => {
            const rect = pad.getBoundingClientRect();
            if (!rect.width || !rect.height) return;
            const s = Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
            const v = Math.max(0, Math.min(1, 1 - (clientY - rect.top) / rect.height));
            dotNetRef.invokeMethodAsync("OnPadPointer", s, v);
        };

        pad.addEventListener("pointerdown", (e) => {
            e.preventDefault();
            try { pad.setPointerCapture(e.pointerId); } catch {}
            update(e.clientX, e.clientY);
        });

        pad.addEventListener("pointermove", (e) => {
            if (e.buttons === 0 && e.pointerType === "mouse") return;
            if (!pad.hasPointerCapture || pad.hasPointerCapture(e.pointerId) || e.buttons > 0) {
                update(e.clientX, e.clientY);
            }
        });
    },

    _ptrCleanup: null,

    // Smooth touch Pull-to-Refresh bound to the <main class="content"> scroll container.
    initPullToRefresh: function (indicatorEl, dotNetRef) {
        window.bambuman.disposePullToRefresh();
        if (!indicatorEl || !dotNetRef) return;

        const container = indicatorEl.closest(".content") || document.querySelector(".content");
        if (!container) return;

        const iconEl = indicatorEl.querySelector(".ptr-icon");
        const textEl = indicatorEl.querySelector(".ptr-text");
        const threshold = 54;
        let tracking = false;
        let pulling = false;
        let refreshing = false;
        let startX = 0;
        let startY = 0;
        let currentDist = 0;

        const setVisual = (dist, isReady, isRefreshing) => {
            indicatorEl.style.height = dist + "px";
            indicatorEl.style.opacity = isRefreshing ? "1" : String(Math.min(1, dist / 38));
            indicatorEl.classList.toggle("ready", isReady);
            indicatorEl.classList.toggle("refreshing", isRefreshing);
            if (iconEl && !isRefreshing) {
                iconEl.style.transform = "rotate(" + Math.round(dist * 4.5) + "deg)";
            } else if (iconEl) {
                iconEl.style.transform = "";
            }
            if (textEl) {
                textEl.textContent = isRefreshing
                    ? (indicatorEl.dataset.refreshing || "")
                    : isReady
                        ? (indicatorEl.dataset.release || "")
                        : (indicatorEl.dataset.pull || "");
            }
        };

        const collapse = () => {
            indicatorEl.classList.remove("dragging");
            currentDist = 0;
            setVisual(0, false, false);
        };

        const onTouchStart = (e) => {
            if (refreshing || e.touches.length !== 1) return;
            if (container.scrollTop > 1) return;
            if (e.target && e.target.closest && e.target.closest(".color-modal-backdrop, .select-backdrop")) return;

            tracking = true;
            pulling = false;
            currentDist = 0;
            startX = e.touches[0].clientX;
            startY = e.touches[0].clientY;
        };

        const onTouchMove = (e) => {
            if (!tracking || refreshing || e.touches.length !== 1) return;

            const dx = e.touches[0].clientX - startX;
            const dy = e.touches[0].clientY - startY;

            if (!pulling) {
                if (Math.abs(dx) > Math.abs(dy) && Math.abs(dx) > 6) {
                    tracking = false;
                    return;
                }
                if (dy <= 6 || container.scrollTop > 1) return;
                pulling = true;
                indicatorEl.classList.add("dragging");
            }

            if (dy <= 0) {
                currentDist = 0;
                setVisual(0, false, false);
                return;
            }

            e.preventDefault();
            currentDist = Math.min(82, Math.pow(dy, 0.82) * 1.45);
            setVisual(currentDist, currentDist >= threshold, false);
        };

        const onTouchEnd = async () => {
            if (!tracking) return;
            tracking = false;

            if (!pulling) return;
            pulling = false;
            indicatorEl.classList.remove("dragging");

            if (currentDist >= threshold && !refreshing) {
                refreshing = true;
                setVisual(52, true, true);
                try {
                    await dotNetRef.invokeMethodAsync("OnPullRefreshAsync");
                } catch {
                    // Page may have navigated away while refreshing.
                } finally {
                    refreshing = false;
                    collapse();
                }
            } else {
                collapse();
            }
        };

        container.addEventListener("touchstart", onTouchStart, { passive: true });
        container.addEventListener("touchmove", onTouchMove, { passive: false });
        container.addEventListener("touchend", onTouchEnd, { passive: true });
        container.addEventListener("touchcancel", onTouchEnd, { passive: true });

        window.bambuman._ptrCleanup = () => {
            container.removeEventListener("touchstart", onTouchStart);
            container.removeEventListener("touchmove", onTouchMove);
            container.removeEventListener("touchend", onTouchEnd);
            container.removeEventListener("touchcancel", onTouchEnd);
        };
    },

    disposePullToRefresh: function () {
        if (typeof window.bambuman._ptrCleanup === "function") {
            window.bambuman._ptrCleanup();
            window.bambuman._ptrCleanup = null;
        }
    }
};

// Tapping into a form field selects its value, so typing replaces it instead of having to clear it first. Deferred,
// because the tap itself places the caret after focus and would undo an immediate select. Date fields have no text
// selection.
document.addEventListener("focusin", function (event) {
    const input = event.target;

    if (!(input instanceof HTMLInputElement) || !input.closest(".input-wrap")) return;
    if (input.type === "date" || input.type === "checkbox") return;

    setTimeout(function () {
        if (document.activeElement === input) input.select();
    }, 50);
});
