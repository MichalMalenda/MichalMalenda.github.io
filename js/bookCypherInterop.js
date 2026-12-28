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
async function build(title, text) {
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
        if (paragraphs[i].trim()) write(paragraphs[i], 10.5, 5, 1.5); else y += 3;
        if (i % 200 === 199) await new Promise(r => setTimeout(r));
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
export const previewText = async (title, text) => show(await build(title, text));
export const previewFile = async ref => show(new Blob([await ref.arrayBuffer()], { type: 'application/pdf' }));
export function savePreview(name) {
    const a = document.createElement('a');
    a.href = previewUrl; a.download = name; a.click();
}
export async function extractText(ref) {
    const lib = await import('./pdfjs/pdf.min.js');
    lib.GlobalWorkerOptions.workerSrc = new URL('./pdfjs/pdf.worker.min.js', import.meta.url).href;
    const task = lib.getDocument({ data: new Uint8Array(await ref.arrayBuffer()) });
    try {
        const doc = await task.promise;
        const lines = [];
        for (let p = 1; p <= doc.numPages; p++) {
            let line = null;
            for (const it of (await (await doc.getPage(p)).getTextContent()).items) {
                if (it.str) {
                    line ??= { text: '', y: it.transform[5], h: it.height, x: it.transform[4], end: 0 };
                    line.text += it.str;
                    line.end = it.transform[4] + it.width;
                }
                if (it.hasEOL && line) { lines.push(line); line = null; }
            }
            if (line) lines.push(line);
        }
        // drop bare page numbers, then join wrapped lines back into paragraphs
        const body = lines.filter(l => !/^\s*\d*\s*$/.test(l.text));
        const widths = body.map(l => l.end - l.x).sort((a, b) => a - b);
        const full = widths[Math.floor(widths.length * 0.9)] || 0;
        let out = '', prev = null;
        for (const l of body) {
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
