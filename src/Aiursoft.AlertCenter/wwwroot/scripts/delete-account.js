(() => {
    const initDeleteAccountCountdown = () => {
        const btn = document.getElementById('delete-btn');
        const countdownSpan = document.getElementById('countdown');
        const btnText = document.getElementById('btn-text');
        if (!btn || !countdownSpan || !btnText) {
            return;
        }
        if (btn.dataset.countdownBound === 'true') {
            return;
        }
        btn.dataset.countdownBound = 'true';

        let timeLeft = Number.parseInt(countdownSpan.textContent || '10', 10);
        if (Number.isNaN(timeLeft) || timeLeft <= 0) {
            timeLeft = 10;
        }

        const timer = setInterval(() => {
            timeLeft -= 1;
            if (timeLeft <= 0) {
                clearInterval(timer);
                btn.removeAttribute('disabled');
                if (countdownSpan.parentElement) {
                    countdownSpan.parentElement.innerHTML = btnText.innerHTML;
                }
            } else {
                countdownSpan.textContent = String(timeLeft);
            }
        }, 1000);
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', initDeleteAccountCountdown, { once: true });
    } else {
        initDeleteAccountCountdown();
    }
})();
