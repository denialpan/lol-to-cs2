using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using LeagueToolkit.Core.Wad;

namespace LeagueVfxViewer.Services;

public sealed record AudioClip(ulong Hash, string Bank, string Name, int Offset, int Length, string Extension,
    int Channels, int Rate, ushort Format)
{
    public AudioEvent[] Events { get; internal set; } = [];
    public string EventSummary => Events.Length == 0 ? "Unmapped" : Events[0].Name +
        (Events.Length > 1 ? $"  (+{Events.Length - 1})" : "");
    public string EventNames => Events.Length == 0 ? "Unmapped" : string.Join(Environment.NewLine, Events.Select(e => e.Name));
    public string Skin { get; } = SkinName(Bank);
    private static string SkinName(string bank)
    {
        var match = Regex.Match(bank, @"(?:/skins/|_)(base|skin\d+)(?:/|_)", RegexOptions.IgnoreCase);
        if (!match.Success) return "Other";
        var id = match.Groups[1].Value;
        return id.Length > 4 && int.TryParse(id[4..], out var n) && n > 0 ? $"Skin {n}" : "Base";
    }
    public string Label => $"{Path.GetFileNameWithoutExtension(Bank)}  /  {Name}";
    public string Details => $"{Bank}   ·   {Name}   ·   {Length:N0} bytes" +
        (Rate > 0 ? $"   ·   {Rate:N0} Hz   ·   {Channels} ch" : "");
    public string Key => $"{Hash:x16}/{Name}/{Offset}";
    public string SourcePath(string archive)
    {
        static string Slug(string name)
        {
            var value = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
            return value[..Math.Min(value.Length, 48)];
        }
        var folder = Slug(Path.GetFileName(archive).Replace(".wad.client", "", StringComparison.OrdinalIgnoreCase));
        var bank = Slug(Path.GetFileNameWithoutExtension(Bank));
        var stem = Slug(Path.GetFileNameWithoutExtension(Name));
        var label = Bank == Name ? stem : $"{bank}_{stem}";
        if (label == Hash.ToString("x16")) label = "clip";
        return $"sounds/league/{folder}/{label}_{Hash:x16}.wav";
    }
}

public sealed class AudioCatalog(string archive, WadHashResolver resolver)
{
    public int Skipped { get; private set; }

    public List<AudioClip> Scan(CancellationToken token)
    {
        var clips = new List<AudioClip>();
        var index = new AudioEventIndex();
        using var wad = new WadFile(archive);
        foreach (var chunk in wad.Chunks.Values)
        {
            token.ThrowIfCancellationRequested();
            resolver.TryResolve(chunk.PathHash, out var path);
            var ext = Path.GetExtension(path)?.ToLowerInvariant();
            if (path != null && ext is not (".bnk" or ".wpk" or ".wem" or ".wav" or ".ogg" or ".mp3" or ".flac")) continue;
            try
            {
                using var stream = wad.OpenChunk(chunk);
                var header = new byte[4];
                if (stream.ReadAtLeast(header, 4, false) != 4) continue;
                var magic = Encoding.ASCII.GetString(header);
                if (magic is not ("BKHD" or "r3d2" or "RIFF" or "OggS" or "fLaC") && ext != ".mp3" &&
                    !header.AsSpan().StartsWith("ID3"u8)) continue;
                if (chunk.UncompressedSize > 512 * 1024 * 1024) { Skipped++; continue; }
                var data = new byte[chunk.UncompressedSize];
                header.CopyTo(data, 0);
                stream.ReadExactly(data.AsSpan(4));
                Parse(clips, chunk.PathHash, path ?? $"{chunk.PathHash:x16}", data, magic, token);
                if (magic == "BKHD" && path != null && path.EndsWith("_events.bnk", StringComparison.OrdinalIgnoreCase))
                    index.AddBank(path, data);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { Skipped++; }
        }
        index.Associate(archive, wad, resolver, clips, token);
        return clips.OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Parse(List<AudioClip> clips, ulong hash, string bank, byte[] data, string magic, CancellationToken token)
    {
        int Number(int offset) => BitConverter.ToInt32(data, offset);
        void Add(string name, int start, int size, string extension)
        {
            token.ThrowIfCancellationRequested();
            var bytes = data.AsSpan(start, size);
            var wave = bytes.StartsWith("RIFF"u8);
            if (extension == ".wem" && !wave) return;
            if (wave && (size < 36 || !bytes.Slice(8, 8).SequenceEqual("WAVEfmt "u8))) return;
            clips.Add(new(hash, bank, name, start, size, extension,
                wave ? BitConverter.ToUInt16(bytes[22..]) : 0, wave ? Number(start + 24) : 0,
                wave ? BitConverter.ToUInt16(bytes[20..]) : (ushort)0));
        }
        if (magic == "BKHD")
        {
            // Wwise DIDX records are (media ID, offset relative to DATA, byte length).
            ReadOnlySpan<byte> index = default, payload = default;
            int origin = 0;
            for (int pos = 0; pos <= data.Length - 8;)
            {
                var section = data.AsSpan(pos + 8, Number(pos + 4));
                if (data.AsSpan(pos, 4).SequenceEqual("DIDX"u8)) index = section;
                if (data.AsSpan(pos, 4).SequenceEqual("DATA"u8)) { payload = section; origin = pos + 8; }
                pos += 8 + section.Length;
            }
            while (index.Length >= 12)
            {
                var id = BitConverter.ToUInt32(index);
                var offset = BitConverter.ToInt32(index[4..]);
                var size = BitConverter.ToInt32(index[8..]);
                _ = payload.Slice(offset, size);
                Add($"{id}.wem", origin + offset, size, ".wem");
                index = index[12..];
            }
        }
        else if (magic == "r3d2")
        {
            // Other Riot assets (including animations) share the four-byte prefix.
            if (data.Length < 12 || Number(4) != 1) return;
            var count = Number(8);
            if (count < 0 || count > (data.Length - 12) / 4) throw new InvalidDataException("Invalid WPK index.");
            for (int i = 0; i < count; i++)
            {
                int pos = Number(12 + 4 * i);
                var name = Encoding.Unicode.GetString(data, pos + 12, checked(Number(pos + 8) * 2)).TrimEnd('\0');
                Add(name, Number(pos), Number(pos + 4), ".wem");
            }
        }
        else
        {
            var extension = magic switch { "OggS" => ".ogg", "fLaC" => ".flac", "RIFF" when BitConverter.ToUInt16(data, 20) == 1 => ".wav",
                "RIFF" => ".wem", _ => ".mp3" };
            Add(Path.GetFileName(bank), 0, data.Length, extension);
        }
    }

    public byte[] Read(AudioClip clip, CancellationToken token)
    {
        using var wad = new WadFile(archive);
        using var stream = wad.OpenChunk(wad.Chunks[clip.Hash]);
        if (stream.CanSeek) stream.Seek(clip.Offset, SeekOrigin.Begin);
        else
        {
            var buffer = new byte[81920];
            for (int remaining = clip.Offset; remaining > 0;)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(remaining, buffer.Length);
                stream.ReadExactly(buffer, 0, count);
                remaining -= count;
            }
        }
        token.ThrowIfCancellationRequested();
        var bytes = new byte[clip.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

