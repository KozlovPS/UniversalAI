const plots = new WeakMap();
const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

export function drawActivity(canvas, values, max, color) {
    if (!canvas) return;
    let plot = plots.get(canvas);
    if (!plot) {
        const context = canvas.getContext("2d");
        if (!context) return;
        plot = { context, frame: 0, progress: 0 };
        plot.resize = new ResizeObserver(() => {
            if (!canvas.isConnected) disposeActivity(canvas);
            else paint(canvas, plot, plot.progress);
        });
        plot.resize.observe(canvas);
        plots.set(canvas, plot);
    }
    cancelAnimationFrame(plot.frame);
    Object.assign(plot, { values, max, color });
    if (reducedMotion.matches) {
        plot.progress = 1;
        paint(canvas, plot, 1);
        return;
    }

    let started;
    function animate(now) {
        started ??= now;
        const progress = Math.min(1, (now - started) / 690);
        plot.progress = 1 - Math.pow(1 - progress, 3);
        paint(canvas, plot, plot.progress);
        if (progress < 1 && canvas.isConnected) plot.frame = requestAnimationFrame(animate);
    }
    plot.frame = requestAnimationFrame(animate);
}

export function disposeActivity(canvas) {
    const plot = plots.get(canvas);
    if (!plot) return;
    plot.resize.disconnect();
    cancelAnimationFrame(plot.frame);
    plots.delete(canvas);
}

function paint(canvas, plot, progress) {
    const { context, values, max, color } = plot;
    const width = canvas.clientWidth;
    const height = canvas.clientHeight;
    if (!values?.length || !width || !height) return;

    const ratio = Math.min(window.devicePixelRatio || 1, 2);
    const pixelsWide = Math.round(width * ratio);
    const pixelsHigh = Math.round(height * ratio);
    if (canvas.width !== pixelsWide || canvas.height !== pixelsHigh) {
        canvas.width = pixelsWide;
        canvas.height = pixelsHigh;
    }
    context.setTransform(ratio, 0, 0, ratio, 0, 0);
    context.clearRect(0, 0, width, height);

    const top = 21;
    const baseline = height - 12;
    const step = width / values.length;
    const points = values.map((value, index) => ({
        x: (index + .5) * step,
        y: baseline - value / Math.max(1, max) * (baseline - top),
        value
    }));

    context.strokeStyle = "#b7c6f029";
    context.lineWidth = 1;
    context.setLineDash([2, 5]);
    for (let index = 0; index <= 4; index++) {
        const y = top + (baseline - top) * index / 4;
        context.beginPath();
        context.moveTo(0, y);
        context.lineTo(width, y);
        context.stroke();
    }
    context.setLineDash([]);

    context.save();
    context.beginPath();
    context.rect(0, 0, width * progress, height);
    context.clip();

    const curve = new Path2D();
    curve.moveTo(points[0].x, points[0].y);
    for (let index = 1; index < points.length; index++) {
        const from = points[index - 1], to = points[index];
        const middle = (from.x + to.x) / 2;
        curve.bezierCurveTo(middle, from.y, middle, to.y, to.x, to.y);
    }

    const filled = new Path2D(curve);
    filled.lineTo(points.at(-1).x, baseline);
    filled.lineTo(points[0].x, baseline);
    filled.closePath();
    const gradient = context.createLinearGradient(0, top, 0, baseline);
    gradient.addColorStop(0, color + "52");
    gradient.addColorStop(1, color + "02");
    context.fillStyle = gradient;
    context.fill(filled);

    context.save();
    context.clip(filled);
    context.strokeStyle = color + "35";
    for (let x = 1; x < width; x += 4) {
        context.beginPath();
        context.moveTo(x, top);
        context.lineTo(x, baseline);
        context.stroke();
    }
    context.restore();

    context.strokeStyle = color;
    context.shadowColor = color;
    context.shadowBlur = 14;
    context.lineWidth = 2.75;
    context.lineJoin = "round";
    context.stroke(curve);

    context.font = '12px "Cascadia Mono", Consolas, monospace';
    context.textAlign = "center";
    for (const point of points) {
        context.beginPath();
        context.arc(point.x, point.y, point.value ? 3.5 : 1.6, 0, Math.PI * 2);
        context.fillStyle = color;
        context.fill();
        if (point.value > 0) {
            context.fillStyle = "#f4edff";
            context.shadowBlur = 0;
            context.fillText(String(point.value), point.x, point.y - 9);
            context.shadowBlur = 14;
        }
    }
    context.restore();
}
