(() => {
    const bindClickableRows = () => {
        const rows = document.querySelectorAll('.clickable-row');
        rows.forEach((row) => {
            if (row.dataset.clickableRowBound === 'true') {
                return;
            }
            row.dataset.clickableRowBound = 'true';
            row.addEventListener('click', (event) => {
                // Only navigate if the click was not on a link or a button inside the row
                const target = event.target;
                if (target instanceof Element && !target.matches('a, a *, button, button *') && row.dataset.href) {
                    window.location.href = row.dataset.href;
                }
            });
        });
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', bindClickableRows, { once: true });
    } else {
        bindClickableRows();
    }
})();
