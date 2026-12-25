(() => {
    const bindAutoSubmit = () => {
        document.querySelectorAll('[data-auto-submit="true"]').forEach((element) => {
            if (element.dataset.autoSubmitBound === 'true') {
                return;
            }
            element.dataset.autoSubmitBound = 'true';
            element.addEventListener('change', () => {
                if (element.form) {
                    element.form.submit();
                }
            });
        });
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', bindAutoSubmit, { once: true });
    } else {
        bindAutoSubmit();
    }
})();
