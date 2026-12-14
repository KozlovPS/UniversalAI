export function followOutput(element, smooth = false, start = false) {
    if (!element) return;
    const reduced = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    element.scrollTo({ top: start ? 0 : element.scrollHeight, behavior: smooth && !reduced ? 'smooth' : 'instant' });
}

const readingFrames = new WeakMap();
export function stopReading(element) {
    const frame = readingFrames.get(element);
    if (frame !== undefined) cancelAnimationFrame(frame);
    readingFrames.delete(element);
}

// Keep the entire exchange in the journal, panning over a new chapter or a long answer.
export function followReading(element, duration, elapsed, speed, playing, answer) {
    stopReading(element);
    const added = element.querySelector(answer ? '.exchange:last-of-type .speech-assistant' : '.exchange:last-of-type :is(.story-addition, .rag-prompt)');
    if (!added || window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
        followOutput(element);
        return;
    }
    const started = performance.now();
    const top = added.getBoundingClientRect().top - element.getBoundingClientRect().top + element.scrollTop - 15;
    function advance(now) {
        if (!element.isConnected) return;
        const end = element.scrollHeight - element.clientHeight;
        const start = Math.min(end, Math.max(0, top));
        const progress = Math.min(1, Math.max(0, (elapsed + (now - started) * speed / 1000 - 1) / (duration - 2)));
        element.scrollTop = start + (end - start) * progress;
        if (playing && progress < 1 && start < end) readingFrames.set(element, requestAnimationFrame(advance));
        else readingFrames.delete(element);
    }
    advance(started);
}

export function jumpToRag(element, source) {
    const exchange = element.querySelector('.exchange.is-inspected');
    if (!exchange) return;
    const section = source ? exchange.querySelectorAll('.rag-source')[source - 1] : exchange.querySelector('.rag-answer');
    if (!section) return;
    const quote = section.querySelector('mark');
    const keepHeader = !quote || quote.getBoundingClientRect().top - section.getBoundingClientRect().top < element.clientHeight / 3;
    const target = keepHeader ? section : quote;
    const top = element.scrollTop + target.getBoundingClientRect().top - element.getBoundingClientRect().top;
    const offset = target === section ? 18 : Math.min(115, element.clientHeight / 4);
    const reduced = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    element.scrollTo({ top: top - offset, behavior: reduced ? 'instant' : 'smooth' });
}

const recordingHandlers = new WeakMap();
export function setRecording(element, enabled, callback) {
    if (!element) return;
    const previous = recordingHandlers.get(element);
    if (previous) document.removeEventListener('keydown', previous, true);
    recordingHandlers.delete(element);
    if (!enabled) return;
    const handler = event => {
        if (event.key === 'Escape') {
            event.preventDefault();
            callback.invokeMethodAsync('ExitRecording').catch(() => {});
        }
    };
    recordingHandlers.set(element, handler);
    document.addEventListener('keydown', handler, true);
}
