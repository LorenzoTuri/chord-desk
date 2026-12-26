// App-shell navigation drawer — the wordmark button opens the native
// <dialog>; the close button, a backdrop tap outside the dialog box, or any
// drawer link dismisses it. Drawer links close without preventDefault so
// normal navigation (and any interception layered on top) proceeds.
(() => {
    const drawer = () => document.getElementById('app-navigation-drawer');

    document.addEventListener('click', (e) => {
        if (e.target.closest('[data-open-navigation]')) {
            const dlg = drawer();
            if (dlg && !dlg.open)
                dlg.showModal();
            return;
        }
        if (e.target.closest('[data-close-navigation]')) {
            drawer()?.close();
            return;
        }
        const dlg = drawer();
        if (!dlg?.open)
            return;
        if (e.target.closest('#app-navigation-drawer a')) {
            dlg.close();
            return;
        }
        // backdrop taps dispatch to the dialog element — dismiss only when
        // the click lands outside the dialog's own box
        if (e.target === dlg) {
            const r = dlg.getBoundingClientRect();
            if (e.clientX < r.left || e.clientX > r.right
                || e.clientY < r.top || e.clientY > r.bottom)
                dlg.close();
        }
    });
})();
