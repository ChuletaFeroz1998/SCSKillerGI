using System.Text.Json;
using SCSKiller.Core.App;

namespace SCSKiller.Core.Hoyo;

/// <summary>The HoYoverse asset keys: the game-specific tables of Genshin Impact's Blb3, Honkai: Star Rail's Mr0k and Zenless
/// Zone Zero's mhy1 ciphers. None ships with SCSKiller: they are read from &lt;data&gt;\hoyoverse-keys.json, a file the user
/// puts there, and kept only in memory. Each section is optional, and a section whose tables don't have their lengths is left
/// out. Without a game's section its encrypted asset files aren't read: only its loose files are, and the log says why.
/// Wrong or outdated keys don't open the files (each format checks its own header once decrypted), so the reader reports them
/// as unreadable. The file is read again whenever its size or write time changes.
/// <code>
/// {
///   "blb3": { "rc4Key": "hex", "sBox": "hex", "shiftRow": "hex", "key": "hex", "mul": "hex" },
///   "mr0k": { "blockKey": "hex", "expansionKey": "hex", "initVector": "hex" },
///   "mhy1": { "rc4Key": "hex", "sBox": "hex", "shiftRow": "hex", "key": "hex", "mul": "hex" }
/// }
/// </code>
/// Hex may hold spaces and line breaks.</summary>
public static class HoyoKeys
{
    public const string FileName = "hoyoverse-keys.json";

    /// <summary>Genshin Impact's Blb3 tables (and Zenless Zone Zero's mhy1, which has the same shape).</summary>
    public sealed record Scramble(byte[] RC4Key, byte[] SBox, byte[] ShiftRow, byte[] Key, byte[] Mul);

    /// <summary>Honkai: Star Rail's Mr0k tables.</summary>
    public sealed record Mr0k(byte[] BlockKey, byte[] ExpansionKey, byte[] InitVector);

    sealed record Set(Scramble? Blb3, Mr0k? Mr0k, Scramble? Mhy1, string Stamp, string Note);

    static readonly Lock gate = new();
    static string? dir;
    static volatile Set current = new(null, null, null, "", "");

    /// <summary>Where the keys are looked for: the data folder (set by the readers' constructors).</summary>
    public static void Use(string? dataDir)
    {
        lock (gate) dir = dataDir ?? AppStore.DefaultDir;
        Refresh();
    }

    public static string FilePath => Path.Combine(dir ?? AppStore.DefaultDir, FileName);

    /// <summary>The keys as last read (no file access: the decryptors read these per block). <see cref="Stamp"/>, which the
    /// readers ask for before indexing or reading, reads the file again when it changed.</summary>
    public static Scramble? Blb3 => current.Blb3;
    public static Mr0k? Mr0kKeys => current.Mr0k;
    public static Scramble? Mhy1 => current.Mhy1;

    /// <summary>The key file's size and write time ("none" without it), after reading it again if it changed: part of the
    /// readers' index stamps, so adding, changing or removing it indexes the games again.</summary>
    public static string Stamp => Refresh().Stamp;

    /// <summary>What was wrong with the file, if anything (a missing file is not wrong).</summary>
    public static string Note => current.Note;

    /// <summary>The line the readers log when a game's section isn't there.</summary>
    public static string Missing(string game, string section) =>
        $"{game}: no '{section}' keys in {FilePath}{(Note.Length > 0 ? $" ({Note})" : "")}: its encrypted asset files are skipped, only loose files are read";

    public static void Reload() => Refresh();

    static Set Refresh()
    {
        var path = FilePath;
        var info = new FileInfo(path);
        var stamp = info.Exists ? $"{info.Length}|{info.LastWriteTimeUtc.Ticks}" : "none";
        var set = current;
        if (set.Stamp == stamp) return set;
        lock (gate)
        {
            if (current.Stamp == stamp) return current;
            return current = info.Exists ? Read(path, stamp) : new Set(null, null, null, stamp, "");
        }
    }

    static Set Read(string path, string stamp)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var notes = new List<string>();
            var blb3 = ScrambleOf(doc.RootElement, "blb3", notes);
            var mhy1 = ScrambleOf(doc.RootElement, "mhy1", notes);
            Mr0k? mr0k = null;
            if (Section(doc.RootElement, "mr0k") is { } m
                && Hex(m, "blockKey", 1024, "mr0k", notes) is { } bk && Hex(m, "expansionKey", 176, "mr0k", notes) is { } ek
                && Hex(m, "initVector", 16, "mr0k", notes) is { } iv)
                mr0k = new Mr0k(bk, ek, iv);
            return new Set(blb3, mr0k, mhy1, stamp, string.Join("; ", notes));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Set(null, null, null, stamp, $"unreadable: {e.Message}");
        }
    }

    static Scramble? ScrambleOf(JsonElement root, string name, List<string> notes) =>
        Section(root, name) is { } s
        && Hex(s, "rc4Key", 256, name, notes) is { } rc4 && Hex(s, "sBox", 1024, name, notes) is { } sbox
        && Hex(s, "shiftRow", 48, name, notes) is { } shift && Hex(s, "key", 8, name, notes) is { } key
        && Hex(s, "mul", 8, name, notes) is { } mul
            ? new Scramble(rc4, sbox, shift, key, mul) : null;

    static JsonElement? Section(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.Object ? s : null;

    static byte[]? Hex(JsonElement section, string name, int length, string sectionName, List<string> notes)
    {
        if (!section.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) { notes.Add($"{sectionName}.{name} missing"); return null; }
        var text = string.Concat(v.GetString()!.Where(c => !char.IsWhiteSpace(c)));
        byte[] bytes;
        try { bytes = Convert.FromHexString(text); }
        catch (FormatException) { notes.Add($"{sectionName}.{name} isn't hex"); return null; }
        if (bytes.Length != length) { notes.Add($"{sectionName}.{name} is {bytes.Length} bytes, not {length}"); return null; }
        return bytes;
    }
}
