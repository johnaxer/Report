export function readText(element) {
    // A non-empty stream also represents an empty editor; the server removes this sentinel.
    return new TextEncoder().encode("!" + element.value);
}
