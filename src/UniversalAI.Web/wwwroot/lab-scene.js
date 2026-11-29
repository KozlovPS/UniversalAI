const scenes = new WeakMap();
const motion = window.matchMedia("(prefers-reduced-motion: reduce)");
const circle = Math.PI * 2;
const colors = ["#6ddfff", "#ffaf64", "#b880ff", "#f684ea", "#488dff"];
export function setScene(canvas, paused, variant) {
    if (!canvas) return;
    let scene = scenes.get(canvas);
    if (!scene) {
        scene = createScene(canvas, variant);
        if (!scene) return;
        scenes.set(canvas, scene);
    }
    scene.setPaused(paused);
}

export function disposeScene(canvas) {
    scenes.get(canvas)?.dispose();
    scenes.delete(canvas);
}

function createScene(canvas, variant) {
    const context = canvas.getContext("2d");
    const hero = canvas.closest(".lab-hero, .lab-ribbon-sidebar, .screen-aurora");
    if (!context || !hero) return null;

    const sidebar = variant === "sidebar";
    const ribbon = variant === "ribbon";
    let width = 0, height = 0, frame = 0, previous = 0, time = 0;
    let pointerX = 0, pointerY = 0, driftX = 0, driftY = 0;
    let visible = true, paused = false;

    const orbits = colors.map((color, index) => ({
        color, index, direction: index % 2 ? -1 : 1,
        radius: .88 + index * .2, speed: .68 + index * .16
    }));
    const dust = Array.from({ length: 45 }, () => ({
        azimuth: Math.random() * circle,
        radius: .7 + Math.random() * 1.4,
        speed: .15 + Math.random() * .55,
        size: .65 + Math.random() * 1.35,
        color: colors[Math.floor(Math.random() * colors.length)]
    }));

    function resize() {
        width = canvas.clientWidth;
        height = canvas.clientHeight;
        const ratio = Math.min(window.devicePixelRatio || 1, 2);
        // Long histories can make this canvas several viewports tall.
        const pixelHeight = sidebar ? Math.min(height * ratio, 2400, 1_250_000 / Math.max(width * ratio, 1)) : height * ratio;
        canvas.width = Math.max(1, Math.round(width * ratio));
        canvas.height = Math.max(1, Math.round(pixelHeight));
        context.setTransform(canvas.width / (width || 1), 0, 0, canvas.height / (height || 1), 0, 0);
        if (width && height) render();
        sync();
    }

    function render() {
        context.clearRect(0, 0, width, height);
        if (ribbon) {
            drawWaves(context, width, height, time);
            return;
        }
        if (sidebar) {
            context.save();
            context.translate(width, 0);
            context.rotate(Math.PI / 2);
            drawWaves(context, height, width, time);
            context.restore();
            return;
        }

        const centerX = width * (width < 580 ? .77 : .72) + driftX;
        const centerY = height * .51 + driftY;
        const radius = Math.min(width * .224, height * .46);
        drawRibbons(context, centerX, centerY, radius, time);

        for (const orbit of orbits) {
            const phase = orbit.direction * time * orbit.speed + orbit.index * 1.8;
            const major = radius * orbit.radius;
            const minor = major * (.44 + orbit.index * .1);
            const angle = -.34 + orbit.index * .18;
            context.strokeStyle = orbit.color + "30";
            context.lineWidth = .8;
            context.beginPath();
            context.ellipse(centerX, centerY, major, minor, angle, 0, circle);
            context.stroke();

            context.strokeStyle = orbit.color;
            context.lineWidth = orbit.index < 2 ? 2.3 : 1.5;
            context.shadowColor = orbit.color;
            context.shadowBlur = 15;
            context.lineCap = "round";
            context.beginPath();
            context.ellipse(centerX, centerY, major, minor, angle, phase - .23, phase + .22);
            context.stroke();
            context.shadowBlur = 0;
        }

        for (const particle of dust) {
            const azimuth = particle.azimuth + time * particle.speed;
            const x = centerX + Math.cos(azimuth) * radius * particle.radius;
            const y = centerY + Math.sin(azimuth) * radius * particle.radius * .58;
            context.globalAlpha = .42 + .42 * Math.sin(azimuth * 3);
            context.fillStyle = particle.color;
            context.beginPath();
            context.arc(x, y, particle.size, 0, circle);
            context.fill();
        }
        context.globalAlpha = 1;
    }

    function tick(now) {
        frame = 0;
        if (!canvas.isConnected) {
            disposeScene(canvas);
            return;
        }
        time += previous ? Math.min((now - previous) / 1000, .05) : 0;
        previous = now;
        driftX += (pointerX - driftX) * .085;
        driftY += (pointerY - driftY) * .085;
        render();
        sync();
    }

    function sync() {
        const shouldRun = width > 0 && height > 0 && visible && !paused && !document.hidden && !motion.matches;
        if (shouldRun && !frame) frame = requestAnimationFrame(tick);
        if (!shouldRun && frame) {
            cancelAnimationFrame(frame);
            frame = 0;
            previous = 0;
        }
    }

    function point(event) {
        if (event.pointerType === "touch") return;
        const rect = hero.getBoundingClientRect();
        pointerX = ((event.clientX - rect.left) / rect.width - .5) * 34;
        pointerY = ((event.clientY - rect.top) / rect.height - .5) * 28;
    }

    function resetPointer() { pointerX = 0; pointerY = 0; }

    const dimensions = new ResizeObserver(resize);
    const intersection = new IntersectionObserver(([entry]) => {
        if (!canvas.isConnected) {
            disposeScene(canvas);
            return;
        }
        visible = entry.isIntersecting;
        sync();
    });
    dimensions.observe(canvas);
    intersection.observe(canvas);
    hero.addEventListener("pointermove", point, { passive: true });
    hero.addEventListener("pointerleave", resetPointer);
    document.addEventListener("visibilitychange", sync);
    motion.addEventListener("change", sync);
    resize();

    return {
        setPaused(value) {
            paused = value;
            sync();
        },
        dispose() {
            cancelAnimationFrame(frame);
            dimensions.disconnect();
            intersection.disconnect();
            hero.removeEventListener("pointermove", point);
            hero.removeEventListener("pointerleave", resetPointer);
            document.removeEventListener("visibilitychange", sync);
            motion.removeEventListener("change", sync);
        }
    };
}

function drawWaves(context, width, height, time) {
    const highlight = .5 + Math.sin(time * 1.15) * .19;
    const gradient = context.createLinearGradient(0, 0, width, 0);
    gradient.addColorStop(0, "#30234f00");
    gradient.addColorStop(.16, "#7248ff51");
    gradient.addColorStop(highlight, "#be75ffdc");
    gradient.addColorStop(.79, "#56d7ffb0");
    gradient.addColorStop(1, "#17365d00");
    context.strokeStyle = gradient;
    context.lineJoin = "round";
    context.shadowColor = "#7952ff";
    context.shadowBlur = 10;
    for (let strand = 0; strand < 10; strand++) {
        context.lineWidth = strand === 3 || strand === 7 ? 1.8 : .8;
        context.globalAlpha = .36 + strand * .068;
        context.beginPath();
        for (let sample = 0; sample <= 38; sample++) {
            const fraction = sample / 38;
            const envelope = Math.sin(Math.PI * fraction);
            const phase = time * (1.25 + strand * .024) + strand * .42;
            const y = height / 2 + envelope * height * (
                Math.sin(fraction * 9 + phase) * .24 + Math.sin(fraction * 16 - phase * .7) * .10
            );
            if (sample === 0) context.moveTo(0, y);
            else context.lineTo(fraction * width, y);
        }
        context.stroke();
    }
    context.globalAlpha = 1;
    context.shadowBlur = 0;
}

function drawRibbons(context, x, y, radius, time) {
    const halo = context.createLinearGradient(x - radius * 1.5, y, x + radius * 1.45, y);
    halo.addColorStop(0, "#587aff00");
    halo.addColorStop(.32, "#518eff38");
    halo.addColorStop(.56, "#b366ff99");
    halo.addColorStop(.78, "#ff8c7660");
    halo.addColorStop(1, "#ffb36600");
    context.strokeStyle = halo;
    context.lineWidth = 2;
    context.shadowColor = "#a36afa";
    context.shadowBlur = 12;

    for (let index = 0; index < 12; index++) {
        const phase = time * 1.25 + index * .24;
        const wave = Math.sin(phase) * radius * .38;
        const offset = (index - 5.5) * 3;
        context.beginPath();
        context.moveTo(x - radius * 1.8, y + radius * .93 + offset);
        context.bezierCurveTo(x - radius * .55, y - wave - radius * .92,
            x + radius * .40, y + wave + offset, x + radius * 1.6, y - radius * .65 + offset);
        context.stroke();
    }
    context.shadowBlur = 0;
}
