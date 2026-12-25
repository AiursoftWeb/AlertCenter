(() => {
    // Progress bar calculation function
    function calculateProgress(elapsedSeconds) {
        const x = elapsedSeconds;
        const k = 5; // Speed parameter (1-100, higher = slower growth)

        // y = 100 * (x - k * sqrt(x)) / (x - k^2)
        const y = 100 * (x - k * Math.sqrt(x)) / (x - k * k);

        // Ensure progress is between 0 and 99.9
        return Math.max(0, Math.min(99.9, y));
    }

    // Update progress bars
    function updateProgressBars() {
        const now = new Date();
        document.querySelectorAll('.progress-bar[data-started-at]').forEach((progressBar) => {
            const startedAt = new Date(progressBar.getAttribute('data-started-at'));
            const elapsedSeconds = (now - startedAt) / 1000;
            const progress = calculateProgress(elapsedSeconds);
            progressBar.style.width = `${progress}%`;
        });
    }

    const init = () => {
        // Update progress bars immediately and every 500ms
        updateProgressBars();
        setInterval(updateProgressBars, 500);

        // Auto-refresh page every 5 seconds
        setTimeout(() => {
            window.location.reload();
        }, 5000);
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init, { once: true });
    } else {
        init();
    }
})();
