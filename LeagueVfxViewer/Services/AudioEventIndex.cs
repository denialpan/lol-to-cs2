using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using LeagueToolkit.Core.Wad;

namespace LeagueVfxViewer.Services;

// Wwise identifiers and media IDs are scoped to the corresponding event/audio bank pair.
internal sealed class AudioEventIndex
{
    private readonly Dictionary<string, Dictionary<uint, HashSet<uint>>> _banks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _names = [];
    private static readonly Regex EventName = new(@"Play_[a-z0-9_]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string BankKey(string path) => Path.ChangeExtension(path, null)
        .Replace("_events", "", StringComparison.OrdinalIgnoreCase)
        .Replace("_audio", "", StringComparison.OrdinalIgnoreCase);

    public void AddBank(string path, ReadOnlySpan<byte> bank)
    {
        // League's Wwise 145 hierarchy. Other versions can change object layouts.
        if (bank.Length < 12 || BitConverter.ToUInt32(bank[8..]) != 145) return;
        while (bank.Length >= 8)
        {
            var section = bank.Slice(8, BitConverter.ToInt32(bank[4..]));
            if (bank.StartsWith("HIRC"u8)) _banks[BankKey(path)] = ReadHierarchy(section);
            bank = bank[(8 + section.Length)..];
        }
    }

    private static Dictionary<uint, HashSet<uint>> ReadHierarchy(ReadOnlySpan<byte> section)
    {
        var sounds = new Dictionary<uint, uint>();
        var children = new Dictionary<uint, List<uint>>();
        var actions = new Dictionary<uint, uint>();
        var events = new Dictionary<uint, List<uint>>();
        int count = BitConverter.ToInt32(section);
        section = section[4..];
        for (int i = 0; i < count; i++)
        {
            int kind = section[0];
            var obj = section.Slice(5, BitConverter.ToInt32(section[1..]));
            section = section[(5 + obj.Length)..];
            uint id = BitConverter.ToUInt32(obj);
            var data = obj[4..];
            switch (kind)
            {
                case 4: // Event: variable-length action count followed by action IDs.
                    int n = 0;
                    byte next;
                    do
                    {
                        next = data[0];
                        data = data[1..];
                        n = checked(n * 128 + (next & 127));
                    } while ((next & 128) != 0);
                    if (n > data.Length / 4) break;
                    var ids = events[id] = [];
                    for (int j = 0; j < n; j++) ids.Add(BitConverter.ToUInt32(data[(4 * j)..]));
                    break;
                case 3: // Play actions only; stops, state and volume changes don't start a clip.
                    if (data.Length >= 6 && data[1] == 4) actions[id] = BitConverter.ToUInt32(data[2..]);
                    break;
                case 2: // Sound source, then the common node header.
                    if (data.Length < 14) break;
                    sounds[id] = BitConverter.ToUInt32(data[5..]);
                    data = data[14..];
                    goto case 5;
                case 5: // Random/sequence, switch, actor-mixer and blend containers.
                case 6:
                case 7:
                case 9:
                    var parent = ParentId(data);
                    if (parent == 0) break;
                    if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                    list.Add(id);
                    break;
            }
        }

        var links = new Dictionary<uint, HashSet<uint>>();
        foreach (var (eventId, ids) in events)
        {
            var pending = new Stack<uint>();
            foreach (var action in ids)
                if (actions.TryGetValue(action, out var target)) pending.Push(target);
            var seen = new HashSet<uint>();
            while (pending.TryPop(out var node))
            {
                if (!seen.Add(node)) continue;
                if (sounds.TryGetValue(node, out var media))
                {
                    if (!links.TryGetValue(media, out var set)) links[media] = set = [];
                    set.Add(eventId);
                }
                else if (children.TryGetValue(node, out var nodes))
                    foreach (var child in nodes) pending.Push(child);
            }
        }
        return links;
    }

    private static uint ParentId(ReadOnlySpan<byte> node)
    {
        // FX override/count, optional bypass and FX records, metadata override/count,
        // attachment override, output bus, then the direct parent ID.
        if (node.Length < 13) return 0;
        int meta = node[1] == 0 ? 2 : 3 + 7 * node[1];
        if (meta + 11 > node.Length || node[meta + 1] != 0) return 0;
        return BitConverter.ToUInt32(node[(meta + 7)..]);
    }

    private void ReadNames(WadFile wad, WadHashResolver resolver, CancellationToken token)
    {
        foreach (var chunk in wad.Chunks.Values)
        {
            token.ThrowIfCancellationRequested();
            resolver.TryResolve(chunk.PathHash, out var path);
            if (path != null && !path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var stream = wad.OpenChunk(chunk);
                Span<byte> header = new byte[4];
                if (stream.ReadAtLeast(header, 4, false) != 4 || !header.SequenceEqual("PROP"u8)) continue;
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                // Only keep strings whose Wwise short ID can be matched to a real event.
                foreach (Match match in EventName.Matches(Encoding.Latin1.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)))
                {
                    uint id = 2166136261;
                    foreach (char ch in match.Value.ToLowerInvariant()) id = unchecked(id * 16777619) ^ ch;
                    _names.TryAdd(id, match.Value);
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException) { }
        }
    }

    public void Associate(string archive, WadFile wad, WadHashResolver resolver, List<AudioClip> clips, CancellationToken token)
    {
        if (_banks.Count == 0 || clips.Count == 0) return;
        var champion = Path.GetFileName(archive).Split('.')[0];
        var companion = Path.Combine(Path.GetDirectoryName(archive)!, champion + ".wad.client");
        ReadNames(wad, resolver, token);
        // Localized voice banks refer to strings in the non-localized champion archive.
        if (!companion.Equals(archive, StringComparison.OrdinalIgnoreCase) && File.Exists(companion))
        {
            try
            {
                using var source = new WadFile(companion);
                ReadNames(source, resolver, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }

        var tags = new Dictionary<uint, AudioEvent>();
        foreach (var clip in clips)
        {
            token.ThrowIfCancellationRequested();
            if (!_banks.TryGetValue(BankKey(clip.Bank), out var links) ||
                !uint.TryParse(Path.GetFileNameWithoutExtension(clip.Name), out uint media) ||
                !links.TryGetValue(media, out var ids)) continue;
            var events = new List<AudioEvent>();
            foreach (var id in ids)
            {
                if (!_names.TryGetValue(id, out var name)) continue;
                if (!tags.TryGetValue(id, out var evt)) tags[id] = evt = AudioEvent.Classify(name, champion);
                events.Add(evt);
            }
            clip.Events = events.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }
}
