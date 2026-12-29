using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Br = BrotliSharpLib.BrotliStream;

namespace BookCypher;

public record Manifest(int Version, string Algorithm, string FileName, int OriginalSize, int CompressedSize,
    string Sha256, int Chunks, int ChunkLimit, string BookId, string Format);

public record Token(string BookId, int Index, int Total, string Body, bool Compact)
{
    public static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];
    public override string ToString() => $"BC{(Compact ? 2 : 1)}:{BookId}:{Index}:{Total}:{Hash(Body)}:{Body}";

    public static Token Parse(string s)
    {
        var p = s.Split(':');
        if (p[0] is not ("BC1" or "BC2")) throw new FormatException($"Unsupported token version \"{p[0]}\".");
        if (p.Length != 6 || !int.TryParse(p[2], out var i) || !int.TryParse(p[3], out var n)
            || n < 1 || i < 1 || i > n)
            throw new FormatException("A token is incomplete or malformed.");
        if (Hash(p[5]) != p[4]) throw new FormatException($"Token {i} of {n} is damaged or cut off. Copy it again.");
        return new(p[1], i, n, p[5], p[0] == "BC2");
    }
}

public static class Base64Url
{
    public static string Encode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[] Decode(string s) =>
        Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - s.Length % 4) % 4));
}

// 15 bits per character, using CJK and Hangul blocks (no spaces, unchanged by Unicode normalisation)
public static class Base32768
{
    private static char ToChar(int v) => (char)(v < 20992 ? 0x4E00 + v : v < 32164 ? 0xAC00 + v - 20992 : 0x3400 + v - 32164);
    private static int ToValue(char c) =>
        c is >= '\u4E00' and <= '\u9FFF' ? c - 0x4E00 :
        c is >= '\uAC00' and <= '\uD7A3' ? c - 0xAC00 + 20992 :
        c is >= '\u3400' and < '\u365C' ? c - 0x3400 + 32164 :
        throw new FormatException("The token contains an unexpected character.");

    public static string Encode(byte[] data)
    {
        var sb = new StringBuilder();
        int acc = 0, bits = 0;
        foreach (var b in data)
        {
            acc = (acc << 8) | b; bits += 8;
            if (bits >= 15) { bits -= 15; sb.Append(ToChar(acc >> bits)); acc &= (1 << bits) - 1; }
        }
        if (bits > 0) sb.Append(ToChar(acc << (15 - bits)));
        return sb.ToString();
    }

    public static byte[] Decode(string s, int length)
    {
        if (length < 0 || length > s.Length * 15L / 8) throw new FormatException("The token data is incomplete.");
        var data = new byte[length];
        int acc = 0, bits = 0, at = 0;
        foreach (var c in s)
        {
            acc = (acc << 15) | ToValue(c); bits += 15;
            while (bits >= 8 && at < length) { bits -= 8; data[at++] = (byte)(acc >> bits); }
            acc &= (1 << bits) - 1;
        }
        return data;
    }
}

public static class FileKind
{
    // Looks at the content first, then the extension
    public static (string Kind, string Mime, string Ext) Detect(byte[] d, string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        bool Is(int at, params byte[] sig) => d.Length >= at + sig.Length && d.AsSpan(at, sig.Length).SequenceEqual(sig);
        if (Is(0, 0x25, 0x50, 0x44, 0x46)) return ("pdf", "application/pdf", ".pdf");
        if (Is(0, 0x89, 0x50, 0x4E, 0x47)) return ("image", "image/png", ".png");
        if (Is(0, 0xFF, 0xD8, 0xFF)) return ("image", "image/jpeg", ".jpg");
        if (Is(0, 0x47, 0x49, 0x46, 0x38)) return ("image", "image/gif", ".gif");
        if (Is(8, 0x57, 0x45, 0x42, 0x50)) return ("image", "image/webp", ".webp");
        if (ext == ".bmp") return ("image", "image/bmp", ext);
        if (ext == ".mp3") return ("audio", "audio/mpeg", ext);
        if (ext == ".wav") return ("audio", "audio/wav", ext);
        if (ext == ".mp4") return ("video", "video/mp4", ext);
        if (ext == ".bcbook") return ("book", "", ext);
        if (ext == ".csv") return ("csv", "text/csv", ext);
        if (Array.IndexOf(d, (byte)0, 0, Math.Min(d.Length, 4000)) < 0)
            return (ext is ".txt" or "" ? "txt" : "code", "text/plain", ext == "" ? ".txt" : ext);
        return ("other", "application/octet-stream", ext);
    }
}

public static class Encoder
{

    // limit = 0 means one token
    public static async Task<(List<string> Tokens, Manifest Manifest, int EncodedSize)> Encode(
        byte[] data, string name, int limit, bool compact, Func<double, Task> progress)
    {
        using var ms = new MemoryStream();
        using (var br = new Br(ms, CompressionMode.Compress, true))
        {
            br.SetQuality(data.Length < 1_000_000 ? 11 : 9);
            for (var at = 0; at < data.Length; at += 32768)
            {
                br.Write(data, at, Math.Min(32768, data.Length - at));
                await progress((double)at / data.Length);
            }
        }
        var packed = ms.ToArray();
        var text = compact ? Base32768.Encode(packed) : Base64Url.Encode(packed);
        var sha = Convert.ToHexString(SHA256.HashData(data));
        var id = Token.Hash($"{sha}:{limit}:{compact}");
        var m = new Manifest(1, "brotli", name, data.Length, packed.Length, sha, 99999, limit, id, Path.GetExtension(name).TrimStart('.').ToLowerInvariant());
        string Head() => Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(m));

        int total = 1, first = text.Length, rest = 1;
        if (limit > 0)
        {
            rest = limit - 64;
            first = rest - Head().Length - 1;
            if (first < 0) throw new InvalidOperationException("Token length is too small for this file name.");
            total = 1 + (Math.Max(0, text.Length - first) + rest - 1) / rest;
        }
        m = m with { Chunks = total };
        var tokens = new List<string>();
        for (int i = 0, pos = 0; i < total; i++)
        {
            var len = Math.Min(i == 0 ? first : rest, text.Length - pos);
            var body = text.Substring(pos, len);
            if (i == 0) body = Head() + "." + body;
            tokens.Add(new Token(id, i + 1, total, body, compact).ToString());
            pos += len;
        }
        return (tokens, m, text.Length);
    }
}

public class Decoder
{
    private readonly SortedDictionary<int, Token> parts = new();
    public int Received => parts.Count;
    public int Total => parts.Count == 0 ? 0 : parts.Values.First().Total;
    public bool Complete => Total > 0 && Received == Total;
    public string Missing => string.Join(", ", Enumerable.Range(1, Total).Where(i => !parts.ContainsKey(i)).Take(30));
    public void Clear() => parts.Clear();
    public string Export() => string.Join("\n", parts.Values);

    public string Add(string input)
    {
        var clean = Regex.Replace(input, @"\s", "");
        int added = 0, dup = 0;
        var errors = new List<string>();
        foreach (var s in Regex.Split(clean, @"(?=BC\d+:)").Where(x => x.Length > 0))
        {
            try
            {
                var t = Token.Parse(s);
                var head = parts.Values.FirstOrDefault();
                if (head != null && (head.BookId != t.BookId || head.Total != t.Total || head.Compact != t.Compact))
                    {
                    if (added + dup > 0) errors.Add("That paste mixes different books.");
                    else { parts.Clear(); parts.Add(t.Index, t); added++; }
                }
                else if (parts.TryAdd(t.Index, t)) added++;
                else dup++;
            }
            catch (FormatException ex) { errors.Add(ex.Message); }
        }
        return string.Join(" ", errors.Distinct().Prepend($"Added {added}, duplicates skipped {dup}."));
    }

    public async Task<(byte[] Data, Manifest Manifest)> Rebuild(Func<double, Task> progress)
    {
        if (!Complete) throw new InvalidOperationException($"Missing tokens: {Missing}");
        var head = parts[1].Body.Split('.');
        if (head.Length != 2) throw new FormatException("The first token has no manifest.");
        var m = JsonSerializer.Deserialize<Manifest>(Base64Url.Decode(head[0]))!;
        if (m.Version != 1 || m.Algorithm != "brotli") throw new FormatException("Unsupported format or compression.");
        if (m.Chunks != Total || m.OriginalSize < 0)
            throw new FormatException("The manifest is invalid.");
        var payload = head[1] + string.Concat(parts.Values.Skip(1).Select(t => t.Body));
        var packed = parts[1].Compact ? Base32768.Decode(payload, m.CompressedSize) : Base64Url.Decode(payload);
        using var br = new Br(new MemoryStream(packed), CompressionMode.Decompress);
        using var result = new MemoryStream();
        var buf = new byte[32768];
        int n;
        while ((n = br.Read(buf, 0, buf.Length)) > 0)
        {
            result.Write(buf, 0, n);
            if (result.Length > m.OriginalSize) throw new FormatException("Data is larger than declared.");
            await progress((double)result.Length / m.OriginalSize);
        }
        var data = result.ToArray();
        if (Convert.ToHexString(SHA256.HashData(data)) != m.Sha256)
            throw new FormatException("Checksum mismatch. The book was not reconstructed.");
        return (data, m);
    }
}
