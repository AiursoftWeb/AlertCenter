(() => {
    const modalEl = document.getElementById('delete-app-api-key-modal');
    if (!modalEl) return;

    const idInput = modalEl.querySelector('input[name="id"]');
    const nameTarget = document.getElementById('delete-app-api-key-name');
    const confirmInput = document.getElementById('delete-app-api-key-confirm');

    modalEl.addEventListener('show.bs.modal', event => {
        const trigger = event.relatedTarget;
        if (!trigger) return;
        const keyId = trigger.getAttribute('data-key-id') || '';
        const keyName = trigger.getAttribute('data-key-name') || '';
        if (idInput) idInput.value = keyId;
        if (nameTarget) nameTarget.textContent = keyName;
        if (confirmInput) {
            confirmInput.value = '';
            confirmInput.placeholder = keyName;
        }
    });

    modalEl.addEventListener('shown.bs.modal', () => {
        confirmInput?.focus();
    });
})();
