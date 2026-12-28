using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Br = BrotliSharpLib.BrotliStream;

namespace BookCypher;

public record Manifest(int Version, string Algorithm, string FileName, int OriginalSize, int CompressedSize,
    string Sha256, int Chunks, int ChunkLimit, string BookId, string Format);

public record Token(string BookId, int Index, int Total, string Body)
{
    public static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];
    public override string ToString() => $"BC1:{BookId}:{Index}:{Total}:{Hash(Body)}:{Body}";

    public static Token Parse(string s)
    {
        var p = s.Split(':');
        if (p[0] != "BC1") throw new FormatException($"Unsupported token version \"{p[0]}\". This page reads BC1.");
        if (p.Length != 6 || !int.TryParse(p[2], out var i) || !int.TryParse(p[3], out var n)
            || n < 1 || n > 100_000 || i < 1 || i > n)
            throw new FormatException("A token is incomplete or malformed.");
        if (Hash(p[5]) != p[4]) throw new FormatException($"Token {i} of {n} is damaged or cut off. Copy it again.");
        return new(p[1], i, n, p[5]);
    }
}

public static class Base64Url
{
    public static string Encode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[] Decode(string s) =>
        Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - s.Length % 4) % 4));
}

public static class Encoder
{
    public const int MaxBytes = 10_000_000;

    // limit = 0 means one token
    public static (List<string> Tokens, Manifest Manifest, int EncodedSize) Encode(byte[] data, string name, int limit)
    {
        using var ms = new MemoryStream();
        using (var br = new Br(ms, CompressionMode.Compress, true))
        {
            br.SetQuality(data.Length < 1_000_000 ? 11 : 9);
            br.Write(data, 0, data.Length);
        }
        var packed = ms.ToArray();
        var text = Base64Url.Encode(packed);
        var sha = Convert.ToHexString(SHA256.HashData(data));
        var id = Token.Hash($"{sha}:{limit}");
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
            tokens.Add(new Token(id, i + 1, total, body).ToString());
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

    public string Add(string input)
    {
        if (input.Length > 20_000_000) return "That paste is too large.";
        var clean = Regex.Replace(input, @"\s", "");
        int added = 0, dup = 0;
        var errors = new List<string>();
        foreach (var s in Regex.Split(clean, @"(?=BC\d+:)").Where(x => x.Length > 0))
        {
            try
            {
                var t = Token.Parse(s);
                var head = parts.Values.FirstOrDefault();
                if (head != null && (head.BookId != t.BookId || head.Total != t.Total))
                    errors.Add("A token belongs to a different book or export. Clear the list to switch.");
                else if (parts.TryAdd(t.Index, t)) added++;
                else dup++;
            }
            catch (FormatException ex) { errors.Add(ex.Message); }
        }
        return string.Join(" ", errors.Distinct().Prepend($"Added {added}, duplicates skipped {dup}."));
    }

    public (byte[] Data, Manifest Manifest) Rebuild()
    {
        if (!Complete) throw new InvalidOperationException($"Missing tokens: {Missing}");
        var head = parts[1].Body.Split('.');
        if (head.Length != 2) throw new FormatException("The first token has no manifest.");
        var m = JsonSerializer.Deserialize<Manifest>(Base64Url.Decode(head[0]))!;
        if (m.Version != 1 || m.Algorithm != "brotli") throw new FormatException("Unsupported format or compression.");
        if (m.Chunks != Total || m.OriginalSize < 0 || m.OriginalSize > Encoder.MaxBytes)
            throw new FormatException("The manifest is invalid.");
        var packed = Base64Url.Decode(head[1] + string.Concat(parts.Values.Skip(1).Select(t => t.Body)));
        using var br = new Br(new MemoryStream(packed), CompressionMode.Decompress);
        using var result = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = br.Read(buf, 0, buf.Length)) > 0)
        {
            result.Write(buf, 0, n);
            if (result.Length > m.OriginalSize) throw new FormatException("Data is larger than declared.");
        }
        var data = result.ToArray();
        if (Convert.ToHexString(SHA256.HashData(data)) != m.Sha256)
            throw new FormatException("Checksum mismatch. The book was not reconstructed.");
        return (data, m);
    }
}
