export { open, close } from './management.js';

const listeners = new WeakMap();
export function attachValidation(container, dotnet) {
    detachValidation(container);
    let reporting = false;
    const invalid = event => {
        // Native constraint validation prevents submit; report that outcome in the same modal.
        event.preventDefault();
        if (reporting) return;
        reporting = true;
        const field = event.target;
        const label = field.labels?.[0]?.textContent?.trim() || '';
        dotnet.invokeMethodAsync('ShowValidationMessage', `${label} — ${field.validationMessage}`)
            .catch(() => {})
            .finally(() => { reporting = false; });
    };
    container.addEventListener('invalid', invalid, true);
    listeners.set(container, invalid);
}
export function detachValidation(container) {
    const invalid = listeners.get(container);
    if (invalid) container.removeEventListener('invalid', invalid, true);
    listeners.delete(container);
}
