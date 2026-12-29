function save(name, blob) {
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url; a.download = name; a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}
export const copy = text => navigator.clipboard.writeText(text);
export async function download(name, ref, type) {
    save(name, new Blob([await ref.arrayBuffer()], { type }));
}
let reporter;
export const setReporter = r => { reporter = r; };
async function report(value) {
    await reporter?.invokeMethodAsync('Report', value);
    await new Promise(r => setTimeout(r));
}
let ready;
async function load() {
    await new Promise((ok, fail) => {
        const s = document.createElement('script');
        s.src = 'js/jspdf.umd.min.js'; s.onload = ok; s.onerror = () => fail(new Error('jsPDF not found'));
        document.head.appendChild(s);
    });
    const res = await fetch('fonts/NotoSans-Regular.ttf');
    if (!res.ok) throw new Error('Font not found');
    const bytes = new Uint8Array(await res.arrayBuffer());
    let bin = '';
    for (let i = 0; i < bytes.length; i += 32768) bin += String.fromCharCode(...bytes.subarray(i, i + 32768));
    return btoa(bin);
}
async function build(title, text, rich) {
    ready ??= load().catch(e => { ready = null; throw e; });
    const font = await ready;
    const doc = new window.jspdf.jsPDF({ unit: 'mm', format: 'a5', compress: true });
    doc.addFileToVFS('n.ttf', font);
    doc.addFont('n.ttf', 'Noto', 'normal');
    doc.setFont('Noto');
    const margin = 18, width = 148 - 2 * margin, bottom = 210 - margin;
    let y = margin;
    const write = (str, size, step, gap) => {
        doc.setFontSize(size);
        for (const line of doc.splitTextToSize(str, width)) {
            if (y > bottom) { doc.addPage(); y = margin; }
            doc.text(line, margin, y); y += step;
        }
        y += gap;
    };
    write(title, 18, 8, 6);
    const paragraphs = text.replace(/\t/g, '    ').split(/\r\n|\r|\n/);
    for (let i = 0; i < paragraphs.length; i++) {
        const s = paragraphs[i];
        if (rich && s.startsWith('\u001Edata:image/jpeg;base64,')) {
            const url = s.slice(1), info = doc.getImageProperties(url);
            let w = Math.min(width, info.width * 0.2), h = w * info.height / info.width;
            if (h > bottom - margin) { h = bottom - margin; w = h * info.width / info.height; }
            if (y + h > bottom) { doc.addPage(); y = margin; }
            doc.addImage(url, 'JPEG', margin + (width - w) / 2, y, w, h);
            y += h + 5;
        } else if (s.trim()) write(s, 10.5, 5, 1.5); else y += 3;
        if (i % 25 === 0) await report(i / paragraphs.length);
    }
    const pages = doc.getNumberOfPages();
    doc.setFontSize(9);
    for (let p = 1; p <= pages; p++) { doc.setPage(p); doc.text(String(p), 74, 200, { align: 'center' }); }
    return doc.output('blob');
}
let previewUrl;
export function clearPreview() {
    if (previewUrl) URL.revokeObjectURL(previewUrl);
    previewUrl = null;
}
function show(blob) {
    clearPreview();
    return previewUrl = URL.createObjectURL(blob);
}
export const previewText = async (title, text, rich) => show(await build(title, text, rich));
export const previewFile = async (ref, type = 'application/pdf') =>
    show(new Blob([await ref.arrayBuffer()], { type }));
export async function shrink(ref, maxSide) {
    let bmp;
    try { bmp = await createImageBitmap(new Blob([await ref.arrayBuffer()])); } catch { return null; }
    const scale = Math.min(1, maxSide / Math.max(bmp.width, bmp.height));
    const c = document.createElement('canvas');
    c.width = Math.max(1, Math.round(bmp.width * scale));
    c.height = Math.max(1, Math.round(bmp.height * scale));
    const g = c.getContext('2d');
    g.drawImage(bmp, 0, 0, c.width, c.height);
    const encode = type => new Promise(ok => c.toBlob(ok, type, 0.7));
    let blob = await encode('image/webp');
    if (blob?.type !== 'image/webp') { // browser cannot write WebP
        g.globalCompositeOperation = 'destination-over';
        g.fillStyle = '#fff'; g.fillRect(0, 0, c.width, c.height);
        blob = await encode('image/jpeg');
    }
    return new Uint8Array(await blob.arrayBuffer());
}
export function savePreview(name) {
    const a = document.createElement('a');
    a.href = previewUrl; a.download = name; a.click();
}
async function pageImages(lib, page, maxSide) {
    const ops = await page.getOperatorList(), found = [], stack = [];
    let m = [1, 0, 0, 1, 0, 0];
    for (let i = 0; i < ops.fnArray.length; i++) {
        const fn = ops.fnArray[i], args = ops.argsArray[i];
        if (fn === lib.OPS.save) stack.push(m);
        else if (fn === lib.OPS.restore || fn === lib.OPS.paintFormXObjectEnd) m = stack.pop() ?? m;
        else if (fn === lib.OPS.transform) m = lib.Util.transform(m, args);
        else if (fn === lib.OPS.paintFormXObjectBegin) { stack.push(m); if (args[0]) m = lib.Util.transform(m, args[0]); }
        else if (fn === lib.OPS.paintImageXObject || fn === lib.OPS.paintInlineImageXObject) {
            let img = args[0];
            if (typeof img === 'string') {
                const store = img.startsWith('g_') ? page.commonObjs : page.objs, id = img;
                img = await new Promise(ok => { setTimeout(ok, 5000, null); store.get(id, ok); });
            }
            const url = img && toJpeg(img, maxSide);
            if (url) found.push({ img: url, y: m[5] + Math.max(0, m[3]) });
        }
    }
    return found;
}
function toJpeg(img, maxSide) {
    const { width: w, height: h, data, kind } = img;
    if (w < 40 || h < 40) return null; // bullets, rules, decorations
    let source = img.bitmap;
    if (!source) {
        if (!data) return null;
        source = new OffscreenCanvas(w, h);
        const px = new ImageData(w, h), row = (w + 7) >> 3;
        for (let i = 0; i < w * h; i++) {
            let rgb;
            if (kind === 1) {
                const x = i % w, v = data[Math.floor(i / w) * row + (x >> 3)] & (128 >> (x & 7)) ? 255 : 0;
                rgb = [v, v, v];
            } else {
                const n = kind === 3 ? 4 : 3;
                rgb = [data[i * n], data[i * n + 1], data[i * n + 2]];
            }
            px.data.set([...rgb, 255], i * 4);
        }
        source.getContext('2d').putImageData(px, 0, 0);
    }
    const scale = Math.min(1, maxSide / Math.max(w, h));
    const c = document.createElement('canvas');
    c.width = Math.round(w * scale); c.height = Math.round(h * scale);
    const g = c.getContext('2d');
    g.fillStyle = '#fff'; g.fillRect(0, 0, c.width, c.height);
    g.drawImage(source, 0, 0, c.width, c.height);
    return c.toDataURL('image/jpeg', 0.6);
}
export async function extractText(ref, maxSide) {
    const lib = await import('./pdfjs/pdf.min.js');
    lib.GlobalWorkerOptions.workerSrc = new URL('./pdfjs/pdf.worker.min.js', import.meta.url).href;
    const task = lib.getDocument({ data: new Uint8Array(await ref.arrayBuffer()),
        wasmUrl: new URL('./pdfjs/wasm/', import.meta.url).href });
    try {
        const doc = await task.promise;
        const lines = [], seen = new Set();
        for (let p = 1; p <= doc.numPages; p++) {
            let line = null;
            const start = lines.length, page = await doc.getPage(p);
            for (const it of (await page.getTextContent()).items) {
                if (it.str) {
                    line ??= { text: '', y: it.transform[5], h: it.height, x: it.transform[4], end: 0 };
                    line.text += it.str;
                    line.end = it.transform[4] + it.width;
                }
                if (it.hasEOL && line) { lines.push(line); line = null; }
            }
            if (line) lines.push(line);
            for (const pic of maxSide ? await pageImages(lib, page, maxSide) : []) {
                if (seen.has(pic.img)) continue; // repeated logos
                seen.add(pic.img);
                const at = lines.findIndex((l, i) => i >= start && !l.img && l.y < pic.y);
                lines.splice(at < 0 ? lines.length : at, 0, pic);
            }
            page.cleanup();
            await report(p / doc.numPages);
        }
        // drop bare page numbers, then join wrapped lines back into paragraphs
        const body = lines.filter(l => l.img || !/^\s*\d*\s*$/.test(l.text));
        const widths = body.filter(l => !l.img).map(l => l.end - l.x).sort((a, b) => a - b);
        const full = widths[Math.floor(widths.length * 0.9)] || 0;
        let out = '', prev = null;
        for (const l of body) {
            if (l.img) { out += (out ? '\n\n' : '') + '\u001E' + l.img; prev = null; continue; }
            if (!prev && out) out += '\n\n';
            if (prev) {
                const gap = prev.y - l.y;
                const brk = prev.end - prev.x < full * 0.8 || gap > prev.h * 1.8;
                out += brk ? '\n\n' : ' ';
            }
            out += l.text.trim();
            prev = l;
        }
        return out;
    } finally { await task.destroy(); }
}

export async function qrImage(text) {
    if (!window.qrcode) await new Promise((ok, fail) => {
        const s = document.createElement('script');
        s.src = 'js/qrcode.js'; s.onload = ok; s.onerror = () => fail(new Error('QR library not found'));
        document.head.appendChild(s);
    });
    const code = window.qrcode(0, 'L');
    code.addData(text);
    code.make();
    return code.createDataURL(4, 16);
}

const KEY = 'bookcypher.parts';
export function loadParts() { try { return localStorage.getItem(KEY) ?? ''; } catch { return ''; } }
export function saveParts(text) {
    try { text ? localStorage.setItem(KEY, text) : localStorage.removeItem(KEY); return true; } catch { return false; }
}
