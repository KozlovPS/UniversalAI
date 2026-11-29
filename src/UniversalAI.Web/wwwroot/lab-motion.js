const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");
const pageSurfaces = [
    ".page > .page-heading", ".page > .panel", ".page > .provider-grid",
    ".page > .experiment-layout", ".chat-library", ".chat-conversation-heading",
    ".lab-hero-shell", ".lab-stats > .stat", ".run-topbar", ".connections-section .connection-card"
].join(", ");
let previousPage = location.pathname + location.search;

window.Blazor?.addEventListener("enhancedload", () => {
    const nextPage = location.pathname + location.search;
    if (nextPage === previousPage) return;
    previousPage = nextPage;
    if (reducedMotion.matches || document.querySelector(".experiment-screen.is-recording")) return;

    document.querySelectorAll(pageSurfaces).forEach((surface, index) => {
        surface.animate([
            { opacity: .22, translate: "0 15px" },
            { opacity: 1, translate: "0 0" }
        ], {
            duration: 560,
            delay: Math.min(index, 5) * 40,
            fill: "backwards",
            easing: "cubic-bezier(.22, 1, .36, 1)"
        });
    });
});

document.addEventListener("click", event => {
    if (reducedMotion.matches || !(event.target instanceof Element)) return;
    const control = event.target.closest("button, a.button, a.screen-button, .sidebar nav a");
    if (!control || control.matches(":disabled, [aria-disabled='true']")) return;

    control.animate([
        { scale: ".955", filter: "brightness(1.29)" },
        { scale: "1.025", filter: "brightness(1.15)", offset: .37 },
        { scale: "1", filter: "brightness(1)" }
    ], { duration: 390, easing: "cubic-bezier(.18, .8, .32, 1)" });
});
