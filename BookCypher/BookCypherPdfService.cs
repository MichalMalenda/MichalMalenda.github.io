using System;
using System.IO;
using System.Threading.Tasks;
using System.Text;
using Microsoft.JSInterop;

namespace BookCypher;

public sealed class BookCypherPdfService(IJSRuntime js) : IAsyncDisposable
{
    private IJSObjectReference? module;
    private DotNetObjectReference<BookCypherPdfService>? self;
    public Func<double, Task>? Progress;

    [JSInvokable]
    public Task Report(double value) => Progress?.Invoke(value) ?? Task.CompletedTask;

    private async Task<IJSObjectReference> Module()
    {
        if (module != null) return module;
        module = await js.InvokeAsync<IJSObjectReference>("import", "./js/bookCypherInterop.js");
        self = DotNetObjectReference.Create(this);
        await module.InvokeVoidAsync("setReporter", self);
        return module;
    }

    public async Task Copy(string text) => await (await Module()).InvokeVoidAsync("copy", text);

    public async Task Download(string name, byte[] data, string type)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(data));
        await (await Module()).InvokeVoidAsync("download", name, stream, type);
    }

    public async Task<string> ExtractText(byte[] pdf, int imageSide)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(pdf));
        return await (await Module()).InvokeAsync<string>("extractText", stream, imageSide);
    }

    // Returns an object URL for the preview frame
    public async Task<string> Preview(string fileName, byte[] data)
    {
        if (Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            using var stream = new DotNetStreamReference(new MemoryStream(data));
            return await (await Module()).InvokeAsync<string>("previewFile", stream);
        }
        // UTF-8 or BOM-marked UTF-16; other encodings throw rather than show wrong letters
        Encoding enc = data is [0xFF, 0xFE, ..] ? Encoding.Unicode
            : data is [0xFE, 0xFF, ..] ? Encoding.BigEndianUnicode : new UTF8Encoding(false, true);
        var text = enc.GetString(data).TrimStart('\uFEFF');
        return await (await Module()).InvokeAsync<string>("previewText", Path.GetFileNameWithoutExtension(fileName), text,
            Path.GetExtension(fileName) == ".bcbook");
    }

    public async Task<string> PreviewMedia(byte[] data, string mime)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(data));
        return await (await Module()).InvokeAsync<string>("previewFile", stream, mime);
    }

    public async Task<byte[]?> Shrink(byte[] data, int side)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(data));
        return await (await Module()).InvokeAsync<byte[]?>("shrink", stream, side);
    }

    public async Task<string?> Qr(string text) => await (await Module()).InvokeAsync<string?>("qrImage", text);

    public async Task<string> LoadParts() => await (await Module()).InvokeAsync<string>("loadParts");
    public async Task<bool> SaveParts(string text) => await (await Module()).InvokeAsync<bool>("saveParts", text);

    public async Task SavePreview(string name) => await (await Module()).InvokeVoidAsync("savePreview", name);
    public async Task ClearPreview() => await (await Module()).InvokeVoidAsync("clearPreview");

    public async ValueTask DisposeAsync()
    {
        if (module != null) await module.DisposeAsync();
        self?.Dispose();
    }
}
