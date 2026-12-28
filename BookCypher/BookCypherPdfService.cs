using System;
using System.IO;
using System.Threading.Tasks;
using System.Text;
using Microsoft.JSInterop;

namespace BookCypher;

public sealed class BookCypherPdfService(IJSRuntime js) : IAsyncDisposable
{
    private IJSObjectReference? module;
    private async Task<IJSObjectReference> Module() =>
        module ??= await js.InvokeAsync<IJSObjectReference>("import", "./js/bookCypherInterop.js");

    public async Task Copy(string text) => await (await Module()).InvokeVoidAsync("copy", text);

    public async Task Download(string name, byte[] data, string type)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(data));
        await (await Module()).InvokeVoidAsync("download", name, stream, type);
    }

    public async Task<string> ExtractText(byte[] pdf)
    {
        using var stream = new DotNetStreamReference(new MemoryStream(pdf));
        return await (await Module()).InvokeAsync<string>("extractText", stream);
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
        return await (await Module()).InvokeAsync<string>("previewText", Path.GetFileNameWithoutExtension(fileName), text);
    }

    public async Task SavePreview(string name) => await (await Module()).InvokeVoidAsync("savePreview", name);
    public async Task ClearPreview() => await (await Module()).InvokeVoidAsync("clearPreview");

    public async ValueTask DisposeAsync()
    {
        if (module != null) await module.DisposeAsync();
    }
}
