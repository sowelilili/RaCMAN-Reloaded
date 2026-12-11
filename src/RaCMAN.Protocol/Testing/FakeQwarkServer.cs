using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RaCMAN.Protocol.Testing;

/// <summary>What the fake does with one request in place of answering it. See <see cref="FakeQwarkServer.Fault"/>.</summary>
public enum RequestFault
{
    /// <summary>Answer as usual.</summary>
    None,
    /// <summary>Read the request and say nothing: a console that has stalled.</summary>
    NoReply,
    /// <summary>Read the request and close the connection: a console that dropped the link mid-request.</summary>
    CloseConnection,
}

/// <summary>
/// Enough of PROTOCOL.md to drive QwarkClient end to end in-process: HELLO, HEARTBEAT,
/// SUBSCRIBE with real UDP telemetry, GET_STATE, DESCRIBE, FEATURE_SET, the watch, freeze and
/// memory primitives, POS_LIST with the POS_EDIT and POS_STORE of revision 1.13 over slots it
/// really keeps, PLANET_LIST, MOBY_TABLE, UNLOCK_LIST/SET, the LEVELFLAGS ops,
/// MOD_LIST, the file ops including FILE_RENAME, COMBO_SET/LIST/SUSPEND/ENABLE, the two AUTOSPLIT ops
/// with their UDP push, the three SAVEFILE ops over an in-memory aside buffer and the five library
/// ops of revision 1.10 over the same in-memory filesystem the file ops use, the four MANIP ops
/// of revision 1.21 over a small per-game group table, and VSH_MEMORY of revision 1.22 over a
/// figure a test sets, and PROFILE_INFO, PROFILE_ENABLE and COMBO_OVERRIDE of revision 1.24 over per-user stores a test can
/// sign users into (FakeQwarkServer.Profiles.cs). Everything else answers UNKNOWN_OP. From build 55 it also sets flags bit7,
/// UI_PAK_BAD, from the ui.pak in that filesystem, as qwark does (<see cref="UiPakBad"/>).
/// <para>
/// <see cref="UnknownGame"/> is the other session build 36 can report: a title the module has no
/// game for, where the memory ops work and every game op answers UNSUPPORTED.
/// </para>
/// </summary>
public sealed partial class FakeQwarkServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private readonly object _gate = new();

    private SessionInfo _session;
    private IPEndPoint? _telemetryTarget;
    private Task? _telemetryTask;

    /// <summary>Set by <see cref="Booting"/> and <see cref="Quitting"/>; see the two of them.</summary>
    private bool _launching;

    public FakeQwarkServer(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _session = SessionInfo.Empty with
        {
            ProtocolVersion = 1,
            QwarkVersion = 12,
            State = SessionState.Ingame,
            Game = GameId.Rac1,
            Generation = 1,
            TitleId = "NPEA00385",
            CurrentPlanet = 2,
            SelectedSlot = 0,
            PosX = 100f,
            PosY = 200f,
            PosZ = 300f,
            Readout = BuildReadouts(),
        };

        Memory = new byte[0x2000];
        for (int i = 0; i < Memory.Length; i++) Memory[i] = (byte)(i & 0xFF);
        BuildMobyTable();

        Describe = new DescribeResult(
            GameId.Rac1,
            new[] { "Cheats", "Movement" },
            new[] { "Bolts", "Health", "Ghost mode", "Armor colour", "QE offset" },
            new[]
            {
                new Feature(0, FeatureKind.Toggle, 0, 0, FeatureFlags.None, 0xFF, 0, 0, "Infinite ammo"),
                new Feature(1, FeatureKind.Toggle, 0, 0, FeatureFlags.Auto, 0xFF, 0, 0, "Fast loads"),
                new Feature(2, FeatureKind.Action, 1, 0, FeatureFlags.None, 0xFF, 0, 0, "Die"),
                new Feature(3, FeatureKind.Value, 0, 0, FeatureFlags.None, 0, 0, 99999, "Bolts"),
                new Feature(4, FeatureKind.Enum, 1, 3, FeatureFlags.None, 2, 0, 2, "Ghost mode"),
                new Feature(5, FeatureKind.Color, 1, 0, FeatureFlags.None, 3, 0, 0, "Armor colour"),

                // Revision 1.2: the two flagged ACTIONs the savefile manager drives.
                new Feature(6, FeatureKind.Action, 0, 0, FeatureFlags.SaveAside, 0xFF, 0, 0, "Set aside file"),
                new Feature(7, FeatureKind.Action, 0, 0, FeatureFlags.LoadAside, 0xFF, 0, 0, "Load set-aside file"),

                // Revision 1.3: a TOGGLE that is a game-memory byte qwark polls. No "on boot".
                new Feature(8, FeatureKind.Toggle, 0, 0, FeatureFlags.Live, 0xFF, 0, 0, "Goodies menu"),

                // A TOGGLE that patches instructions, so a platform that refuses code patches
                // (flags.NO_CODE_PATCHES) has something the panels must grey out.
                new Feature(9, FeatureKind.Toggle, 0, 0, FeatureFlags.WritesCode, 0xFF, 0, 0, "Infinite jump"),

                // Revision 1.7: a VALUE whose field is a signed halfword, unbounded because the
                // width is the range. Its readout carries the raw 0xFFFF the game holds for -1.
                new Feature(10, FeatureKind.Value, 0, 0, FeatureFlags.Signed, 4, 0, 0, "QE offset", 16),
            });

        Mods = new List<ModEntry>
        {
            new(0, ModFlags.None, 0x12345678, "crash-patch", "Crash patches", "1.0.0", "someone"),
            new(1, ModFlags.NeedsLua, 0, "flight", "Flight", "2.1.0", "someone else"),
        };

        UnlockCategories = new[] { "Weapons", "Gadgets" };

        // What the four value slots mean for this "game", as revision 1.3 has the console say.
        UnlockFields = new[]
        {
            new UnlockField("Owned", UnlockFieldKind.Flag, 0),
            new UnlockField("Level", UnlockFieldKind.Number, 8),
            new UnlockField("XP", UnlockFieldKind.Number, 0),
            new UnlockField("Ammo", UnlockFieldKind.Number, 0),
        };

        Unlocks = new List<Unlock>
        {
            // fields: bit f set = slot f is meaningful, named by UnlockFields[f].
            new(0, 0, 0b1011, new uint[] { 1, 0, 0, 40 }, "Bomb Glove"),
            new(1, 0, 0b1111, new uint[] { 1, 3, 1200, 200 }, "Blaster"),
            new(2, 0, 0b1011, new uint[] { 0, 0, 0, 0 }, "RYNO"),
            new(3, 1, 0b0001, new uint[] { 1, 0, 0, 0 }, "Heli-Pack"),
            new(4, 1, 0b0001, new uint[] { 0, 0, 0, 0 }, "Swingshot"),
        };

        for (byte planet = 0; planet < Planets.Length; planet++)
        {
            var flags = new byte[64];
            for (int i = 0; i < flags.Length; i++) flags[i] = (byte)((planet * 16 + i) & 0xFF);
            LevelFlags[planet] = flags;
        }
    }

    private static uint[] BuildReadouts()
    {
        var readouts = new uint[SessionInfo.ReadoutCount];
        readouts[0] = 1234;      // Bolts, mirrored by the VALUE feature
        readouts[1] = 40;        // Health
        readouts[2] = 1;         // Ghost mode, mirrored by the ENUM feature
        readouts[3] = 0x00CC4400; // Armor colour, mirrored by the COLOR feature
        readouts[4] = 0xFFFF;     // QE offset: the raw halfword a signed VALUE reads as -1
        return readouts;
    }

    /// <summary>
    /// Lays a small RAC1-shaped moby array into the fake process, plus the two pointer words
    /// MOBY_TABLE names. Offsets come from the layout file the client ships, not from here.
    /// </summary>
    private void BuildMobyTable()
    {
        if (_todMobyPool)
        {
            BuildTodMobyPool();
            return;
        }

        uint start = MemoryBase + MobyTableOffset;
        uint end = start + (uint)(_mobyRows * MobyStride);

        var w = new SpanWriter(Memory.AsSpan((int)MobyPointerOffset, 8));
        w.WriteU32(start);
        w.WriteU32(end);

        for (int i = 0; i < _mobyRows; i++)
        {
            var entry = Memory.AsSpan((int)MobyTableOffset + i * MobyStride, MobyStride);
            entry.Clear();

            var pos = new SpanWriter(entry[0x10..]);
            pos.WriteF32(100f + i);
            pos.WriteF32(200f + i);
            pos.WriteF32(300f + i);

            entry[0x20] = (byte)(i % 5);                                    // state
            new SpanWriter(entry[0xA6..]).WriteU16((ushort)(5000 + i * 7));  // oClass
            new SpanWriter(entry[0xB2..]).WriteU16((ushort)(1 + i));         // UID
        }
    }

    /// <summary>Where the two MOBY_TABLE pointer words live inside <see cref="Memory"/>.</summary>
    public const uint MobyPointerOffset = 0x1000;

    /// <summary>Where the moby array itself starts inside <see cref="Memory"/>.</summary>
    public const uint MobyTableOffset = 0x1100;

    public const int MobyStride = 0x100;

    public const int MobyCount = 8;

    private int _mobyRows = MobyCount;

    /// <summary>How many rows the moby array holds: <see cref="MobyCount"/> until the memory was resized.</summary>
    public int MobyRows => _mobyRows;

    /// <summary>
    /// Regrows the fake process to <paramref name="bytes"/>, refills its byte pattern and relays
    /// the moby array over whatever room is past <see cref="MobyTableOffset"/>. The 8 KB the
    /// constructor lays down is enough for the ops themselves; a test that has to watch one read
    /// be broken into pieces needs more memory than a single request can carry.
    /// </summary>
    public void SetMemorySize(int bytes)
    {
        lock (_gate)
        {
            Memory = new byte[bytes];
            for (int i = 0; i < Memory.Length; i++) Memory[i] = (byte)(i & 0xFF);
            _mobyRows = Math.Max(0, (bytes - (int)MobyTableOffset) / MobyStride);
            BuildMobyTable();
        }
    }

    /// <summary>The same, sized to hold exactly <paramref name="rows"/> mobys and nothing after them.</summary>
    public void SetMobyRows(int rows) => SetMemorySize((int)MobyTableOffset + (rows * MobyStride));

    public int Port { get; }

    public byte[] Memory { get; private set; }

    public uint MemoryBase { get; set; } = 0x300000;

    public string[] UnlockCategories { get; set; }

    /// <summary>The four value-slot descriptors UNLOCK_LIST reports, one per slot.</summary>
    public UnlockField[] UnlockFields { get; set; }

    public List<Unlock> Unlocks { get; }

    /// <summary>The concatenated flag region per planet index, as LEVELFLAGS_GET returns it.</summary>
    public Dictionary<byte, byte[]> LevelFlags { get; } = new();

    public int LevelFlagsResetCount { get; private set; }

    /// <summary>
    /// For a game whose flags are one region for every planet (ToD): the bits LEVELFLAGS_RESET clears
    /// for each planet, in LEVELFLAGS_BIT's numbering, as qwark's own table does; a planet missing from
    /// it clears nothing. Null, every other game, clears the planet's whole region.
    /// </summary>
    public Dictionary<byte, ushort[]>? LevelFlagResetBits { get; set; }

    public DescribeResult Describe { get; set; }

    public List<ModEntry> Mods { get; }

    // ------------------------------------------- 5.7, mods where code cannot be patched

    /// <summary>
    /// The mods qwark-rpcs3 has found in game memory this session, by folder name (revision 1.16).
    /// Only read while <see cref="NoCodePatches"/> is on, where they are MOD_LIST's LOADED bit: an
    /// RPCS3 patch put them there when the game booted. On a console LOADED is what MOD_LOAD did.
    /// </summary>
    public HashSet<string> ModsInGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The mods qwark-rpcs3 has not looked for yet this session: MOD_LIST's CHECKING bit, the same way.</summary>
    public HashSet<string> ModsChecking { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What MOD_PATCH hands out for a mod, by folder name, instead of what the fake would work out
    /// itself: the words of the copy the client uploaded, or made-up ones for a mod it never did.
    /// </summary>
    public Dictionary<string, PatchReply> ModPatches { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A refusal MOD_PATCH answers for a mod, by folder name: FULL for a mod too large, say.</summary>
    public Dictionary<string, Status> ModPatchStatuses { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many MOD_PATCH requests were answered with words: one per page.</summary>
    public int ModPatchCount { get; private set; }

    /// <summary>
    /// The most rows, word and byte rows together, one MOD_PATCH page carries. qwark's is what fits
    /// in a frame, <see cref="PatchPage.MaxRows"/>; a test sets a small one so that a small mod
    /// takes several pages.
    /// </summary>
    public int ModPatchRowsPerPage { get; set; } = PatchPage.MaxRows;

    /// <summary>
    /// True answers MOD_PATCH as qwark-rpcs3 did before build 52: the whole mod in one reply with 0
    /// where the page count is now, whatever page is asked for, and FULL for a mod past one frame.
    /// </summary>
    public bool ModPatchUnpaged { get; set; }

    /// <summary>
    /// Called with the page's number after each MOD_PATCH page is answered with words, under the
    /// server's lock: where a test changes the mod (or the page size) between two pages, as an
    /// upload, a rescan or another client could.
    /// </summary>
    public Action<ushort>? ModPatchPageServed { get; set; }

    private readonly List<ushort> _modPatchPages = new();

    /// <summary>The page every MOD_PATCH request asked for, oldest first.</summary>
    public ushort[] ModPatchPagesAsked()
    {
        lock (_gate) return _modPatchPages.ToArray();
    }

    /// <summary>
    /// What qwark-rpcs3 says about one mod in game memory, or about every mod it lists when
    /// <paramref name="dirName"/> is null: found there, still being looked for, or neither. Taken
    /// under the server's lock, so a test or a fake script can change it while MOD_LIST is answered.
    /// </summary>
    public void SetModPresence(string? dirName, bool loaded, bool checking)
    {
        lock (_gate)
        {
            var dirs = dirName is null ? Mods.Select(m => m.DirName).ToList() : new List<string> { dirName };
            foreach (var dir in dirs)
            {
                if (loaded) ModsInGame.Add(dir);
                else ModsInGame.Remove(dir);

                if (checking) ModsChecking.Add(dir);
                else ModsChecking.Remove(dir);
            }
        }
    }

    /// <summary>
    /// Puts the given library copies on the fake console as if the client had uploaded them in an
    /// earlier session, <c>qwark.sum</c> and all, and rescans: qwark-rpcs3's root lives on the PC
    /// and outlasts a run, so a user who has enabled mods before starts with them there.
    /// </summary>
    public void PreloadMods(IEnumerable<LocalMod> mods)
    {
        lock (_gate)
        {
            foreach (var mod in mods)
            {
                string folder = ModFolder(mod.DirName);
                Files[$"{folder}/patch.txt"] = File.ReadAllBytes(mod.PatchFile);
                foreach (var bin in mod.BinFiles)
                {
                    string local = Path.Combine(mod.Directory, bin);
                    if (File.Exists(local)) Files[$"{folder}/{bin.Replace('\\', '/')}"] = File.ReadAllBytes(local);
                }

                Files[$"{folder}/qwark.sum"] = Encoding.ASCII.GetBytes(Crc32.ToSumText(mod.Hash));
            }

            RescanUploadedMods();
        }
    }

    /// <summary>
    /// MOD_LIST's rows as this console reports them: where code cannot be patched, LOADED and
    /// CHECKING come from <see cref="ModsInGame"/> and <see cref="ModsChecking"/>.
    /// </summary>
    private ModEntry ReportedMod(ModEntry mod)
    {
        if (!NoCodePatches) return mod;

        var flags = mod.Flags & ~(ModFlags.Loaded | ModFlags.Checking);
        if (ModsInGame.Contains(mod.DirName)) flags |= ModFlags.Loaded;
        if (ModsChecking.Contains(mod.DirName)) flags |= ModFlags.Checking;
        return mod with { Flags = flags };
    }

    /// <summary>The title whose mods MOD_LIST, MOD_RESCAN and MOD_PATCH are about: the running one, or at the XMB the last one.</summary>
    private string _modTitle = "NPEA00385";

    private string ModFolder(string dirName) => $"{ModLibrary.ConsoleRoot}/{_modTitle}/{dirName}";

    /// <summary>
    /// The rows a rescan made out of uploaded files, by the name MOD_LIST carries, with the whole
    /// name of the folder each was read from. The two differ for a folder name longer than 31
    /// bytes, which qwark cuts short in its table and then cannot find the files of.
    /// </summary>
    private readonly Dictionary<string, string> _scannedFolders = new(StringComparer.Ordinal);

    /// <summary>
    /// Puts a mod folder on the fake console that no library on the PC has, as an old upload or a
    /// test's leftover would be, and rescans: <c>patch.txt</c> with the given name, version and
    /// author lines and one patch word, and <c>qwark.sum</c>. <paramref name="auto"/> sets its
    /// auto-apply flag, the way a console that has loaded it at every boot reports it.
    /// </summary>
    public void AddConsoleMod(string folder, string name, string version = "1.0", string author = "someone", bool auto = false)
    {
        lock (_gate)
        {
            string path = ModFolder(folder);
            var patch = Encoding.UTF8.GetBytes($"#- name: {name}\n#- version: {version}\n#- author: {author}\n0x00100000: 0x60000000\n");
            Files[$"{path}/patch.txt"] = patch;
            Files[$"{path}/qwark.sum"] = Encoding.ASCII.GetBytes(Crc32.ToSumText(Crc32.Finish(Crc32.Update(Crc32.Start(), patch))));
            RescanUploadedMods();

            if (!auto) return;
            string listed = ModFolderName.AsListed(folder);
            int at = Mods.FindIndex(m => string.Equals(m.DirName, listed, StringComparison.Ordinal));
            if (at >= 0) Mods[at] = Mods[at] with { Flags = Mods[at].Flags | ModFlags.Auto };
        }
    }

    /// <summary>
    /// MOD_RESCAN over the files the client uploaded: every <c>patch.txt</c> under the title's mod
    /// folder becomes a row, with the hash out of <c>qwark.sum</c> and the name, version and author
    /// out of its <c>#-</c> lines, as qwark reads them, and the folder name cut to its first 31
    /// bytes, as qwark's table keeps it. The rows the fake was made with stay, and a row keeps its
    /// place and its auto flag when its folder is read again. A row read out of a folder that is
    /// gone goes, unless the mod is loaded, which qwark leaves exactly as it was.
    /// </summary>
    private void RescanUploadedMods()
    {
        string prefix = $"{ModLibrary.ConsoleRoot}/{_modTitle}/";

        foreach (var (listedName, folder) in _scannedFolders.ToArray())
        {
            if (Files.ContainsKey($"{prefix}{folder}/patch.txt")) continue;

            int gone = Mods.FindIndex(m => string.Equals(m.DirName, listedName, StringComparison.Ordinal));
            if (gone >= 0 && Mods[gone].Loaded) continue;
            if (gone >= 0) Mods.RemoveAt(gone);
            _scannedFolders.Remove(listedName);
        }

        for (int i = 0; i < Mods.Count; i++)
        {
            if (Mods[i].Index != i) Mods[i] = Mods[i] with { Index = (byte)i };
        }

        foreach (var path in Files.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)
                                                    && p.EndsWith("/patch.txt", StringComparison.Ordinal)).ToArray())
        {
            string folder = path[prefix.Length..^"/patch.txt".Length];
            if (folder.Length == 0 || folder.Contains('/')) continue;
            string dir = ModFolderName.AsListed(folder);

            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool lua = false;
            foreach (var raw in Encoding.UTF8.GetString(Files[path]).Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int colon = line.IndexOf(':');
                if (line.StartsWith("#-", StringComparison.Ordinal) && colon > 2)
                {
                    meta[line[2..colon].Trim()] = line[(colon + 1)..].Trim();
                }
                else if (line.TrimStart().StartsWith("automation:", StringComparison.OrdinalIgnoreCase))
                {
                    lua = true;
                }
            }

            uint hash = Files.TryGetValue($"{prefix}{folder}/qwark.sum", out var sum)
                        && Crc32.TryParseSum(Encoding.ASCII.GetString(sum), out var parsed) ? parsed : 0;

            int at = Mods.FindIndex(m => string.Equals(m.DirName, dir, StringComparison.OrdinalIgnoreCase));
            if (at >= 0 && Mods[at].Loaded) continue;

            var flags = (at >= 0 ? Mods[at].Flags & ModFlags.Auto : ModFlags.None) | (lua ? ModFlags.NeedsLua : ModFlags.None);
            var row = new ModEntry((byte)(at >= 0 ? at : Mods.Count), flags, hash, dir,
                meta.TryGetValue("name", out var name) ? name : dir,
                meta.TryGetValue("version", out var version) ? version : string.Empty,
                meta.TryGetValue("author", out var author) ? author : string.Empty);

            if (at >= 0) Mods[at] = row;
            else Mods.Add(row);
            _scannedFolders[dir] = folder;
        }
    }

    /// <summary>
    /// A refusal the fake answers for an opcode, whatever the payload, before it looks at anything
    /// else: how a test makes one step of a longer job fail and watches the job stop there.
    /// </summary>
    public Dictionary<Opcode, Status> RefusedOps { get; } = new();

    /// <summary>
    /// Asked once for every request that arrives, before anything else looks at it: how a test
    /// makes the console go quiet on one request, or drop the link on it. Called on the
    /// connection's own task, so a test that counts in it uses Interlocked.
    /// </summary>
    public Func<Opcode, RequestFault>? Fault { get; set; }

    /// <summary>
    /// MOD_LOAD and MOD_UNLOAD on a console, where LOADED is qwark's own (revision 1.16 has it mean
    /// "in game memory" where code cannot be patched, and MOD_LOAD is refused there before this).
    /// The dirname is compared exactly, as qwark does. A row qwark listed under a shorter name than
    /// its folder's does not load: qwark looks for the mod's files under the shorter name.
    /// </summary>
    private (Status, byte[]?) LoadOrUnload(Opcode opcode, byte[] payload)
    {
        if (payload.Length < 32) return (Status.BadArg, null);
        string dir = SpanReader.DecodeFixed(payload.AsSpan(0, 32));

        if (opcode == Opcode.ModLoad && UsbModsOn)
        {
            var taken = TakeForLoad(dir);
            if (taken != Status.Ok) return (taken, null);
        }

        int at = Mods.FindIndex(m => string.Equals(m.DirName, dir, StringComparison.Ordinal));
        if (at < 0) return (Status.NotFound, null);
        var mod = Mods[at];

        if (opcode == Opcode.ModUnload)
        {
            if (!mod.Loaded) return (Status.NotFound, null);
            Mods[at] = mod with { Flags = mod.Flags & ~ModFlags.Loaded };
            return (Status.Ok, null);
        }

        if (mod.ParseError) return (Status.IoError, null);
        if (_scannedFolders.TryGetValue(dir, out var folder) && folder != dir) return (Status.IoError, null);

        Mods[at] = mod with { Flags = (mod.Flags | ModFlags.Loaded) & ~ModFlags.Previous };
        return (Status.Ok, null);
    }

    /// <summary>MOD_SET_AUTO: the dirname compared exactly, NOT_FOUND for a mod the table does not have.</summary>
    private (Status, byte[]?) SetModAuto(byte[] payload)
    {
        if (payload.Length < 33) return (Status.BadArg, null);
        string dir = SpanReader.DecodeFixed(payload.AsSpan(0, 32));

        int at = Mods.FindIndex(m => string.Equals(m.DirName, dir, StringComparison.Ordinal));

        // Revision 1.24: auto-load on for a mod only a USB drive has copies it in first.
        if (at < 0 && payload[32] != 0 && UsbModsOn && ScanUsb().FirstOrDefault(c => c.Row.DirName == dir) is { } copy)
        {
            if (copy.Row.Problem != UsbModProblem.None) return (Status.IoError, null);
            TakeUsb(copy);
            at = Mods.FindIndex(m => string.Equals(m.DirName, dir, StringComparison.Ordinal));
        }

        if (at < 0) return (Status.NotFound, null);

        var mod = Mods[at];
        Mods[at] = mod with { Flags = payload[32] != 0 ? mod.Flags | ModFlags.Auto : mod.Flags & ~ModFlags.Auto };
        return (Status.Ok, null);
    }

    // ------------------------------------------------------------ USB drives, revision 1.24

    /// <summary>
    /// Whether this console reads mods off its USB drives (revision 1.24, build 56): SessionInfo
    /// flags2 bit0 and MOD_USB_LIST. False plays a module from before it, which answers UNKNOWN_OP.
    /// Under <see cref="NoCodePatches"/> the bit is clear and the op UNSUPPORTED, as qwark-rpcs3 does.
    /// </summary>
    public bool ReportsUsbMods { get; set; } = true;

    /// <summary>
    /// A release module of build 56 (qwark's <c>make release</c>, PROTOCOL.md 3.1.2): it leaves out
    /// the features still being tried out, the USB mods and the per-user settings. flags2 bits 0
    /// to 3 and byte 30 stay 0, no COMBO_LIST row is overridden, and MOD_USB_LIST, PROFILE_INFO,
    /// PROFILE_ENABLE and COMBO_OVERRIDE answer UNSUPPORTED rather than a module before build 56's
    /// UNKNOWN_OP. Whatever <see cref="ReportsUsbMods"/> and <see cref="ProfilesSupported"/> say.
    /// </summary>
    public bool ReleaseModule
    {
        get { lock (_gate) return _releaseModule; }
        set
        {
            lock (_gate)
            {
                _releaseModule = value;
                SyncProfiles();
            }
        }
    }

    private bool _releaseModule;

    private bool UsbModsOn => ReportsUsbMods && !NoCodePatches && !_releaseModule;

    /// <summary>How many mods a load or an auto-load switch has copied in from a USB drive.</summary>
    public int UsbTakes { get; private set; }

    private static readonly int[] UsbPorts = { 0, 1, 2, 3, 6, 7 };

    private string UsbFolder(int port, bool rootMods, string folder) =>
        $"/dev_usb00{port}{(rootMods ? "/mods" : "/qwark/mods")}/{_modTitle}/{folder}";

    /// <summary>
    /// Puts a mod on one of the fake console's USB drives, in <c>/dev_usb00N/qwark/mods</c> or, with
    /// <paramref name="rootMods"/>, <c>/dev_usb00N/mods</c>: a patch.txt with the name, version
    /// (none when null) and author lines and one patch word.
    /// </summary>
    public void AddUsbMod(int port, string folder, string name, string? version = "1.0", string author = "someone",
        bool rootMods = false, uint word = 0x60000000)
    {
        lock (_gate)
        {
            string versionLine = version is null ? string.Empty : $"#- version: {version}\n";
            Files[$"{UsbFolder(port, rootMods, folder)}/patch.txt"] =
                Encoding.UTF8.GetBytes($"#- name: {name}\n{versionLine}#- author: {author}\n0x00100000: 0x{word:X8}\n");
        }
    }

    /// <summary>Takes one drive out: every file under <c>/dev_usb00N</c> goes.</summary>
    public void RemoveUsbDrive(int port)
    {
        lock (_gate)
        {
            string prefix = $"/dev_usb00{port}/";
            foreach (var key in Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) Files.Remove(key);
        }
    }

    private sealed record UsbCopy(UsbModEntry Row, string Folder, IReadOnlyList<string> Bins);

    /// <summary>
    /// The drives as qwark reads them: each port in turn, qwark/mods before mods, a folder with a
    /// patch.txt being a mod; of several copies of one mod a usable one, then the newest, then the
    /// first found. Caller holds the gate.
    /// </summary>
    private List<UsbCopy> ScanUsb()
    {
        var list = new List<UsbCopy>();
        foreach (int port in UsbPorts)
        {
            foreach (bool rootMods in new[] { false, true })
            {
                string prefix = UsbFolder(port, rootMods, string.Empty);
                foreach (var path in Files.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)
                                                          && p.EndsWith("/patch.txt", StringComparison.Ordinal))
                                               .OrderBy(p => p, StringComparer.Ordinal).ToArray())
                {
                    string folder = path[prefix.Length..^"/patch.txt".Length];
                    if (folder.Length == 0 || folder.Contains('/') || !ModFolderName.Fits(folder)) continue;

                    var copy = ReadUsbCopy(port, rootMods, folder);
                    int at = list.FindIndex(c => c.Row.DirName == folder);
                    if (at < 0)
                    {
                        list.Add(copy);
                        continue;
                    }

                    var have = list[at].Row;
                    bool better = have.Problem != UsbModProblem.None
                        ? copy.Row.Problem == UsbModProblem.None
                        : copy.Row.Problem == UsbModProblem.None && ModVersion.IsNewer(copy.Row.Version, have.Version);
                    if (better) list[at] = copy;
                }
            }
        }

        return list;
    }

    private UsbCopy ReadUsbCopy(int port, bool rootMods, string folder)
    {
        string path = UsbFolder(port, rootMods, folder);
        var patch = Files[$"{path}/patch.txt"];
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bins = new List<string>();
        foreach (var raw in Encoding.UTF8.GetString(patch).Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            int colon = line.IndexOf(':');
            if (line.StartsWith("#-", StringComparison.Ordinal) && colon > 2)
            {
                meta[line[2..colon].Trim()] = line[(colon + 1)..].Trim();
                continue;
            }

            string trimmed = line.Trim();
            colon = trimmed.IndexOf(':');
            if (trimmed.StartsWith('#') || colon < 0) continue;
            string key = trimmed[..colon].Trim();
            string value = trimmed[(colon + 1)..].Trim();
            if (!key.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || value.Length == 0
                || value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) continue;
            if (!bins.Contains(value, StringComparer.OrdinalIgnoreCase)) bins.Add(value);
        }

        uint state = Crc32.Update(Crc32.Start(), patch);
        var problem = UsbModProblem.None;
        foreach (var bin in bins)
        {
            if (Files.TryGetValue($"{path}/{bin}", out var body)) state = Crc32.Update(state, body);
            else problem = UsbModProblem.MissingBin;
        }

        var row = new UsbModEntry((byte)port, UsbModState.Available, rootMods ? UsbModFlags.RootMods : UsbModFlags.None,
            problem, Crc32.Finish(state), folder,
            meta.TryGetValue("name", out var name) ? name : folder,
            meta.TryGetValue("version", out var version) ? version : string.Empty,
            meta.TryGetValue("author", out var author) ? author : string.Empty);
        return new UsbCopy(row, path, bins);
    }

    /// <summary>A USB copy's row as MOD_USB_LIST sends it: its state against the console's table. Caller holds the gate.</summary>
    private UsbModEntry ReportedUsb(UsbCopy copy)
    {
        var row = copy.Row;
        if (row.Problem != UsbModProblem.None) return row with { State = UsbModState.Broken };

        int at = Mods.FindIndex(m => string.Equals(m.DirName, row.DirName, StringComparison.Ordinal));
        if (at < 0) return row with { State = UsbModState.Available };

        var mod = Mods[at];
        int? order = ModVersion.Compare(row.Version, mod.Version);
        if (order > 0)
        {
            return row with { State = UsbModState.Newer, Flags = mod.Loaded ? row.Flags | UsbModFlags.Waiting : row.Flags };
        }

        if (order < 0) return row with { State = UsbModState.Older };
        return row with { State = row.Hash == mod.Hash ? UsbModState.Same : UsbModState.Conflict };
    }

    /// <summary>
    /// What qwark does before a MOD_LOAD (PROTOCOL.md 5.7.2), without the dependencies: a mod only a
    /// drive has is copied in, a BROKEN one is IO_ERROR, and a NEWER copy of a mod that is not loaded
    /// is taken. Caller holds the gate.
    /// </summary>
    private Status TakeForLoad(string dir)
    {
        var copy = ScanUsb().FirstOrDefault(c => c.Row.DirName == dir);
        if (copy is null) return Status.Ok;

        int at = Mods.FindIndex(m => string.Equals(m.DirName, dir, StringComparison.Ordinal));
        if (at < 0)
        {
            if (copy.Row.Problem != UsbModProblem.None) return Status.IoError;
            TakeUsb(copy);
            return Status.Ok;
        }

        var reported = ReportedUsb(copy);
        if (reported.State == UsbModState.Newer && !reported.Waiting) TakeUsb(copy);
        return Status.Ok;
    }

    /// <summary>The copy: patch.txt and its .bins into the console's library, qwark.sum beside them, and a rescan.</summary>
    private void TakeUsb(UsbCopy copy)
    {
        string dst = ModFolder(copy.Row.DirName);
        foreach (var key in Files.Keys.Where(k => k.StartsWith(dst + "/", StringComparison.Ordinal)).ToArray()) Files.Remove(key);

        Files[$"{dst}/patch.txt"] = Files[$"{copy.Folder}/patch.txt"];
        foreach (var bin in copy.Bins) Files[$"{dst}/{bin}"] = Files[$"{copy.Folder}/{bin}"];
        Files[$"{dst}/qwark.sum"] = Encoding.ASCII.GetBytes(Crc32.ToSumText(copy.Row.Hash));
        UsbTakes++;
        RescanUploadedMods();
    }

    /// <summary>Whether anything is at <paramref name="path"/>: a folder made with DIR_CREATE, or one a file or folder is under.</summary>
    private bool PathExists(string path)
    {
        string prefix = path + "/";
        return Files.ContainsKey(path)
               || Directories.Any(d => d == path || d.StartsWith(prefix, StringComparison.Ordinal))
               || Files.Keys.Any(f => f.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// A mod's words the way MOD_PATCH lays them out, out of the copy the client uploaded: every
    /// cave as consecutive words from its address, then the plain words, both in patch.txt order,
    /// and the last one to three bytes of a cave whose length is not a multiple of four as single
    /// bytes. Null when there is no uploaded copy, or a cave it names is not there (IO_ERROR).
    /// </summary>
    private PatchReply? ParseUploadedMod(string dirName, out bool missingBin)
    {
        missingBin = false;
        string folder = ModFolder(dirName);
        if (!Files.TryGetValue($"{folder}/patch.txt", out var text)) return null;

        var caves = new List<PatchWord>();
        var plain = new List<PatchWord>();
        var tails = new List<PatchByte>();

        foreach (var raw in Encoding.UTF8.GetString(text).Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length < 2 || line[0] == '#') continue;

            int colon = line.IndexOf(':');
            if (colon < 0) continue;

            string key = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (!key.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || !uint.TryParse(key[2..], System.Globalization.NumberStyles.HexNumber, null, out uint address))
            {
                continue;
            }

            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (uint.TryParse(value[2..], System.Globalization.NumberStyles.HexNumber, null, out uint word))
                {
                    plain.Add(new PatchWord(address, word));
                }

                continue;
            }

            if (!Files.TryGetValue($"{folder}/{value.Replace('\\', '/')}", out var cave))
            {
                missingBin = true;
                return null;
            }

            int whole = cave.Length / 4 * 4;
            for (int i = 0; i < whole; i += 4)
            {
                caves.Add(new PatchWord(address + (uint)i, new SpanReader(cave.AsSpan(i, 4)).ReadU32()));
            }

            for (int i = whole; i < cave.Length; i++) tails.Add(new PatchByte(address + (uint)i, cave[i]));
        }

        var words = caves.Concat(plain).ToArray();
        var bytes = tails.ToArray();
        return new PatchReply(PatchReply.StampFor(words, bytes), words, bytes);
    }

    /// <summary>Made-up words for a mod the client never uploaded, different for every row.</summary>
    private static PatchReply MadeUpModPatch(int index)
    {
        uint at = 0x00100000u + (uint)index * 0x1000u;
        var words = new[] { new PatchWord(at, 0x60000000), new PatchWord(at + 4, 0x4E800020) };
        return new PatchReply(PatchReply.StampFor(words, Array.Empty<PatchByte>()), words, Array.Empty<PatchByte>());
    }

    /// <summary>Options per ENUM feature id, answered by FEATURE_OPTIONS.</summary>
    public Dictionary<byte, string[]> EnumOptions { get; } = new()
    {
        [4] = new[] { "Off", "Ghost", "Ghost and no clip" },
    };

    public string[] Planets { get; set; } = { "Veldin", "Novalis", "Aridia", "Kerwan" };

    /// <summary>
    /// The menu order PLANET_LIST sends after the names (build 53): null sends the ids in turn,
    /// which is what qwark sends for a game whose numbering is its order. Whatever this holds goes
    /// out as it is, so a test can hand the client an order that is not every index once.
    /// </summary>
    public byte[]? PlanetOrder { get; set; }

    /// <summary>False answers PLANET_LIST with the names alone, as a module before build 53 does.</summary>
    public bool SendsPlanetOrder { get; set; } = true;

    /// <summary>The first qwark build that keeps the planet selection, the reset boxes with it, per game.</summary>
    public const byte PerGamePlanetSelectionBuild = 53;

    private (byte Planet, PlanetFlags Flags) _legacyPlanetSelection;
    private readonly Dictionary<GameId, (byte Planet, PlanetFlags Flags)> _planetSelections = new();
    private GameId _selectionGame;

    /// <summary>
    /// The planet selection config.txt kept for the whole console before build 53,
    /// <c>selected.planet</c> and <c>selected.planet_flags</c>. A module from before then has
    /// nothing else, and PLANET_SELECT writes it whatever game is running; one of build 53 or later
    /// never writes it and reads it only for a game that has no selection of its own yet.
    /// </summary>
    public (byte Planet, PlanetFlags Flags) LegacyPlanetSelection
    {
        get { lock (_gate) return _legacyPlanetSelection; }
        set { lock (_gate) _legacyPlanetSelection = value; }
    }

    /// <summary>The planet and the flags the last PLANET_LOAD went to, with any 0xFF resolved, or null before one.</summary>
    public (byte Planet, PlanetFlags Flags)? LastPlanetLoad { get; private set; }

    /// <summary>What PLANET_SELECT stored for one game (build 53), or null while it has none of its own.</summary>
    public (byte Planet, PlanetFlags Flags)? PlanetSelectionOf(GameId game)
    {
        lock (_gate) return _planetSelections.TryGetValue(game, out var own) ? own : null;
    }

    /// <summary>
    /// Whose planet selection the session carries and PLANET_SELECT sets, as a module of build 53
    /// or later decides it: the running game's, and outside a game the last one that was INGAME,
    /// None before any has been. Caller holds the gate.
    /// </summary>
    private GameId SelectionGame()
    {
        if (_session.State == SessionState.Ingame && _session.Game != GameId.None) _selectionGame = _session.Game;
        return _selectionGame;
    }

    /// <summary>The planet and the flags the session reports, for the module's build. Caller holds the gate.</summary>
    private (byte Planet, PlanetFlags Flags) ReportedPlanetSelection()
    {
        if (_session.QwarkVersion < PerGamePlanetSelectionBuild) return _legacyPlanetSelection;

        var game = SelectionGame();
        if (game == GameId.None) return (0, PlanetFlags.None);
        return _planetSelections.TryGetValue(game, out var own) ? own : _legacyPlanetSelection;
    }

    /// <summary>The session as HELLO, GET_STATE and telemetry send it. Caller holds the gate.</summary>
    private SessionInfo ReportedSession()
    {
        var (planet, flags) = ReportedPlanetSelection();
        var sessionFlags = ReportsUiPakBad ? _session.Flags | SessionFlags.UiPakBad : _session.Flags;

        // Revision 1.26: a game whose module is not in reads as game 0, and says why in flags2.
        var moduleBits = GameModuleBits();
        return _session with
        {
            Game = moduleBits == SessionFlags2.None ? _session.Game : GameId.None,
            SelectedPlanet = planet,
            PlanetFlags = flags,
            Flags = sessionFlags,
            ProfileFlags = ReportedProfileFlags(),
            ProfileSeq = ProfilesLive ? _profileSeq : (byte)0,
            Flags2 = (UsbModsOn ? SessionFlags2.UsbMods : SessionFlags2.None)
                     | (DevBuild ? SessionFlags2.Dev : SessionFlags2.None)
                     | moduleBits,
                     // Revision 1.29: ToD's console menu is its own pause menu, so no NO_MENU any more.
            Flags3 = (!_reportsRunWarnings ? SessionFlags3.None
                      : SessionFlags3.RunWarnings
                        | (_runWarnings == RunWarningMode.Off ? SessionFlags3.RunWarningsOff : SessionFlags3.None)
                        | (_runWarnings == RunWarningMode.CheatsOnly ? SessionFlags3.RunWarningsCheats : SessionFlags3.None))
                     | (_reportsTelemetryRate ? SessionInfo.TelemetryRateBits(_telemetryHz) : SessionFlags3.None)
                     | (_reportsSettings133 ? SessionFlags3.Settings133 : SessionFlags3.None)
                     // Revision 1.37: Show XMB inputs, wherever there is an XMB to read, so not under RPCS3.
                     | (_reportsVshPad && (_session.Flags & SessionFlags.Emulator) == 0 ? SessionFlags3.VshPad : SessionFlags3.None),
            ModLoaded = ModBits(ModFlags.Loaded),
            ModAuto = ModBits(ModFlags.Auto),
        };
    }

    /// <summary>
    /// SessionInfo's <c>mod_loaded</c> or <c>mod_auto</c> out of the mod table, a bit at each
    /// row's index, as qwark works them out. Caller holds the gate.
    /// </summary>
    private uint ModBits(ModFlags flag)
    {
        uint bits = 0;
        foreach (var mod in Mods)
        {
            if ((mod.Flags & flag) != 0 && mod.Index < 32) bits |= 1u << mod.Index;
        }

        return bits;
    }

    /// <summary>
    /// What the console menu's Mods page (qwark build 56, a preview feature) does from the TV, with
    /// no request from any client: a mod loaded or unloaded, its auto flag set or cleared. A client
    /// sees it only in telemetry's mod bits and the next MOD_LIST.
    /// </summary>
    public void SetModFromConsole(string dirName, bool loaded, bool auto)
    {
        lock (_gate)
        {
            int at = Mods.FindIndex(m => string.Equals(m.DirName, dirName, StringComparison.Ordinal));
            if (at < 0) return;
            var flags = Mods[at].Flags & ~(ModFlags.Loaded | ModFlags.Auto);
            if (loaded) flags |= ModFlags.Loaded;
            if (auto) flags |= ModFlags.Auto;
            Mods[at] = Mods[at] with { Flags = flags };
        }
    }

    /// <summary>
    /// What AUTOSPLIT_DESCRIBE reports. Empty means the running game has no watcher, which the op
    /// answers UNSUPPORTED, exactly as a game qwark has no autosplitter for would.
    /// </summary>
    public List<AutosplitEventDesc> AutosplitDescriptors { get; set; } = new()
    {
        new AutosplitEventDesc(1, AutosplitKind.Split,
            AutosplitEventFlags.EnabledByDefault | AutosplitEventFlags.PlanetRoute, 0, "Planet entered"),

        // A split that is also a flat correction, the shape of RaC2's Protopet: seven frames of
        // cutscene come off game time just before the split goes out.
        new AutosplitEventDesc(2, AutosplitKind.Split,
            AutosplitEventFlags.EnabledByDefault | AutosplitEventFlags.Flat, 116667, "Boss defeated"),

        new AutosplitEventDesc(3, AutosplitKind.Split, AutosplitEventFlags.None, 0, "Arena entered"),

        // The two normalised pairs: RaC1's 7.56 s load timer and Deadlocked's 14.8 s quit.
        new AutosplitEventDesc(8, AutosplitKind.LoadStart, AutosplitEventFlags.Normalise, 7_560_000, "Level load"),
        new AutosplitEventDesc(9, AutosplitKind.Pause, AutosplitEventFlags.Normalise, 14_800_000, "Quit to XMB"),
    };

    /// <summary>The event ring AUTOSPLIT_EVENTS reads from, oldest first.</summary>
    public List<AutosplitEvent> AutosplitRing { get; } = new();

    /// <summary>
    /// Off makes both autosplit ops answer UNKNOWN_OP, which is what a module from before
    /// revision 1.4 does and what the client has to stop asking about.
    /// </summary>
    /// <remarks>
    /// The rows and events themselves are revision 1.5: a 32-byte descriptor with a parameter, and
    /// an event carrying milliseconds rather than ticks.</remarks>
    public bool AutosplitSupported { get; set; } = true;

    /// <summary>
    /// Whether <see cref="EmitAutosplitEvent"/> also sends the UDP push. Off lets a test put an
    /// event in the ring without announcing it, which is how a lost datagram is staged.
    /// </summary>
    public bool AutosplitPush { get; set; } = true;

    /// <summary>How many UDP copies of one event go out, one per telemetry tick (section 5.11).</summary>
    public const int AutosplitPushCopies = 3;

    private readonly List<(AutosplitEvent Event, int Left)> _autosplitPushes = new();
    private uint _autosplitSeq;

    /// <summary>
    /// The module's millisecond clock, which revision 1.5 events carry instead of a tick count.
    /// It runs from the moment the fake server was made, exactly as qwark's runs from module load.
    /// </summary>
    public uint AutosplitClockMs => (uint)_clock.ElapsedMilliseconds;

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>
    /// Appends one event to the ring the way the console's watcher would, and queues its three
    /// datagram copies when the push is on. Returns the event, sequence number and all.
    /// <para>
    /// <paramref name="timeMs"/> overrides the module clock, which is how a test or a fake script
    /// stages a load or a pause of an exact length without waiting for one.
    /// </para>
    /// </summary>
    public AutosplitEvent EmitAutosplitEvent(AutosplitKind kind, byte code = 0, uint arg = 0, uint? timeMs = null)
    {
        lock (_gate)
        {
            var ev = new AutosplitEvent(++_autosplitSeq, timeMs ?? AutosplitClockMs, kind, code, arg);
            AutosplitRing.Add(ev);
            if (AutosplitRing.Count > AutosplitEventsReply.MaxEvents) AutosplitRing.RemoveAt(0);

            // Nothing moves on the network while a game is starting or ending (section 1.1), so the
            // datagram is not sent and not queued for later: the ring is what the client catches up
            // from once the session is INGAME again.
            if (AutosplitPush && !_launching) _autosplitPushes.Add((ev, AutosplitPushCopies));
            return ev;
        }
    }

    // ------------------------------------------- 5.14, manip categories (revision 1.21)

    /// <summary>The DESCRIBE labels the fake lists under Deadlocked's Fixes heading, as build 53 does.</summary>
    public static readonly string[] ManipFixLabels = { "Crash patches", "Fix reset softlocks" };

    /// <summary>
    /// UYA's trophy reset ACTION, which build 53 lists under its Trophies heading. It deletes the
    /// console's UYA trophy record. Until qwark renamed it it was "Refresh trophy state", and for a
    /// while in build 53 "Reset trophies (freezes ~3 s)", until the reset stopped freezing the game.
    /// </summary>
    public const string TrophyResetLabel = "Reset trophies";

    /// <summary>The trophy reset's id in qwark's UYA table, which the fake gives it too.</summary>
    public const byte TrophyResetId = 21;

    /// <summary>
    /// The toggle build 53 adds beside it to make the same reset on every Veldin load, off by
    /// default. The client goes by the ids the header lists.
    /// </summary>
    public const string TrophyAutoResetLabel = "Reset trophies on Veldin load";

    /// <summary>The toggle's id in qwark's UYA table.</summary>
    public const byte TrophyAutoResetId = 39;

    /// <summary>
    /// The readout the trophy reset names as its status (revision 1.21), by the name qwark's UYA
    /// table gives it. The fake adds it after the table's own readouts; the client finds it through
    /// the reset's row and never by this name.
    /// </summary>
    public const string TrophyStatusReadoutName = "Trophy reset";

    /// <summary>
    /// The headings each game's MANIP_LIST carries, with the DESCRIBE labels of the features listed
    /// under each: Deadlocked's Fixes and UYA's Trophies, and none for the other two.
    /// </summary>
    public static (string Name, string[] Labels)[] ManipHeadersFor(GameId game) => game switch
    {
        GameId.Rac3 => new[] { ("Trophies", new[] { TrophyResetLabel, TrophyAutoResetLabel }) },
        GameId.Rac4 => new[] { ("Fixes", ManipFixLabels) },
        _ => Array.Empty<(string, string[])>(),
    };

    /// <summary>
    /// How the fake describes a feature a heading lists, when the table lacks it: its kind, its
    /// flags and the id it has in qwark's table, or null to take the next free one.
    /// </summary>
    private static (FeatureKind Kind, FeatureFlags Flags, byte? Id) ManipHeaderFeature(string label) => label switch
    {
        TrophyResetLabel => (FeatureKind.Action, FeatureFlags.None, TrophyResetId),
        TrophyAutoResetLabel => (FeatureKind.Toggle, FeatureFlags.None, TrophyAutoResetId),
        _ when label == ManipFixLabels[0] => (FeatureKind.Toggle, FeatureFlags.WritesCode, null),
        _ => (FeatureKind.Toggle, FeatureFlags.None, null),
    };

    /// <summary>
    /// The category types per game, modelled on SPEC-manips section 2: the ids, names, kinds,
    /// flags and categories, and none of the writes, which are the real module's business.
    /// </summary>
    public static ManipGroup[] ManipGroupsFor(GameId game)
    {
        const ManipGroupFlags ng = ManipGroupFlags.NgPlus;
        const ManipGroupFlags run = ManipGroupFlags.PerRun;
        const ManipGroupFlags ext = ManipGroupFlags.Extension;

        return game switch
        {
            GameId.Rac1 => new[]
            {
                new ManipGroup(1, ng | run, "NG+ (poki skip)", new[] { "NG+" }),
                new ManipGroup(2, ng | run, "NG+ (no poki skip)", new[] { "NG+" }),
                new ManipGroup(3, run, "All Missions", new[] { "All Missions" }),
                new ManipGroup(4, run, "All Checkmarks", new[] { "All Checkmarks" }),
                new ManipGroup(5, ng | run | ext, "NG+ GBSP", new[] { "NG+ GBSP" }),
            },
            GameId.Rac2 => new[]
            {
                new ManipGroup(1, ng | run, "NG+ no IMG", new[] { "NG+ no IMG" }),
                new ManipGroup(2, ng | run, "NG+", new[] { "NG+" }),
                new ManipGroup(3, run, "Any%", new[] { "Any%", "All Platinum Bolts" }),
                new ManipGroup(4, run, "100%", new[] { "Max%", "100%" }),
                new ManipGroup(5, ng | run | ext, "NG+ All Missions", new[] { "NG+ All Missions" }),
                new ManipGroup(6, ng | run | ext | ManipGroupFlags.NoChallengeCheck, "NG+ No Specials",
                    new[] { "NG+ No Specials" }),
            },
            GameId.Rac3 => new[]
            {
                new ManipGroup(1, ng, "NG+ no QE", new[] { "NG+ no QE" }),
                new ManipGroup(2, ng, "NG+", new[] { "NG+" }),
                new ManipGroup(3, ng | run | ext, "NG+ CC Early", new[] { "NG+ CC Early" }),
            },
            GameId.Rac4 => new[]
            {
                new ManipGroup(1, ng, "NG+", new[] { "NG+ no LC", "NG+" }),
            },
            _ => Array.Empty<ManipGroup>(),
        };
    }

    /// <summary>
    /// The feature table with the features <paramref name="game"/>'s headings list added where it
    /// lacks them, for a fake session moved to that game, so a headless run has something to draw
    /// under each heading: Deadlocked's two fixes (toggles, the crash patches writing code) and
    /// UYA's trophy reset button and its toggle, at qwark's ids 21 and 39 unless a feature already
    /// has one of those. The reset names a status readout, as build 53 does from revision 1.21: one
    /// called <see cref="TrophyStatusReadoutName"/>, added after the table's readouts, which reads
    /// 0, no reset this boot, until <see cref="SetTrophyStatus"/> says otherwise.
    /// </summary>
    public static DescribeResult WithManipHeaderFeatures(DescribeResult describe, GameId game)
    {
        var features = describe.Features.ToList();
        var readouts = describe.Readouts.ToList();
        foreach (var (_, labels) in ManipHeadersFor(game))
        {
            foreach (var label in labels)
            {
                // Revision 1.34: a header's rows are run-legal, and the module flags them so.
                int have = features.FindIndex(f => f.Label == label);
                if (have >= 0)
                {
                    features[have] = features[have] with { Flags2 = FeatureFlags2.RunLegal };
                    continue;
                }

                var (kind, flags, wanted) = ManipHeaderFeature(label);
                byte id = wanted is { } at && features.All(f => f.Id != at)
                    ? at
                    : (byte)(features.Count == 0 ? 0 : features.Max(f => f.Id) + 1);

                byte readout = SessionInfo.NoReadout;
                if (label == TrophyResetLabel)
                {
                    int index = readouts.IndexOf(TrophyStatusReadoutName);
                    if (index < 0 && readouts.Count < SessionInfo.ReadoutCount)
                    {
                        readouts.Add(TrophyStatusReadoutName);
                        index = readouts.Count - 1;
                    }

                    if (index >= 0) readout = (byte)index;
                }

                features.Add(new Feature(id, kind, 0, 0, flags, readout, 0, 0, label, Flags2: FeatureFlags2.RunLegal));
            }
        }

        return describe with { Features = features.ToArray(), Readouts = readouts.ToArray() };
    }

    /// <summary>
    /// Puts <paramref name="status"/> in the readout the trophy reset's row names as its status, as
    /// qwark does on every tick (revision 1.21), so the next telemetry carries it. False, with
    /// nothing changed, when the table has no trophy reset that names one, as an older module has
    /// none.
    /// </summary>
    public bool SetTrophyStatus(TrophyResetStatus status)
    {
        lock (_gate)
        {
            var reset = Array.Find(Describe.Features, f => f.Label == TrophyResetLabel && f.StatusReadout is not null);
            if (reset?.StatusReadout is not { } index) return false;

            var readouts = (uint[])_session.Readout.Clone();
            readouts[index] = status.ToWord();
            _session = _session with { Readout = readouts };
            return true;
        }
    }

    /// <summary>
    /// The groups of each game that have setup writes, as qwark's tables have them (the writes
    /// themselves are the real module's business). The wire says only whether a group has per-run
    /// writes, and what a selection or Apply now raises depends on both: all of RaC1's groups and
    /// RaC2's Any% and 100% are per-run writes alone, UYA's and Deadlocked's NG+ groups are setups
    /// alone, and the rest have both.
    /// </summary>
    public static IReadOnlySet<byte> ManipSetupGroupsFor(GameId game) => game switch
    {
        GameId.Rac2 => new HashSet<byte> { 1, 2, 5, 6 },
        GameId.Rac3 => new HashSet<byte> { 1, 2, 3 },
        GameId.Rac4 => new HashSet<byte> { 1 },
        _ => new HashSet<byte>(),
    };

    /// <summary>Off answers all four manip ops UNSUPPORTED, as a game with no groups does.</summary>
    public bool ManipsSupported { get; set; } = true;

    /// <summary>On answers all four manip ops UNKNOWN_OP, as a module older than build 53 does.</summary>
    public bool ManipsUnknown { get; set; }

    /// <summary>
    /// Whether a file is in play: the title screen and the menus have none. MANIP_APPLY is refused
    /// there with event 5, and a group picked there has its setup made at the next run's start
    /// rather than at once.
    /// </summary>
    public bool ManipFileLoaded { get; set; } = true;

    /// <summary>The loaded file's challenge counter: 0 for a fresh file, 1 and up for challenge mode.</summary>
    public byte ChallengeCounter { get; set; }

    /// <summary>How many MANIP_APPLY requests have arrived, refused ones included.</summary>
    public int ManipApplyCount { get; private set; }

    /// <summary>
    /// What the console keeps per game: the selection and the two options from its config, and
    /// what this boot has done, which a new boot forgets.
    /// </summary>
    private sealed class ManipConfig
    {
        public byte Selected;
        public bool AutoReset = true;
        public bool Remember;

        /// <summary>The boot the two below belong to.</summary>
        public uint Generation;

        /// <summary>The selected group's setup is in this boot (qwark's g_setup_done).</summary>
        public bool SetupDone;

        /// <summary>The groups announced as activated this boot (qwark's g_announced).</summary>
        public readonly HashSet<byte> Announced = new();
    }

    private readonly Dictionary<GameId, ManipConfig> _manipConfigs = new();

    /// <summary>The module's event number: never reset, across boots and games alike.</summary>
    private ushort _manipSeq;

    private ManipEventKind _manipKind;
    private byte _manipGroup;

    /// <summary>The boot the event's kind and group belong to; a new boot clears both, not the number.</summary>
    private uint _manipEventGeneration;

    /// <summary>
    /// The running game's manip config, moved to the running boot first: a new boot forgets which
    /// setups were made and which groups were announced, and the selection too unless "remember
    /// category" is on. The event's kind and group go with the boot as well, as manips_enter clears
    /// them on every INGAME entry.
    /// </summary>
    private ManipConfig ManipConfigFor(GameId game)
    {
        if (_manipEventGeneration != _session.Generation)
        {
            _manipEventGeneration = _session.Generation;
            _manipKind = ManipEventKind.None;
            _manipGroup = 0;
        }

        if (!_manipConfigs.TryGetValue(game, out var config))
        {
            config = new ManipConfig { Generation = _session.Generation };
            _manipConfigs[game] = config;
        }

        if (config.Generation != _session.Generation)
        {
            config.Generation = _session.Generation;
            config.SetupDone = false;
            config.Announced.Clear();
            if (!config.Remember) config.Selected = ManipList.None;
        }

        return config;
    }

    /// <summary>The selection and both options the fake console holds for a game.</summary>
    public (byte Selected, bool AutoReset, bool Remember) ManipOptionsFor(GameId game)
    {
        lock (_gate)
        {
            var config = ManipConfigFor(game);
            return (config.Selected, config.AutoReset, config.Remember);
        }
    }

    /// <summary>
    /// Records a new event the way the console does: the sequence number moves on, so the client
    /// shows it once. <paramref name="group"/> defaults to the running game's selection.
    /// </summary>
    public ushort RaiseManipEvent(ManipEventKind kind, byte? group = null)
    {
        lock (_gate)
        {
            var config = ManipConfigFor(_session.Game);
            return ManipEvent(kind, group ?? config.Selected);
        }
    }

    /// <summary>The event itself, under the gate.</summary>
    private ushort ManipEvent(ManipEventKind kind, byte group)
    {
        _manipSeq++;
        _manipKind = kind;
        _manipGroup = group;
        return _manipSeq;
    }

    /// <summary>
    /// A run starting, as the running game's trigger sees one (qwark's manips_file_loaded): the
    /// selected group's setup if this boot has not had it, and its per-run writes while auto-reset
    /// is on, after the challenge-mode check. Nothing happens with None selected, nor for a group
    /// with nothing due. The planet does not move: in RaC1, RaC2 and UYA a save loaded on the first
    /// planet starts a run where it is.
    /// </summary>
    public void ManipRunStart()
    {
        lock (_gate)
        {
            if (!ManipsAvailable(out var groups)) return;

            var config = ManipConfigFor(_session.Game);
            var group = Array.Find(groups, g => g.Id == config.Selected);
            if (group is null) return;

            bool setup = !config.SetupDone;
            ManipAttempt(config, group, setup, config.AutoReset);
        }
    }

    /// <summary>
    /// The running game's headings, each with the ids of its features found by label in the
    /// feature table. A label the table lacks is left out, so the heading is still there.
    /// </summary>
    private ManipHeader[] ManipHeadersOn(GameId game) =>
        ManipHeadersFor(game)
            .Select(header => new ManipHeader(header.Name, header.Labels
                .Select(label => Array.Find(Describe.Features, f => f.Label == label))
                .Where(f => f is not null)
                .Select(f => (ushort)f!.Id)
                .ToArray()))
            .ToArray();

    /// <summary>The running game's groups, or false when the four ops answer UNSUPPORTED.</summary>
    private bool ManipsAvailable(out ManipGroup[] groups)
    {
        groups = ManipGroupsFor(_session.Game);
        return ManipsSupported && _session.State == SessionState.Ingame && groups.Length > 0;
    }

    /// <summary>
    /// The challenge-mode check, both ways: an NG+ group needs a challenge-mode file and a
    /// new-game group a fresh one, unless the group skips the check. Null when the group may write.
    /// </summary>
    private ManipEventKind? ChallengeRefusal(ManipGroup group)
    {
        if (group.SkipsChallengeCheck) return null;
        if (group.IsNgPlus && ChallengeCounter == 0) return ManipEventKind.RefusedNotChallengeFile;
        if (!group.IsNgPlus && ChallengeCounter > 0) return ManipEventKind.RefusedChallengeFile;
        return null;
    }

    /// <summary>
    /// One application of a group, as qwark's attempt() makes it: the parts asked for that the
    /// group has writes in, after the challenge-mode check. A group with nothing due raises nothing;
    /// a refusal is its event and BUSY; otherwise the group's first application this boot is
    /// "activated" and every later one "applied", one event either way.
    /// </summary>
    private Status ManipAttempt(ManipConfig config, ManipGroup group, bool setup, bool perRun)
    {
        setup &= ManipSetupGroupsFor(_session.Game).Contains(group.Id);
        perRun &= group.HasPerRun;
        if (!setup && !perRun) return Status.Ok;

        if (ChallengeRefusal(group) is { } refusal)
        {
            ManipEvent(refusal, group.Id);
            return Status.Busy;
        }

        if (setup) config.SetupDone = true;

        ManipEvent(config.Announced.Add(group.Id) ? ManipEventKind.Activated : ManipEventKind.PerRunApplied, group.Id);
        return Status.Ok;
    }

    private (Status, byte[]?) HandleManips(Opcode opcode, byte[] payload)
    {
        if (ManipsUnknown) return (Status.UnknownOp, null);
        if (!ManipsAvailable(out var groups)) return (Status.Unsupported, null);

        var config = ManipConfigFor(_session.Game);
        switch (opcode)
        {
            case Opcode.ManipList:
            {
                var list = new ManipList(config.Selected, config.AutoReset, config.Remember,
                    _manipSeq, _manipKind, _manipGroup, groups, ManipHeadersOn(_session.Game));
                return (Status.Ok, list.ToBytes());
            }

            case Opcode.ManipSelect:
            {
                if (payload.Length < 1) return (Status.BadArg, null);
                byte id = payload[0];
                var group = Array.Find(groups, g => g.Id == id);
                if (id != ManipList.None && group is null) return (Status.BadArg, null);

                // The same group again is nothing: no setup rewritten, no refusal raised.
                if (id == config.Selected) return (Status.Ok, null);

                // Nothing is written or checked now, whatever is in play, as qwark's build 54 does:
                // the group's setup is due at the next run start that passes its check, or at Apply
                // now. Stepping through the groups (the console menu's Left and Right) raises nothing.
                config.Selected = id;
                config.SetupDone = false;
                return (Status.Ok, null);
            }

            case Opcode.ManipOptions:
                if (payload.Length < 2 || payload[0] > 1 || payload[1] > 1) return (Status.BadArg, null);
                config.AutoReset = payload[0] != 0;
                config.Remember = payload[1] != 0;
                return (Status.Ok, null);

            case Opcode.ManipApply:
            {
                ManipApplyCount++;
                var group = Array.Find(groups, g => g.Id == config.Selected);
                if (group is null) return (Status.Ok, null);

                if (!ManipFileLoaded)
                {
                    ManipEvent(ManipEventKind.RefusedNoFile, group.Id);
                    return (Status.Busy, null);
                }

                return (ManipAttempt(config, group, setup: true, perRun: true), null);
            }

            default:
                return (Status.UnknownOp, null);
        }
    }

    // ------------------------------------------- 5.5, the position slots

    /// <summary>How many slots a planet has, section 5.5.</summary>
    public const int PositionSlotCount = 8;

    /// <summary>
    /// How long this "game's" position blob is. POS_STORE takes exactly this many bytes and refuses
    /// every other length, the way each of qwark's games refuses anything but its own; the first
    /// twelve are the three coordinates POS_LIST reports and POS_EDIT rewrites.
    /// </summary>
    public int PositionBlobLength { get; set; } = 30;

    private readonly Dictionary<byte, byte[]?[]> _positions = new();

    /// <summary>The blob a slot of a planet holds, or null when the slot is empty.</summary>
    public byte[]? PositionBlob(byte planet, byte slot)
    {
        lock (_gate)
        {
            var slots = PositionSlotsFor(planet);
            return slot < slots.Length ? slots[slot] : null;
        }
    }

    /// <summary>
    /// The eight slots of one planet, made on first use with the two the client has always seen
    /// filled, so a planet nothing has been stored into lists exactly as it did before there were
    /// slots to keep. Callers hold <see cref="_gate"/>.
    /// </summary>
    private byte[]?[] PositionSlotsFor(byte planet)
    {
        if (_positions.TryGetValue(planet, out var slots)) return slots;

        slots = new byte[]?[PositionSlotCount];
        for (int i = 0; i < 2; i++) slots[i] = NewPositionBlob(i * 10f, i * 20f, i * 30f);
        _positions[planet] = slots;
        return slots;
    }

    /// <summary>A blob of the running length whose first three floats are the coordinates given.</summary>
    private byte[] NewPositionBlob(float x, float y, float z)
    {
        var blob = new byte[Math.Max(12, PositionBlobLength)];
        var w = new SpanWriter(blob);
        w.WriteF32(x);
        w.WriteF32(y);
        w.WriteF32(z);
        return blob;
    }

    public List<WatchEntry> Watches { get; } = new();

    public List<FreezeEntry> Freezes { get; } = new();

    /// <summary>
    /// The console's combos. Revision 1.22: the console menu's has its mask before anybody sets
    /// one, as on a console, so COMBO_LIST has an entry for it from the start. Revision 1.24: these
    /// are the shared masks, which COMBO_SET always writes; an active profile's overrides
    /// (COMBO_OVERRIDE) are laid over them in COMBO_LIST.
    /// </summary>
    public Dictionary<ComboAction, uint> Combos { get; } = new()
    {
        [ComboAction.OpenConsoleMenu] = ComboDefaults.OpenConsoleMenu,
    };

    /// <summary>
    /// Revision 1.34 (qwark build 59): the page combos, one per page of the Trainer, actions 7 on in
    /// this order, which COMBO_LIST lists after the first seven and names after its entries, as
    /// qwark's net.c does. Clear it to play a module before them: seven entries and no names, and
    /// COMBO_SET and COMBO_OVERRIDE of action 7 on BAD_ARG.
    /// </summary>
    public List<string> ComboPages { get; } = new() { "Game", "Cheats", "Planets", "Manips", "Unlocks", "Mods", "Save files" };

    /// <summary>The first page combo's action, qwark's COMBO_PAGE_FIRST.</summary>
    public const byte FirstPageCombo = 7;

    /// <summary>One past the module's last combo action: seven, and the page combos after them.</summary>
    private int ComboCount => FirstPageCombo + ComboPages.Count;

    /// <summary>
    /// The last COMBO_SUSPEND the client sent: true while it is holding the combos off, which is
    /// what the Combos panel does for the length of a capture. Null until one arrives, so a test
    /// can tell "never asked" from "asked and resumed".
    /// </summary>
    public bool? CombosSuspended { get; private set; }

    /// <summary>
    /// The console's combo switch, COMBO_ENABLE of revision 1.12. On by default, as a fresh
    /// config is; off sets flags bit3 in the info block HELLO and GET_STATE return and in every
    /// telemetry packet, which is the only way the client ever learns about it.
    /// </summary>
    public bool CombosEnabled
    {
        get => (Session.Flags & SessionFlags.CombosOff) == 0;
        set => SetSessionFlag(SessionFlags.CombosOff, !value);
    }

    /// <summary>
    /// The console menu's Help row, MENU_HELP of revision 1.23: on by default, as a fresh config
    /// is; off sets flags bit6, which is all the client ever reads of it. A fake set to
    /// <see cref="NoCodePatches"/> answers MENU_HELP UNSUPPORTED, as qwark-rpcs3 does.
    /// </summary>
    public bool MenuHelp
    {
        get => (Session.Flags & SessionFlags.MenuHelpOff) == 0;
        set => SetSessionFlag(SessionFlags.MenuHelpOff, !value);
    }

    /// <summary>
    /// Revision 1.30: whether this fake has the run-start warnings (SessionInfo flags3 bit0, RUN_WARN
    /// answered). On by default, as every module from the revision; off is an older module, whose
    /// byte 31 is a pad byte and which answers RUN_WARN UNKNOWN_OP.
    /// </summary>
    public bool ReportsRunWarnings
    {
        get { lock (_gate) return _reportsRunWarnings; }
        set { lock (_gate) _reportsRunWarnings = value; }
    }

    private bool _reportsRunWarnings = true;

    /// <summary>The console's <c>run.warnings</c> (RUN_WARN): on by default, as a fresh config is; off sets flags3 bit1.</summary>
    public bool RunWarnings
    {
        get { lock (_gate) return _runWarnings != RunWarningMode.Off; }
        set { lock (_gate) _runWarnings = value ? RunWarningMode.ModsAndCheats : RunWarningMode.Off; }
    }

    /// <summary>The console's <c>run.warnings</c> with its third value (revision 1.33): cheats only sets flags3 bit6.</summary>
    public RunWarningMode RunWarningMode
    {
        get { lock (_gate) return _runWarnings; }
        set { lock (_gate) _runWarnings = value; }
    }

    private RunWarningMode _runWarnings = RunWarningMode.ModsAndCheats;

    /// <summary>
    /// Revision 1.33: whether this fake has the revision's settings (SessionInfo flags3 bit5): RUN_WARN
    /// takes 2, and REBOOT_APPLY is answered. On by default; off is a module before it, which answers
    /// RUN_WARN 2 BAD_ARG and REBOOT_APPLY UNKNOWN_OP.
    /// </summary>
    public bool ReportsSettings133
    {
        get { lock (_gate) return _reportsSettings133; }
        set { lock (_gate) _reportsSettings133 = value; }
    }

    private bool _reportsSettings133 = true;

    /// <summary>The console's <c>reboot.apply</c> (REBOOT_APPLY): Ask by default, as a fresh config is.</summary>
    public RebootApplyMode RebootApply
    {
        get { lock (_gate) return _rebootApply; }
        set { lock (_gate) _rebootApply = value; }
    }

    private RebootApplyMode _rebootApply = RebootApplyMode.Ask;

    /// <summary>The toggles of the previous-session record (PREVIOUS_LIST); the fake keeps no mods, freezes or patches in it.</summary>
    private ulong _previousToggles;

    /// <summary>
    /// A same-game reboot as qwark has it (PROTOCOL.md 4.1 and 5.10.4): the generation moves, the
    /// toggles flagged on boot come back on, and every other toggle that was on goes into the
    /// previous-session record, which <see cref="RebootApply"/> decides: Always turns them back on
    /// here, Never drops them, and Ask leaves them pending (flags bit0) while a client is
    /// connected and drops them while none is.
    /// </summary>
    public void RebootSameGame()
    {
        lock (_gate)
        {
            var session = _session;
            ulong previous = session.ToggleState & ~session.ToggleAuto;
            ulong on = session.ToggleAuto;

            if (_rebootApply == RebootApplyMode.Always) on |= previous;
            if (_rebootApply != RebootApplyMode.Ask || _clients.IsEmpty) previous = 0;
            _previousToggles = previous;

            Session = session with
            {
                Generation = session.Generation + 1,
                ToggleState = on,
                Flags = previous != 0 ? session.Flags | SessionFlags.PreviousPending : session.Flags & ~SessionFlags.PreviousPending,
            };
        }
    }

    /// <summary>The previous-session record is answered or gone: the pending flag goes with it.</summary>
    private void ClearPrevious()
    {
        _previousToggles = 0;
        _session = _session with { Flags = _session.Flags & ~SessionFlags.PreviousPending };
    }

    /// <summary>
    /// Revision 1.32: whether this fake has the telemetry rate (SessionInfo flags3 bit2, TELEMETRY_RATE
    /// answered). On by default, as every module from the revision; off is an older module, which
    /// sends at 30 Hz and answers TELEMETRY_RATE UNKNOWN_OP.
    /// </summary>
    public bool ReportsTelemetryRate
    {
        get { lock (_gate) return _reportsTelemetryRate; }
        set { lock (_gate) _reportsTelemetryRate = value; }
    }

    private bool _reportsTelemetryRate = true;

    /// <summary>
    /// Revision 1.37: whether this fake has Show XMB inputs (SessionInfo flags3 bit7, VSH_PAD answered).
    /// On by default, as every module from the revision; off is an older module, which answers VSH_PAD
    /// UNKNOWN_OP. Under an emulator the bit is clear whatever this says, as qwark-rpcs3's is.
    /// </summary>
    public bool ReportsVshPad
    {
        get { lock (_gate) return _reportsVshPad; }
        set { lock (_gate) _reportsVshPad = value; }
    }

    private bool _reportsVshPad = true;

    /// <summary>The console's <c>vshpad.enabled</c> (VSH_PAD), Show XMB inputs: on by default, as a fresh config is.</summary>
    public bool ShowXmbInputs
    {
        get { lock (_gate) return _showXmbInputs; }
        set { lock (_gate) _showXmbInputs = value; }
    }

    private bool _showXmbInputs = true;

    /// <summary>
    /// The console's <c>telemetry.hz</c> (TELEMETRY_RATE): 60 by default, as a fresh config is since
    /// qwark revision 1.33. A TELEMETRY_RATE also sets <see cref="TelemetryInterval"/> to match, so
    /// the packets arrive at the rate asked for, as far as this PC's timers allow; until one does,
    /// the fake keeps its own 33 ms pace, which no test of the reported rate depends on.
    /// </summary>
    public int TelemetryHz
    {
        get { lock (_gate) return _telemetryHz; }
        set { lock (_gate) _telemetryHz = value; }
    }

    private int _telemetryHz = 60;

    /// <summary>The console's filesystem, as far as the file ops are concerned.</summary>
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public List<string> Directories { get; } = new();

    /// <summary>
    /// What FILE_WRITE answers instead of writing the chunk. <see cref="Status.Ok"/>, the default,
    /// writes it. Anything else fails every write while it is set, which is how an upload that dies
    /// part way through — the file open, truncated, and no bytes in it — is staged for a test.
    /// </summary>
    public Status FileWriteStatus { get; set; } = Status.Ok;

    /// <summary>Every FEATURE_TRIGGER id, in order, so a test can see which action a flow fired.</summary>
    public List<byte> Triggered { get; } = new();

    /// <summary>
    /// The savefile helper's aside buffer, revision 1.9. SAVEFILE_READ and SAVEFILE_WRITE move
    /// bytes in and out of this; the SAVE_ASIDE action fills it with
    /// <see cref="SaveAsideContent"/>, as the game's own helper would.
    /// <para>
    /// Small on purpose: a console's is one or two megabytes, and a test that moved that much
    /// through a loopback socket for every case would be slow for no gain. It is still several
    /// chunks of <see cref="QwarkClient.SaveFileChunkSize"/>, which is what the chunking needs to
    /// be exercised.
    /// </para>
    /// </summary>
    public byte[] SaveFileBuffer { get; private set; } = new byte[200 * 1024];

    /// <summary>What the game "sets aside" when the SAVE_ASIDE action fires.</summary>
    public byte[] SaveAsideContent { get; set; } = BuildSaveAsideContent(200 * 1024);

    /// <summary>False makes SAVEFILE_INFO answer OK with `supported` 0: a game with no helper.</summary>
    public bool SaveFileSupported { get; set; } = true;

    /// <summary>
    /// True makes every savefile op answer UNSUPPORTED, which is what a module before revision 1.15
    /// did on a platform that cannot patch code (section 5.12).
    /// </summary>
    public bool SaveFileUnsupported { get; set; }

    /// <summary>
    /// Whether the RPCS3 patch put qwark's helper into the game at this boot (revision 1.15). Only
    /// read while <see cref="NoCodePatches"/> is on, where it is SAVEFILE_INFO's <c>installed</c>
    /// byte and the ops that need the helper answer UNSUPPORTED without it. On a console the fake
    /// helper is always in, as the real one is after its first use.
    /// </summary>
    public bool SaveFileHelperInstalled { get; set; }

    /// <summary>
    /// Revision 1.28: the game's savefile "helper" is its own save system, driven by data
    /// writes, as Tools of Destruction's is. SAVEFILE_INFO then says installed on every platform and
    /// SAVEFILE_PATCH has nothing to hand out (UNSUPPORTED).
    /// </summary>
    public bool SaveFileOwnSystem { get; set; }

    /// <summary>
    /// The words SAVEFILE_PATCH hands out for the running game: made up, and only ever copied into
    /// an RPCS3 patch file by the client, which is all a test needs of them.
    /// </summary>
    public PatchWord[] SaveFilePatchWords { get; set; } =
    {
        new(0x000F0000, 0x9421FFF0),
        new(0x000F0004, 0x7C0802A6),
        new(0x000F0008, 0x4E800020),
        new(0x0004A2C8, 0x480A5D39),
    };

    /// <summary>The single bytes SAVEFILE_PATCH hands out: three request bytes cleared, as qwark's are.</summary>
    public PatchByte[] SaveFilePatchBytes { get; set; } =
    {
        new(0x010CD71D, 0x00),
        new(0x010CD71E, 0x00),
        new(0x010CD71F, 0x00),
    };

    /// <summary>
    /// The stamp SAVEFILE_PATCH carries: a CRC-32 over every reply byte after the stamp field, the
    /// word pairs, the byte list's header and its entries, as qwark computes it.
    /// </summary>
    public uint SaveFilePatchStamp
    {
        get => PatchReply.StampFor(SaveFilePatchWords, SaveFilePatchBytes);
    }

    // ------------------------------------------- 3, the console menu's ui.pak (revision 1.23)

    /// <summary>The first module build that checks <see cref="UiPak.ConsolePath"/> and sets flags bit7.</summary>
    public const byte UiPakBuild = 55;

    /// <summary>
    /// What the fake module made of its pak the last time it looked. The real one looks at module
    /// start, just after a file op on the pak's path and at each game's menu install; this one at
    /// <see cref="Start"/> and <see cref="RestartModule"/>, after the same file ops, and when the
    /// session moves to another build or a new generation. A test that writes <see cref="Files"/>
    /// directly sees the flag move at the next of those, as it would against a console.
    /// </summary>
    private bool _uiPakBad;

    /// <summary>
    /// A pak this fake counts as good for <paramref name="build"/>: the 32-byte header (magic
    /// QPAK, format 1, header size 32, the build) and filler up to <paramref name="length"/>. The
    /// real module compares the pak with the one it was built with; the fake reads the header
    /// alone, so a pak naming its build is a good one and anything else is not.
    /// </summary>
    public static byte[] UiPakFor(byte build, int length = 4096)
    {
        var pak = new byte[Math.Max(length, UiPak.HeaderSize)];
        for (int i = UiPak.HeaderSize; i < pak.Length; i++) pak[i] = (byte)(i * 13 + build);

        var w = new SpanWriter(pak);
        w.WriteBytes(UiPak.Magic);
        w.WriteU16(1);
        w.WriteU16(UiPak.HeaderSize);
        w.WriteU32(build);
        pak.AsSpan(12, UiPak.HeaderSize - 12).Clear();
        return pak;
    }

    /// <summary>
    /// Puts a good pak for this fake's build, or for <paramref name="build"/>, where the module
    /// reads it. Before <see cref="Start"/> that is a console that starts with its pak in place;
    /// leaving it out is one that starts without.
    /// </summary>
    public void PutUiPak(byte? build = null)
    {
        lock (_gate) Files[UiPak.ConsolePath] = UiPakFor(build ?? _session.QwarkVersion);
    }

    /// <summary>
    /// The module refuses every pak, as one built from other sources under the same number would
    /// be refused. Taken at the module's next look, like a change to <see cref="Files"/>.
    /// </summary>
    public bool RejectsUiPak { get; set; }

    /// <summary>
    /// flags bit7 as every session block this fake sends carries it: the last look found no good
    /// pak, the build is one that looks (<see cref="UiPakBuild"/> or later), and the fake is not
    /// in its RPCS3 shape (<see cref="Emulator"/> or <see cref="NoCodePatches"/>), where qwark-rpcs3
    /// never sets it. A test can still set the bit by hand in <see cref="Session"/>'s flags.
    /// </summary>
    public bool UiPakBad
    {
        get { lock (_gate) return ReportsUiPakBad; }
    }

    private bool ReportsUiPakBad =>
        _uiPakBad
        && _session.QwarkVersion >= UiPakBuild
        && (_session.Flags & (SessionFlags.Emulator | SessionFlags.NoCodePatches)) == 0;

    /// <summary>
    /// The module started again, as after the console's restart: on <paramref name="build"/> when
    /// one is given, with a good staged pak (<see cref="UiPak.StagedPath"/>) moved into place and
    /// the pak looked at. Connections are left alone; <see cref="DropClients"/> is the restart's
    /// other half, for a test that wants it.
    /// </summary>
    public void RestartModule(byte? build = null)
    {
        lock (_gate)
        {
            if (build is { } next) _session = _session with { QwarkVersion = next };
            StartModuleUiPak();
        }
    }

    private bool GoodUiPak(byte[] pak) =>
        !RejectsUiPak && UiPak.TryReadBuild(pak, out int build) && build == _session.QwarkVersion;

    /// <summary>Under <see cref="_gate"/>: what qwark does at module start, the staged pak first.</summary>
    private void StartModuleUiPak()
    {
        if (Files.TryGetValue(UiPak.StagedPath, out var staged) && GoodUiPak(staged))
        {
            Files.Remove(UiPak.ConsolePath);
            Files[UiPak.ConsolePath] = staged;
            Files.Remove(UiPak.StagedPath);
        }

        CheckUiPak();
    }

    /// <summary>Under <see cref="_gate"/>: the module's look at its pak.</summary>
    private void CheckUiPak() =>
        _uiPakBad = !Files.TryGetValue(UiPak.ConsolePath, out var pak) || !GoodUiPak(pak);

    // ------------------------------------------- 5.1, the VSH's free memory (revision 1.22)

    private VshMemoryInfo? _vshMemory;

    /// <summary>
    /// What VSH_MEMORY answers with, and flags.VSH_MEMORY with it. Null, the default, is a console
    /// that cannot read the figure (qwark-rpcs3, or qwark-host before its <c>vshmem</c> command):
    /// bit5 is clear in every session block this server sends and the op answers UNSUPPORTED. Set,
    /// bit5 is set in HELLO, GET_STATE and every telemetry packet, and the op answers OK with these
    /// bytes, in any session state. A module from before the op is <see cref="RefusedOps"/> with
    /// UNKNOWN_OP.
    /// </summary>
    public VshMemoryInfo? VshMemory
    {
        get { lock (_gate) return _vshMemory; }
        set
        {
            lock (_gate)
            {
                _vshMemory = value;
                SetSessionFlag(SessionFlags.VshMemory, value is not null);
            }
        }
    }

    // ------------------------------------------- 5.3, code switches (revision 1.17)

    /// <summary>
    /// flags.CODE_SWITCHES: qwark-rpcs3 has found the running game's code switches in memory, so the
    /// WRITES_CODE features work under <see cref="NoCodePatches"/> through their flag bytes. The
    /// real one only ever sets it there; a test is free to set it anywhere.
    /// </summary>
    public bool CodeSwitches
    {
        get => (Session.Flags & SessionFlags.CodeSwitches) != 0;
        set => SetSessionFlag(SessionFlags.CodeSwitches, value);
    }

    /// <summary>False makes SWITCH_PATCH answer UNSUPPORTED, as for a game that has no switches.</summary>
    public bool CodeSwitchesSupported { get; set; } = true;

    /// <summary>True makes SWITCH_PATCH answer UNKNOWN_OP, as a module from before revision 1.17 does.</summary>
    public bool SwitchPatchUnknown { get; set; }

    /// <summary>What SWITCH_PATCH hands out instead of the made-up switches of <see cref="SwitchPatchFor"/>.</summary>
    public PatchReply? SwitchPatch { get; set; }

    /// <summary>The raw payload SWITCH_PATCH answers with instead of a well-formed reply, for a test of a truncated one.</summary>
    public byte[]? SwitchPatchPayload { get; set; }

    /// <summary>How many SWITCH_PATCH requests were answered with words.</summary>
    public int SwitchPatchCount { get; private set; }

    /// <summary>
    /// Made-up code switches for <paramref name="game"/>, shaped the way qwark's are: for every
    /// WRITES_CODE feature a six-word trampoline in a cave (load the feature's flag byte, test it,
    /// the patched instruction, the branch back), then the branch word at each patched site, then
    /// one flag byte per feature cleared at load. Every game gets its own addresses, so switching
    /// games changes the words. Nothing reads them but the client, which copies them into a file.
    /// </summary>
    public static PatchReply SwitchPatchFor(GameId game, IEnumerable<Feature> features)
    {
        (uint cave, uint site, uint flags) = game switch
        {
            GameId.Rac2 => (0x001A8000u, 0x0014C000u, 0x0147F000u),
            GameId.Rac3 => (0x0022C000u, 0x0019A000u, 0x014A2000u),
            GameId.Rac4 => (0x00672000u, 0x00215000u, 0x00B4C000u),
            _ => (0x000F2000u, 0x0004B000u, 0x010CE000u),
        };

        var trampolines = new List<PatchWord>();
        var branches = new List<PatchWord>();
        var bytes = new List<PatchByte>();
        uint n = 0;
        foreach (var feature in features.Where(f => f.WritesCode))
        {
            uint at = cave + n * 0x18;
            uint patched = site + n * 0x100;
            uint flag = flags + n;
            uint high = (flag + 0x8000) >> 16;

            trampolines.Add(new PatchWord(at, 0x3D600000 | high));                  // lis r11, flag@ha
            trampolines.Add(new PatchWord(at + 4, 0x896B0000 | (flag & 0xFFFF)));   // lbz r11, flag@l(r11)
            trampolines.Add(new PatchWord(at + 8, 0x2C0B0000));                     // cmpwi r11, 0
            trampolines.Add(new PatchWord(at + 12, 0x41820008));                    // beq +8
            trampolines.Add(new PatchWord(at + 16, 0x60000000));                    // the cheat's instruction
            trampolines.Add(new PatchWord(at + 20, Branch(at + 20, patched + 4)));  // b back

            branches.Add(new PatchWord(patched, Branch(patched, at)));
            bytes.Add(new PatchByte(flag, 0));
            n++;
        }

        var words = trampolines.Concat(branches).ToArray();
        var cleared = bytes.ToArray();
        return new PatchReply(PatchReply.StampFor(words, cleared), words, cleared);
    }

    private static uint Branch(uint from, uint to) => 0x48000000u | ((to - from) & 0x03FFFFFCu);

    /// <summary>
    /// True while the ops that run the game's helper have none to run: a platform that cannot patch
    /// code, before revision 1.15 at all and since then until the RPCS3 patch has put it in.
    /// </summary>
    private bool SaveFileHelperMissing => SaveFileUnsupported || (NoCodePatches && !SaveFileHelperInstalled && !SaveFileOwnSystem);

    /// <summary>What SAVEFILE_INFO reports for the helper's own byte.</summary>
    public bool SaveFileRunning { get; set; } = true;

    /// <summary>
    /// How many SAVEFILE_INFO polls a request stays outstanding for, standing in for the frame
    /// or two a console's helper takes to notice it. 1 is answered on the first poll.
    /// </summary>
    public int SaveFilePendingPolls { get; set; } = 1;

    /// <summary>The bytes the aside buffer held when the LOAD_ASIDE action last fired.</summary>
    public byte[]? LoadedSaveFile { get; private set; }

    /// <summary>
    /// Every savefile step the client took, in the order it took them: <c>write &lt;offset&gt;</c>
    /// for each SAVEFILE_WRITE and <c>set-aside</c> or <c>load</c> for each flagged ACTION. A test
    /// reads this to check that a load fills the buffer front to back and only then asks the game
    /// to take it.
    /// </summary>
    public List<string> SaveFileOrder { get; } = new();

    /// <summary>
    /// When set, SAVEFILE_READ answers BUSY from this offset on: the console that stops answering
    /// part way through a save, which is what a torn .sav used to come from.
    /// </summary>
    public uint? SaveFileReadFailsFrom { get; set; }

    private int _setAsidePending;
    private int _loadPending;

    // ------------------------------------------- 5.13, the library on the console

    /// <summary>
    /// How many SAVEFILE_INFO polls a STORE or a RESTORE copy takes. The console moves 128 KB a
    /// tick; here it moves a fraction of the file per poll, which is enough for a client's
    /// progress reporting and its wait loop to be exercised. Two means one poll of partway.
    /// </summary>
    public int SaveFileTransferPolls { get; set; } = 2;

    /// <summary>
    /// Forces the console's next transfer to end with this error instead of doing its work, which
    /// is how the client's error surface is checked without breaking anything else.
    /// </summary>
    public SaveFileError SaveFileTransferError { get; set; } = SaveFileError.None;

    /// <summary>
    /// What the running game says when it is asked whether a save can be taken or put back, for as
    /// long as it is set. <see cref="SaveFileError.NotIdle"/> (build 43) is a game that is not
    /// sitting still, and refuses both actions, STORE and RESTORE; <see cref="SaveFileError.NoSave"/>
    /// (build 53) is one with no save yet, and refuses both actions and STORE (since qwark build 61
    /// only Tools of Destruction's set-aside and STORE are refused so, and the other games' loads
    /// with nothing set aside);
    /// <see cref="SaveFileError.NoUiPak"/> (build 56) is a console whose ui.pak cannot give it the
    /// helper, and refuses both actions, STORE and RESTORE. A refusal is BUSY with SAVEFILE_INFO's
    /// error set, and raises nothing at the game.
    /// </summary>
    public SaveFileError SaveFileRefusal { get; set; } = SaveFileError.None;

    /// <summary>
    /// Revision 1.29: the <c>why</c> SAVEFILE_INFO carries beside a refusal or a forced transfer
    /// error (<see cref="SaveFileRefusal"/>, <see cref="SaveFileTransferError"/>), as a game whose
    /// save system the console drives (Tools of Destruction) answers. None, every other game's.
    /// </summary>
    public SaveFileReason SaveFileRefusalReason { get; set; } = SaveFileReason.None;

    /// <summary>Every STORE and RESTORE the console was asked for, in order.</summary>
    public List<string> SaveFileLibraryOrder { get; } = new();

    /// <summary>Where the console keeps the library for the running title.</summary>
    public string SaveFileRoot => $"{QwarkClient.SaveFileConsoleRoot}/{Session.TitleId}";

    private int _transferPolls;
    private int _transferTotalPolls;
    private uint _transferDone;
    private uint _transferTotal;
    private SaveFileError _transferError;
    private SaveFileReason _transferReason;
    private Action? _transferEffect;

    private bool TransferRunning => _transferPolls > 0 || _setAsidePendingForTransfer;

    private bool _setAsidePendingForTransfer;

    /// <summary>
    /// The console's own copy, one poll at a time. A STORE waits for the game's helper first, so
    /// the set-aside is counted down before a byte of the copy moves.
    /// </summary>
    private void AdvanceTransfer()
    {
        if (_setAsidePendingForTransfer)
        {
            if (_setAsidePending > 0) return;
            _setAsidePendingForTransfer = false;
        }

        if (_transferPolls <= 0) return;

        _transferPolls--;
        _transferDone = _transferTotalPolls <= 0
            ? _transferTotal
            : (uint)((long)_transferTotal * (_transferTotalPolls - _transferPolls) / _transferTotalPolls);

        if (_transferPolls > 0) return;

        if (SaveFileTransferError != SaveFileError.None)
        {
            _transferError = SaveFileTransferError;
            _transferReason = SaveFileRefusalReason;
            SaveFileTransferError = SaveFileError.None;
            return;
        }

        _transferDone = _transferTotal;
        _transferEffect?.Invoke();
        _transferEffect = null;
    }

    private void BeginTransfer(uint total, bool waitForSetAside, Action effect)
    {
        _transferTotalPolls = Math.Max(1, SaveFileTransferPolls);
        _transferPolls = _transferTotalPolls;
        _transferDone = 0;
        _transferTotal = total;
        _transferError = SaveFileError.None;
        _transferReason = SaveFileReason.None;
        _transferEffect = effect;
        _setAsidePendingForTransfer = waitForSetAside;
        if (waitForSetAside) _setAsidePending = Math.Max(1, SaveFilePendingPolls);
    }

    private string SaveFilePath(string category, string name) => $"{SaveFileRoot}/{category}/{name}";

    /// <summary>The categories: every folder directly under the title, however it came to exist.</summary>
    private string[] SaveFileCategories()
    {
        var prefix = SaveFileRoot + "/";
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in Directories)
        {
            if (!directory.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = directory[prefix.Length..];
            if (rest.Length == 0 || rest.Contains('/')) continue;
            names.Add(rest);
        }

        foreach (var file in Files.Keys)
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int slash = file[prefix.Length..].IndexOf('/');
            if (slash > 0) names.Add(file[prefix.Length..][..slash]);
        }

        return names.ToArray();
    }

    /// <summary>
    /// The saves in one category. Only <c>.sav</c> files are listed; the CRC comes from the
    /// <c>.sum</c> sidecar when there is one and is computed and written out when there is not,
    /// exactly as qwark does for a file the client uploaded.
    /// </summary>
    private ConsoleSaveFile[] SaveFileList(string category)
    {
        var prefix = $"{SaveFileRoot}/{category}/";
        var rows = new List<ConsoleSaveFile>();

        foreach (var (path, content) in Files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;

            var name = path[prefix.Length..];
            if (name.Contains('/') || !name.EndsWith(SaveFileLibrary.Extension, StringComparison.Ordinal)) continue;

            uint crc;
            if (Files.TryGetValue(path + QwarkClient.SaveFileSumExtension, out var sum)
                && Crc32.TryParseSum(Encoding.ASCII.GetString(sum), out var parsed))
            {
                crc = parsed;
            }
            else
            {
                crc = Crc32.Compute(content);
                Files[path + QwarkClient.SaveFileSumExtension] =
                    Encoding.ASCII.GetBytes(Crc32.ToSumText(crc));
            }

            rows.Add(new ConsoleSaveFile(name, (uint)content.Length, crc));
        }

        return rows.ToArray();
    }

    private static byte[] BuildSaveAsideContent(int size)
    {
        var bytes = new byte[size];
        for (int i = 0; i < size; i++) bytes[i] = (byte)(i * 31 + 7);
        return bytes;
    }

    public int ModRescanCount { get; private set; }

    public int HeartbeatCount { get; private set; }

    public int HelloCount { get; private set; }

    /// <summary>
    /// The build ID HELLO carries after SessionInfo (revision 1.24, PROTOCOL.md 3.1.1); 0, no ID,
    /// out of the box. A test module sets <see cref="SessionFlags2.Dev"/> in the session as well.
    /// </summary>
    public uint HelloBuildId { get; set; }

    /// <summary>HELLO answers SessionInfo alone, as a module before revision 1.24 does.</summary>
    public bool HelloWithoutBuildId { get; set; }

    /// <summary>The module is a test build: SessionInfo <c>flags2</c> bit4 DEV (revision 1.24).</summary>
    public bool DevBuild { get; set; }

    /// <summary>
    /// How many times DESCRIBE was asked. The client keeps what a game described for as long as
    /// the same game keeps coming back, so this is how a test tells a re-read from a reuse.
    /// </summary>
    public int DescribeCount { get; private set; }

    public int SubscribeCount { get; private set; }

    /// <summary>Every GET_STATE the client asked for: its fallback when UDP telemetry is not arriving.</summary>
    public int GetStateCount { get; private set; }

    /// <summary>
    /// Stops the UDP telemetry and leaves everything else alone, the way a network that loses the
    /// packets does: the connection, the subscription and GET_STATE all carry on.
    /// </summary>
    public bool TelemetryMuted { get; set; }

    public TimeSpan TelemetryInterval { get; set; } = TimeSpan.FromMilliseconds(33);

    /// <summary>Walks pad_mask through the buttons and sweeps the sticks, so the input display has something to draw.</summary>
    public bool AnimateInput { get; set; } = true;

    public SessionInfo Session
    {
        get { lock (_gate) return _session; }
        set
        {
            lock (_gate)
            {
                // Another build is another module, and a new generation a game whose menu install
                // looks at the pak: either way the module has looked at it again.
                bool look = value.QwarkVersion != _session.QwarkVersion || value.Generation != _session.Generation;
                bool booted = value.Generation != _session.Generation;
                _session = value;
                if (look) CheckUiPak();

                // A new generation is a boot, which takes a staged game module (revision 1.26).
                if (booted) AdoptStagedGameModule();

                // A session moved by hand to anything but BOOTING or QUITTING has finished
                // launching, so the refusals below stop with it: the two ways of driving this
                // server cannot end up disagreeing about whether a game is on its way in.
                if (_session.State is not (SessionState.Booting or SessionState.Quitting)) _launching = false;

                // The same for a session moved to a game the module knows: it describes that one,
                // so the game ops answer again.
                if (_session.Game != GameId.None) _unknownGame = false;

                // qwark keeps the last game's mod table through the XMB, as the real one does.
                if (!string.IsNullOrEmpty(_session.TitleId)) _modTitle = _session.TitleId;

                // And it looks at who is signed in only at the XMB (revision 1.24).
                if (_session.State == SessionState.Xmb) TakeXmbUser();
            }
        }
    }

    /// <summary>
    /// flags.EMULATOR: the fake console reports that it is running under an emulator. Only a
    /// readout, but it is half of what the RPCS3 build of qwark says about itself.
    /// </summary>
    public bool Emulator
    {
        get => (Session.Flags & SessionFlags.Emulator) != 0;
        set => SetSessionFlag(SessionFlags.Emulator, value);
    }

    /// <summary>
    /// flags.NO_CODE_PATCHES, and the behaviour behind it: with this on, FEATURE_SET on a
    /// WRITES_CODE feature, MOD_LOAD and PATCH_APPLY all answer UNSUPPORTED, exactly as qwark
    /// does on a platform whose instruction memory it cannot write.
    /// </summary>
    public bool NoCodePatches
    {
        get => (Session.Flags & SessionFlags.NoCodePatches) != 0;
        set => SetSessionFlag(SessionFlags.NoCodePatches, value);
    }

    private void SetSessionFlag(SessionFlags flag, bool on)
    {
        lock (_gate)
        {
            _session = _session with { Flags = on ? _session.Flags | flag : _session.Flags & ~flag };
        }
    }

    /// <summary>
    /// A game launching, section 1.1: the session reports BOOTING and, because qwark allocates no
    /// request buffers while one is, every request but the control ops (<see cref="IsControlOp"/>)
    /// is drained and answered BUSY. Clearing it puts the session back INGAME.
    /// </summary>
    public bool Booting
    {
        get => _launching && Session.State == SessionState.Booting;
        set => SetLaunching(value, SessionState.Booting);
    }

    /// <summary>The same for a game on its way out, which qwark treats identically.</summary>
    public bool Quitting
    {
        get => _launching && Session.State == SessionState.Quitting;
        set => SetLaunching(value, SessionState.Quitting);
    }

    private void SetLaunching(bool on, SessionState state)
    {
        lock (_gate)
        {
            _launching = on;
            _session = _session with { State = on ? state : SessionState.Ingame };
        }
    }

    /// <summary>The title the unknown-game session runs under: a real id, and not one of the four.</summary>
    public string UnknownTitleId { get; set; } = "BLES00932";

    private bool _unknownGame;

    /// <summary>
    /// A title qwark has no game module for, as build 36 reports one: INGAME, game 0 and the title
    /// id filled in. Setting it moves the session there and makes every game op answer UNSUPPORTED;
    /// the memory ops go on working, which is the whole of what such a session has to offer.
    /// </summary>
    public bool UnknownGame
    {
        get { lock (_gate) return _unknownGame; }
        set
        {
            lock (_gate)
            {
                _unknownGame = value;
                if (!value) return;

                _launching = false;

                // Telemetry carries the watch values and nothing else: the readouts, the position
                // and the pad are all read through the game module there is none of.
                _session = _session with
                {
                    State = SessionState.Ingame,
                    Game = GameId.None,
                    TitleId = UnknownTitleId,
                    Generation = _session.Generation + 1,
                    CurrentPlanet = 0,
                    PosX = 0f,
                    PosY = 0f,
                    PosZ = 0f,
                    PadMask = 0,
                    Analog = new float[4],
                    Readout = new uint[SessionInfo.ReadoutCount],
                };
            }
        }
    }

    /// <summary>
    /// The ops that answer for the game: what qwark described, the tables it keeps for it and
    /// everything read out of the game's own structures. A module running a title it has no game
    /// module for answers every one of them UNSUPPORTED, and the memory ops of section 5.4 are what
    /// is left.
    /// </summary>
    public static bool IsGameOp(Opcode opcode) => opcode is
        Opcode.Describe or Opcode.ActionStatus or Opcode.FeatureSet or Opcode.FeatureTrigger or Opcode.FeatureSetAuto
        or Opcode.FeatureOptions or Opcode.SwitchPatch
        or Opcode.PreviousList or Opcode.PreviousReapply or Opcode.PreviousDismiss
        or Opcode.PosSelect or Opcode.PosSave or Opcode.PosLoad or Opcode.PosList or Opcode.PosClear
        or Opcode.PosEdit or Opcode.PosStore
        or Opcode.PlanetList or Opcode.PlanetSelect or Opcode.PlanetLoad or Opcode.Die or Opcode.MobyTable
        or Opcode.UnlockList or Opcode.UnlockSet
        or Opcode.LevelFlagsGet or Opcode.LevelFlagsSet or Opcode.LevelFlagsReset
        or Opcode.LevelFlagsBit
        or Opcode.ModList or Opcode.ModLoad or Opcode.ModUnload or Opcode.ModSetAuto
        or Opcode.ModRescan or Opcode.ModInfo or Opcode.ModPatch or Opcode.ModUsbList
        or Opcode.ComboSet or Opcode.ComboList or Opcode.ComboSuspend or Opcode.ComboEnable
        or Opcode.AutosplitEvents or Opcode.AutosplitDescribe
        or Opcode.SaveFileInfo or Opcode.SaveFileRead or Opcode.SaveFileWrite
        or Opcode.SaveFileCategories or Opcode.SaveFileList or Opcode.SaveFileStore
        or Opcode.SaveFileRestore or Opcode.SaveFileCategory or Opcode.SaveFilePatch
        or Opcode.ManipList or Opcode.ManipSelect or Opcode.ManipOptions or Opcode.ManipApply
        or Opcode.LuaExec or Opcode.LuaStatus or Opcode.LuaPatch;

    /// <summary>
    /// How many requests have been refused with BUSY because a game was starting or ending. A
    /// client that holds its bulk traffic back the way section 1.1 asks leaves this at zero.
    /// </summary>
    public int BusyCount { get; private set; }

    /// <summary>
    /// How many game ops were refused because the console is running a title it has no module for.
    /// A client that knows better than to ask leaves this at zero.
    /// </summary>
    public int UnsupportedCount { get; private set; }

    private readonly List<Opcode> _requests = new();

    /// <summary>
    /// Every opcode this server has been asked for since the last <see cref="ClearRequestLog"/>,
    /// refusals included, oldest first. A test that has to show a request was never sent needs the
    /// negative, and no per-op counter can give it.
    /// </summary>
    public Opcode[] RequestLog()
    {
        lock (_gate) return _requests.ToArray();
    }

    /// <summary>Forgets the log, so a test can watch one window of a session on its own.</summary>
    public void ClearRequestLog()
    {
        lock (_gate) _requests.Clear();
    }

    private readonly Dictionary<Opcode, byte[]> _lastPayload = new();

    /// <summary>
    /// The payload of the last request of an opcode, refusals included, or null when none has
    /// arrived. What a round trip cannot show on its own: that the bytes are laid out the way
    /// section 5 spells them, padding and all, rather than the way this server happens to read them.
    /// </summary>
    public byte[]? LastPayload(Opcode opcode)
    {
        lock (_gate) return _lastPayload.TryGetValue(opcode, out var payload) ? payload : null;
    }

    /// <summary>
    /// The ops that keep working through BOOTING and QUITTING: they fit in fixed buffers, so qwark
    /// answers them with no allocation while everything else is refused. The first five since
    /// section 1.1 was written, and VSH_MEMORY since revision 1.22.
    /// </summary>
    public static bool IsControlOp(Opcode opcode) => opcode is
        Opcode.Hello or Opcode.Heartbeat or Opcode.Subscribe or Opcode.Unsubscribe or Opcode.GetState
        or Opcode.VshMemory or Opcode.GameModule;

    /// <summary>The ops a platform without writable instruction memory refuses outright.</summary>
    private bool RefusedWithoutCodePatches(Opcode opcode, byte[] payload)
    {
        if (!NoCodePatches) return false;
        if (opcode is Opcode.PatchApply or Opcode.ModLoad) return true;

        // A FEATURE_SET or FEATURE_TRIGGER only fails for the features that patch instructions; a
        // data cheat is fine. With the code switches in the game (revision 1.17) those are data
        // cheats too: their flag bytes are what qwark writes.
        if (opcode is not (Opcode.FeatureSet or Opcode.FeatureTrigger) || payload.Length < 1 || CodeSwitches) return false;
        return Array.Find(Describe.Features, f => f.Id == payload[0])?.WritesCode ?? false;
    }

    public void Start()
    {
        // Module start, before anything answers: the staged ui.pak is adopted and the pak checked.
        lock (_gate) StartModuleUiPak();
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Kills every accepted connection, the way a console crash or a reboot would.</summary>
    public void DropClients()
    {
        foreach (var client in _clients.Keys)
        {
            _clients.TryRemove(client, out _);
            try { client.Close(); } catch { /* already gone */ }
        }

        lock (_gate) _telemetryTarget = null;
    }

    /// <summary>Stops accepting, so a reconnect attempt fails until <see cref="Reopen"/>.</summary>
    public void StopListening() => _listener.Stop();

    private volatile bool _closesNewConnections;
    private int _closedOnArrival;

    /// <summary>
    /// Closes every new connection the moment it is accepted, as qwark does through BOOTING and
    /// QUITTING (section 1.1), and as a qwark-rpcs3 just started does while it boots into a game
    /// RPCS3 is already running. Connections already open are served as before.
    /// </summary>
    public bool ClosesNewConnections
    {
        get => _closesNewConnections;
        set => _closesNewConnections = value;
    }

    /// <summary>How many connections <see cref="ClosesNewConnections"/> has closed as they arrived.</summary>
    public int ConnectionsClosedOnArrival => Volatile.Read(ref _closedOnArrival);

    public void Reopen() => _listener.Start();

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(10);
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                // Listener stopped; wait for Reopen.
                await Task.Delay(10);
                continue;
            }

            if (_closesNewConnections)
            {
                Interlocked.Increment(ref _closedOnArrival);
                client.Dispose();
                continue;
            }

            _clients.TryAdd(client, 0);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var header = new byte[Frame.HeaderSize];

                while (!_cts.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(header, _cts.Token);
                    var (length, seq, code) = Frame.DecodeHeader(header);

                    // Revision 1.11, section 1: a request longer than QWARK_MAX_PAYLOAD cannot be
                    // drained into a buffer the module never allocates, so it closes the connection
                    // rather than answering. A client still asking for 64 KB fails here, loudly.
                    if (length > Frame.MaxPayload) break;

                    var payload = new byte[length];
                    if (length > 0) await stream.ReadExactlyAsync(payload, _cts.Token);

                    var fault = Fault?.Invoke((Opcode)code) ?? RequestFault.None;
                    if (fault == RequestFault.CloseConnection) break;
                    if (fault == RequestFault.NoReply) continue;

                    var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                    var (status, reply) = Handle((Opcode)code, payload, remote);
                    var frame = Frame.Reply(status, seq, reply);
                    await stream.WriteAsync(frame.Encode(), _cts.Token);
                }
            }
        }
        catch
        {
            // Client went away.
        }
        finally
        {
            _clients.TryRemove(client, out _);
        }
    }

    /// <summary>
    /// Answer NOT_INGAME to everything that touches game memory while the session is not INGAME,
    /// as sections 5.4 to 5.6 require. Off only for a test that wants the raw op.
    /// </summary>
    public bool EnforceIngame { get; set; } = true;

    /// <summary>The ops a real qwark refuses outside INGAME because they read or write the process.</summary>
    private static bool TouchesGameMemory(Opcode opcode) => opcode is
        Opcode.MemRead or Opcode.MemWrite or Opcode.MobyTable
        or Opcode.PosList or Opcode.PosSave or Opcode.PosLoad or Opcode.PosClear
        or Opcode.PosEdit or Opcode.PosStore
        or Opcode.PlanetLoad or Opcode.Die
        or Opcode.UnlockList or Opcode.UnlockSet
        or Opcode.LevelFlagsGet or Opcode.LevelFlagsSet or Opcode.LevelFlagsReset
        or Opcode.LevelFlagsBit
        or Opcode.FeatureSet or Opcode.FeatureTrigger;

    /// <summary>
    /// Revision 1.24: the colours a client asked the console to keep for the boot, by feature id,
    /// each the FEATURE_SET value FEATURE_SET_AUTO carried.
    /// </summary>
    public ConcurrentDictionary<byte, uint> KeptColours { get; } = new();

    private (Status, byte[]?) HandleOp(Opcode opcode, byte[] payload, IPEndPoint remote)
    {
        lock (_gate)
        {
            // Capped: a headless run leaves this server up for as long as the window is, and a log
            // nobody reads should not grow for the whole of it.
            _requests.Add(opcode);
            if (_requests.Count > 4096) _requests.RemoveRange(0, _requests.Count - 4096);
            _lastPayload[opcode] = payload;

            // Section 1.1. A game is starting or ending, so there are no request buffers to put a
            // bulk reply in: the payload is drained and the answer is BUSY until INGAME.
            if (_launching && !IsControlOp(opcode))
            {
                BusyCount++;
                return (Status.Busy, null);
            }

            if (EnforceIngame && _session.State != SessionState.Ingame && TouchesGameMemory(opcode))
            {
                return (Status.NotIngame, null);
            }

            // Build 36: the console is running a title this module has no game for. It can still
            // read and write the process, and knows nothing else about it.
            // Revision 1.26: so is a game whose module is not in, waiting or with none to be had.
            if ((_unknownGame || GameModuleBits() != SessionFlags2.None) && IsGameOp(opcode))
            {
                UnsupportedCount++;
                return (Status.Unsupported, null);
            }

            if (RefusedWithoutCodePatches(opcode, payload)) return (Status.Unsupported, null);
            if (RefusedOps.TryGetValue(opcode, out var refusal)) return (refusal, null);

            switch (opcode)
            {
                case Opcode.Hello:
                    if (payload.Length < 1) return (Status.BadArg, null);
                    HelloCount++;
                    // Revision 1.24: the build ID after SessionInfo, unless this fake is a module
                    // from before it (HelloWithoutBuildId).
                    return (Status.Ok, HelloWithoutBuildId
                        ? ReportedSession().ToBytes()
                        : (ReportedSession() with { BuildId = HelloBuildId }).ToHelloBytes());

                case Opcode.Heartbeat:
                    HeartbeatCount++;
                    return (Status.Ok, null);

                case Opcode.Notify:
                    return (Status.Ok, null);

                // Revision 1.22: a control op, so a launch does not stop it (IsControlOp).
                case Opcode.VshMemory:
                    return _vshMemory is { } vsh ? (Status.Ok, vsh.ToBytes()) : (Status.Unsupported, null);

                // Revision 1.26: a control op as well.
                case Opcode.GameModule:
                    return (Status.Ok, GameModuleReply().ToBytes());

                case Opcode.Subscribe:
                {
                    if (payload.Length < 2) return (Status.BadArg, null);
                    ushort port = (ushort)((payload[0] << 8) | payload[1]);
                    SubscribeCount++;
                    _telemetryTarget = new IPEndPoint(remote.Address, port);
                    _telemetryTask ??= Task.Run(TelemetryLoopAsync);
                    return (Status.Ok, null);
                }

                case Opcode.Unsubscribe:
                    _telemetryTarget = null;
                    return (Status.Ok, null);

                case Opcode.GetState:
                    GetStateCount++;
                    return (Status.Ok, BuildTelemetry().ToBytes());

                case Opcode.Describe:
                    DescribeCount++;
                    return (Status.Ok, EncodeDescribe(WithAutoFlags(Describe, _session.ToggleAuto)));

                // Qwark revision 1.34: an ACTION's status line, worded as the module words it.
                case Opcode.ActionStatus:
                {
                    ActionStatusAsks++;
                    if (ActionStatusUnknown) return (Status.UnknownOp, Array.Empty<byte>());
                    if (payload.Length < 5) return (Status.BadArg, Array.Empty<byte>());
                    var action = Array.Find(Describe.Features, f => f.Id == payload[0]);
                    if (action?.StatusReadout is null) return (Status.NotFound, Array.Empty<byte>());
                    uint word = (uint)(payload[1] << 24 | payload[2] << 16 | payload[3] << 8 | payload[4]);
                    return (Status.Ok, ActionLine(Describe.Game, action, word).ToBytes());
                }

                case Opcode.FeatureSet:
                {
                    if (payload.Length < 5) return (Status.BadArg, null);
                    byte id = payload[0];
                    uint value = (uint)((payload[1] << 24) | (payload[2] << 16) | (payload[3] << 8) | payload[4]);

                    // Every kind but TOGGLE reports its state through the readout it names, so the
                    // fake console has to move that readout for the client to see the change.
                    var feature = Array.Find(Describe.Features, f => f.Id == id);
                    if (feature?.MirrorReadout is { } mirror)
                    {
                        var readouts = (uint[])_session.Readout.Clone();
                        readouts[mirror] = value;
                        _session = _session with { Readout = readouts };
                        return (Status.Ok, null);
                    }

                    ulong bit = 1UL << id;
                    _session = value != 0
                        ? _session with { ToggleState = _session.ToggleState | bit }
                        : _session with { ToggleState = _session.ToggleState & ~bit };
                    return (Status.Ok, null);
                }

                case Opcode.FeatureSetAuto:
                {
                    if (payload.Length < 2) return (Status.BadArg, null);

                    // A live toggle is the game's own byte: there is nothing to apply on boot.
                    var target = Array.Find(Describe.Features, f => f.Id == payload[0]);
                    if (target is not null && target.IsLive) return (Status.Unsupported, null);

                    // Revision 1.24: a COLOR's request carries the value to keep for the boot.
                    if (target is not null && target.Kind == FeatureKind.Color)
                    {
                        uint kept = payload.Length >= 6 ? new SpanReader(payload.AsSpan(2, 4)).ReadU32() : 0;
                        if (payload[1] != 0) KeptColours[payload[0]] = kept;
                        else KeptColours.TryRemove(payload[0], out _);
                    }

                    ulong bit = 1UL << payload[0];
                    _session = payload[1] != 0
                        ? _session with { ToggleAuto = _session.ToggleAuto | bit }
                        : _session with { ToggleAuto = _session.ToggleAuto & ~bit };
                    return (Status.Ok, null);
                }

                case Opcode.FeatureTrigger:
                {
                    if (payload.Length < 1) return (Status.BadArg, null);
                    byte id = payload[0];
                    var action = Array.Find(Describe.Features, f => f.Id == id);
                    if (action is null) return (Status.NotFound, null);

                    Triggered.Add(id);

                    // The savefile helper's two halves are the only triggers with a side effect
                    // the client can observe: one fills the aside buffer, the other consumes it.
                    // Both stay "pending" for a poll or two, as the console's helper does.
                    if ((action.SavesAside || action.LoadsAside) && !SaveFileHelperMissing
                        && SaveFileRefusal is SaveFileError.NotIdle or SaveFileError.NoSave or SaveFileError.NoUiPak)
                    {
                        // Builds 43 and 53: the game is asked first, and a refusal raises nothing.
                        _transferError = SaveFileRefusal;
                        _transferReason = SaveFileRefusalReason;
                        return (Status.Busy, null);
                    }

                    if (action.SavesAside)
                    {
                        if (SaveFileHelperMissing) return (Status.Unsupported, null);
                        SaveFileBuffer = (byte[])SaveAsideContent.Clone();
                        _setAsidePending = SaveFilePendingPolls;
                        SaveFileOrder.Add("set-aside");
                    }
                    else if (action.LoadsAside)
                    {
                        if (SaveFileHelperMissing) return (Status.Unsupported, null);
                        LoadedSaveFile = (byte[])SaveFileBuffer.Clone();
                        _loadPending = SaveFilePendingPolls;
                        SaveFileOrder.Add("load");
                    }

                    return (Status.Ok, null);
                }

                case Opcode.FeatureOptions:
                {
                    if (payload.Length < 1) return (Status.BadArg, null);
                    if (!EnumOptions.TryGetValue(payload[0], out var options)) return (Status.Unsupported, null);

                    var buffer = new byte[1 + options.Length * 24];
                    var w = new SpanWriter(buffer);
                    w.WriteU8((byte)options.Length);
                    foreach (var option in options) w.WriteFixedString(option, 24);
                    return (Status.Ok, buffer);
                }

                case Opcode.MemRead:
                {
                    if (payload.Length < 8) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    uint addr = r.ReadU32();
                    uint len = r.ReadU32();
                    if (len > QwarkClient.MaxReadLength) return (Status.BadArg, null);
                    if (!InRange(addr, len)) return (Status.BadArg, null);
                    return (Status.Ok, Memory.AsSpan((int)(addr - MemoryBase), (int)len).ToArray());
                }

                case Opcode.MemWrite:
                {
                    if (payload.Length < 4) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    uint addr = r.ReadU32();
                    var data = r.ReadRest();
                    if (!InRange(addr, (uint)data.Length)) return (Status.BadArg, null);
                    data.CopyTo(Memory.AsSpan((int)(addr - MemoryBase)));
                    return (Status.Ok, null);
                }

                case Opcode.WatchAdd:
                {
                    if (payload.Length < 5) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    uint addr = r.ReadU32();
                    byte size = r.ReadU8();
                    var existing = Watches.FirstOrDefault(w => w.Address == addr && w.Size == size);
                    if (existing.Size != 0) return (Status.Ok, new[] { existing.Id });

                    byte id = (byte)Watches.Count;
                    Watches.Add(new WatchEntry(id, size, addr));
                    return (Status.Ok, new[] { id });
                }

                case Opcode.WatchRemove:
                    if (payload.Length < 1) return (Status.BadArg, null);
                    Watches.RemoveAll(w => w.Id == payload[0]);
                    return (Status.Ok, null);

                case Opcode.FreezeAdd:
                {
                    if (payload.Length < 16) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    uint addr = r.ReadU32();
                    byte size = r.ReadU8();
                    r.Skip(3);
                    ulong value = r.ReadU64();

                    byte id = (byte)Freezes.Count;
                    Freezes.Add(new FreezeEntry(id, size, addr, value));
                    _session = _session with { FreezeActive = _session.FreezeActive | (1UL << id) };
                    return (Status.Ok, new[] { id });
                }

                case Opcode.FreezeRemove:
                {
                    if (payload.Length < 1) return (Status.BadArg, null);
                    Freezes.RemoveAll(f => f.Id == payload[0]);
                    _session = _session with { FreezeActive = _session.FreezeActive & ~(1UL << payload[0]) };
                    return (Status.Ok, null);
                }

                case Opcode.WatchList:
                {
                    var buffer = new byte[1 + Watches.Count * 8];
                    var w = new SpanWriter(buffer);
                    w.WriteU8((byte)Watches.Count);
                    foreach (var watch in Watches)
                    {
                        w.WriteU8(watch.Id);
                        w.WriteU8(watch.Size);
                        w.WriteZeros(2);
                        w.WriteU32(watch.Address);
                    }

                    return (Status.Ok, buffer);
                }

                case Opcode.PosList:
                {
                    var slots = PositionSlotsFor(_session.CurrentPlanet);
                    var buffer = new byte[2 + slots.Length * 16];
                    var w = new SpanWriter(buffer);
                    w.WriteU8(_session.CurrentPlanet);
                    w.WriteU8((byte)slots.Length);
                    foreach (var blob in slots)
                    {
                        w.WriteU8(blob is null ? (byte)0 : (byte)1);
                        w.WriteZeros(3);
                        if (blob is null)
                        {
                            w.WriteZeros(12);
                            continue;
                        }

                        var r = new SpanReader(blob);
                        w.WriteF32(r.ReadF32());
                        w.WriteF32(r.ReadF32());
                        w.WriteF32(r.ReadF32());
                    }

                    return (Status.Ok, buffer);
                }

                case Opcode.PosEdit:
                {
                    if (payload.Length < 16) return (Status.BadArg, null);

                    var r = new SpanReader(payload);
                    byte slot = r.ReadU8();
                    r.Skip(3);
                    float x = r.ReadF32();
                    float y = r.ReadF32();
                    float z = r.ReadF32();

                    var slots = PositionSlotsFor(_session.CurrentPlanet);
                    if (slot >= slots.Length) return (Status.BadArg, null);

                    // Only the coordinates: the rest of the blob is the game's and is left alone.
                    if (slots[slot] is not { } blob) return (Status.NotFound, null);

                    var w = new SpanWriter(blob);
                    w.WriteF32(x);
                    w.WriteF32(y);
                    w.WriteF32(z);
                    return (Status.Ok, null);
                }

                case Opcode.PosStore:
                {
                    if (payload.Length < 4) return (Status.BadArg, null);

                    byte slot = payload[0];
                    int length = payload[1];
                    var slots = PositionSlotsFor(_session.CurrentPlanet);
                    if (slot >= slots.Length) return (Status.BadArg, null);

                    // The running game's blob is one length, and a client that sends another is
                    // sending another game's position.
                    if (length != PositionBlobLength || payload.Length < 4 + length) return (Status.BadArg, null);

                    slots[slot] = payload.AsSpan(4, length).ToArray();
                    return (Status.Ok, null);
                }

                case Opcode.FreezeList:
                {
                    var buffer = new byte[1 + Freezes.Count * 16];
                    var w = new SpanWriter(buffer);
                    w.WriteU8((byte)Freezes.Count);
                    foreach (var freeze in Freezes)
                    {
                        w.WriteU8(freeze.Id);
                        w.WriteU8(freeze.Size);
                        w.WriteZeros(2);
                        w.WriteU32(freeze.Address);
                        w.WriteU64(freeze.Value);
                    }

                    return (Status.Ok, buffer);
                }

                case Opcode.PatchList:
                    return (Status.Ok, new byte[] { 0 });

                case Opcode.MobyTable when _todMobyPool:
                {
                    // Revision 1.34: ToD's g_mobyPool, the slots' pointer at +0 and the last
                    // index in use at +0x10, the free slots told by the handle's serial.
                    var buffer = new byte[16];
                    var w = new SpanWriter(buffer);
                    w.WriteU32(MemoryBase + MobyPointerOffset);
                    w.WriteU32(MemoryBase + MobyPointerOffset + 0x10);
                    w.WriteU16(TodMobyStride);
                    w.WriteU16((ushort)(MobyTableFlags.LastIndex | MobyTableFlags.LiveTest));
                    w.WriteU16(TodMobyHandleOffset);
                    w.WriteU16(TodMobyFreeSerial);
                    return (Status.Ok, buffer);
                }

                case Opcode.MobyTable:
                {
                    var buffer = new byte[12];
                    var w = new SpanWriter(buffer);
                    w.WriteU32(MemoryBase + MobyPointerOffset);
                    w.WriteU32(MemoryBase + MobyPointerOffset + 4);
                    w.WriteU16(MobyStride);
                    w.WriteU16(0);
                    return (Status.Ok, buffer);
                }

                case Opcode.UnlockList:
                {
                    var buffer = new byte[1 + UnlockCategories.Length * 24
                        + UnlockList.SlotCount * UnlockField.Size + 1 + Unlocks.Count * Unlock.Size];
                    var w = new SpanWriter(buffer);
                    w.WriteU8((byte)UnlockCategories.Length);
                    foreach (var category in UnlockCategories) w.WriteFixedString(category, 24);

                    for (int slot = 0; slot < UnlockList.SlotCount; slot++)
                    {
                        var field = slot < UnlockFields.Length ? UnlockFields[slot] : UnlockField.None;
                        w.WriteBytes(field.ToBytes());
                    }

                    w.WriteU8((byte)Unlocks.Count);
                    foreach (var unlock in Unlocks)
                    {
                        w.WriteU8(unlock.Id);
                        w.WriteU8(unlock.Category);
                        w.WriteU8(unlock.Fields);
                        w.WriteU8(0);
                        for (int i = 0; i < 4; i++) w.WriteU32(i < unlock.Values.Length ? unlock.Values[i] : 0u);
                        w.WriteFixedString(unlock.Name, 24);
                    }

                    return (Status.Ok, buffer);
                }

                case Opcode.UnlockSet:
                {
                    if (payload.Length < 8) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    byte id = r.ReadU8();
                    byte field = r.ReadU8();
                    r.Skip(2);
                    uint value = r.ReadU32();
                    if (field > 3) return (Status.BadArg, null);

                    int index = Unlocks.FindIndex(u => u.Id == id);
                    if (index < 0) return (Status.NotFound, null);
                    if (!Unlocks[index].HasField(field)) return (Status.BadArg, null);

                    var values = (uint[])Unlocks[index].Values.Clone();
                    values[field] = value;
                    Unlocks[index] = Unlocks[index] with { Values = values };
                    return (Status.Ok, null);
                }

                case Opcode.LevelFlagsGet:
                {
                    if (payload.Length < 1) return (Status.BadArg, null);
                    if (!LevelFlags.TryGetValue(payload[0], out var flags)) return (Status.Unsupported, null);

                    var buffer = new byte[2 + flags.Length];
                    var w = new SpanWriter(buffer);
                    w.WriteU16((ushort)flags.Length);
                    w.WriteBytes(flags);
                    return (Status.Ok, buffer);
                }

                case Opcode.LevelFlagsSet:
                {
                    if (payload.Length < 4) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    byte planet = r.ReadU8();
                    byte value = r.ReadU8();
                    ushort offset = r.ReadU16();
                    if (!LevelFlags.TryGetValue(planet, out var flags)) return (Status.Unsupported, null);
                    if (offset >= flags.Length) return (Status.BadArg, null);
                    flags[offset] = value;
                    return (Status.Ok, null);
                }

                case Opcode.LevelFlagsReset:
                {
                    if (payload.Length < 1) return (Status.BadArg, null);
                    if (!LevelFlags.TryGetValue(payload[0], out var flags)) return (Status.Unsupported, null);
                    if (LevelFlagResetBits is { } table)
                    {
                        foreach (ushort bit in table.GetValueOrDefault(payload[0], Array.Empty<ushort>()))
                        {
                            if ((bit >> 3) < flags.Length) flags[bit >> 3] &= (byte)~(1 << (bit & 7));
                        }
                    }
                    else
                    {
                        Array.Clear(flags);
                    }
                    LevelFlagsResetCount++;
                    return (Status.Ok, null);
                }

                case Opcode.LevelFlagsBit:
                {
                    if (payload.Length < 4) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    byte planet = r.ReadU8();
                    bool on = r.ReadU8() != 0;
                    ushort bit = r.ReadU16();
                    if (!LevelFlags.TryGetValue(planet, out var flags)) return (Status.Unsupported, null);
                    if ((bit >> 3) >= flags.Length) return (Status.BadArg, null);
                    byte mask = (byte)(1 << (bit & 7));
                    flags[bit >> 3] = on ? (byte)(flags[bit >> 3] | mask) : (byte)(flags[bit >> 3] & ~mask);
                    return (Status.Ok, null);
                }

                case Opcode.PlanetList:
                {
                    var order = !SendsPlanetOrder ? Array.Empty<byte>()
                        : PlanetOrder ?? Enumerable.Range(0, Planets.Length).Select(i => (byte)i).ToArray();
                    var buffer = new byte[1 + Planets.Length * 24 + order.Length];
                    var w = new SpanWriter(buffer);
                    w.WriteU8((byte)Planets.Length);
                    foreach (var planet in Planets) w.WriteFixedString(planet, 24);
                    w.WriteBytes(order);
                    return (Status.Ok, buffer);
                }

                case Opcode.PlanetSelect:
                {
                    if (payload.Length < 2) return (Status.BadArg, null);
                    var selection = (payload[0], (PlanetFlags)payload[1]);

                    if (_session.QwarkVersion < PerGamePlanetSelectionBuild)
                    {
                        _legacyPlanetSelection = selection;
                        return (Status.Ok, null);
                    }

                    // Build 53: the selection's game, and nothing to keep one for before any game.
                    var game = SelectionGame();
                    if (game == GameId.None) return (Status.Unsupported, null);
                    _planetSelections[game] = selection;
                    return (Status.Ok, null);
                }

                case Opcode.PlanetLoad:
                {
                    if (payload.Length < 2) return (Status.BadArg, null);

                    // 0xFF is the selection, which since build 53 is the running game's own.
                    var (planet, flags) = ReportedPlanetSelection();
                    LastPlanetLoad = (
                        payload[0] == QwarkClient.Selected ? planet : payload[0],
                        payload[1] == QwarkClient.Selected ? flags : (PlanetFlags)payload[1]);
                    return (Status.Ok, null);
                }

                case Opcode.ModList:
                {
                    var buffer = new byte[1 + Mods.Count * ModEntry.Size];
                    buffer[0] = (byte)Mods.Count;
                    for (int i = 0; i < Mods.Count; i++)
                    {
                        ReportedMod(Mods[i]).ToBytes().CopyTo(buffer, 1 + i * ModEntry.Size);
                    }

                    return (Status.Ok, buffer);
                }

                case Opcode.ModRescan:
                    ModRescanCount++;
                    RescanUploadedMods();
                    return (Status.Ok, null);

                case Opcode.ModLoad:
                case Opcode.ModUnload:
                    return LoadOrUnload(opcode, payload);

                case Opcode.ModSetAuto:
                    return SetModAuto(payload);

                // Revision 1.24: the mods on the fake console's USB drives, read out of Files.
                case Opcode.ModUsbList:
                {
                    if (_releaseModule) return (Status.Unsupported, null);
                    if (!ReportsUsbMods) return (Status.UnknownOp, null);
                    if (NoCodePatches) return (Status.Unsupported, null);

                    var copies = ScanUsb();
                    var buffer = new byte[1 + copies.Count * UsbModEntry.Size];
                    buffer[0] = (byte)copies.Count;
                    for (int i = 0; i < copies.Count; i++)
                    {
                        ReportedUsb(copies[i]).ToBytes().CopyTo(buffer, 1 + i * UsbModEntry.Size);
                    }

                    return (Status.Ok, buffer);
                }

                // Revision 1.16: one mod as words and bytes for an RPCS3 patch, laid out as
                // SAVEFILE_PATCH is. The index is MOD_LIST's. Answered at the XMB as in a game,
                // since it only reads the console's copy; a boot answers BUSY as everything does.
                // Revision 1.19 (build 52): answered one page at a time, the u16 page after the
                // index and pad (0 when a request stops before it), cut by PatchPage.Split at
                // ModPatchRowsPerPage; BAD_ARG for a page at or past the count, and FULL only when
                // the byte rows alone do not fit on one page.
                case Opcode.ModPatch:
                {
                    if (payload.Length < 1) return (Status.BadArg, null);

                    int index = payload[0];
                    ushort page = payload.Length >= 4 ? new SpanReader(payload.AsSpan(2, 2)).ReadU16() : (ushort)0;
                    _modPatchPages.Add(page);
                    if (index >= Mods.Count) return (Status.NotFound, null);

                    var mod = Mods[index];
                    if (ModPatchStatuses.TryGetValue(mod.DirName, out var refused)) return (refused, null);
                    if (mod.NeedsLua) return (Status.Unsupported, null);
                    if (mod.ParseError) return (Status.IoError, null);

                    PatchReply? reply = ModPatches.TryGetValue(mod.DirName, out var given) ? given : null;
                    if (reply is null)
                    {
                        reply = ParseUploadedMod(mod.DirName, out bool missingBin);
                        if (missingBin) return (Status.IoError, null);
                        reply ??= MadeUpModPatch(index);
                    }

                    if (ModPatchUnpaged)
                    {
                        var whole = reply.ToBytes();
                        if (whole.Length > Frame.MaxPayload) return (Status.Full, null);

                        ModPatchCount++;
                        return (Status.Ok, whole);
                    }

                    if (PatchPage.Split(reply, ModPatchRowsPerPage) is not { } pages) return (Status.Full, null);
                    if (page >= pages.Length) return (Status.BadArg, null);

                    ModPatchCount++;
                    var answer = pages[page].ToBytes();
                    ModPatchPageServed?.Invoke(page);
                    return (Status.Ok, answer);
                }

                case Opcode.AutosplitEvents when AutosplitSupported:
                {
                    if (payload.Length < 4) return (Status.BadArg, null);
                    uint since = new SpanReader(payload).ReadU32();

                    var events = AutosplitRing.Where(e => e.Seq > since).Take(AutosplitEventsReply.MaxEvents).ToArray();
                    uint latest = AutosplitRing.Count == 0 ? _autosplitSeq : AutosplitRing[^1].Seq;
                    return (Status.Ok, new AutosplitEventsReply(latest, events).ToBytes());
                }

                case Opcode.AutosplitDescribe when AutosplitSupported:
                {
                    if (AutosplitDescriptors.Count == 0) return (Status.Unsupported, null);
                    return (Status.Ok, AutosplitEventDesc.EncodeList(AutosplitDescriptors));
                }

                case Opcode.ComboSet:
                {
                    if (payload.Length < 8) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    var action = (ComboAction)r.ReadU8();
                    // Seven actions since revision 1.23, the fast-loads combo the seventh, and
                    // since revision 1.34 the page combos; an action past them is BAD_ARG, as qwark
                    // answers it.
                    if ((int)action >= ComboCount) return (Status.BadArg, null);
                    r.Skip(3);
                    uint set = r.ReadU32();
                    // Revision 1.34: a page combo cleared is no line in config.txt, so no mask at all.
                    if (set == 0 && (byte)action >= FirstPageCombo) Combos.Remove(action);
                    else Combos[action] = set;
                    return (Status.Ok, null);
                }

                case Opcode.ComboList:
                {
                    // Revision 1.24: the active profile's overrides laid over the shared masks, and
                    // the byte after each action, pad before, says which rows they are. Revision
                    // 1.34: the page combos' names after the entries.
                    var rows = CombosInForce();
                    int names = ComboPages.Count == 0 ? 0
                        : 1 + ComboPages.Sum(name => 2 + Encoding.ASCII.GetByteCount(name));
                    var buffer = new byte[1 + (rows.Count * 8) + names];
                    var w = new SpanWriter(buffer);
                    w.WriteU8((byte)rows.Count);
                    foreach (var (action, flags, mask) in rows)
                    {
                        w.WriteU8((byte)action);
                        w.WriteU8((byte)flags);
                        w.WriteZeros(2);
                        w.WriteU32(mask);
                    }

                    if (ComboPages.Count > 0)
                    {
                        w.WriteU8((byte)ComboPages.Count);
                        for (int i = 0; i < ComboPages.Count; i++)
                        {
                            byte[] name = Encoding.ASCII.GetBytes(ComboPages[i]);
                            w.WriteU8((byte)(FirstPageCombo + i));
                            w.WriteU8((byte)name.Length);
                            w.WriteBytes(name);
                        }
                    }

                    return (Status.Ok, buffer);
                }

                case Opcode.ComboSuspend:
                {
                    // `u8 suspend` and nothing else, so a client that pads the request out or
                    // sends an empty one is caught here rather than passing quietly.
                    if (payload.Length != 1) return (Status.BadArg, null);
                    CombosSuspended = payload[0] != 0;
                    return (Status.Ok, null);
                }

                case Opcode.ComboEnable:
                {
                    // `u8 on`, and only 0 or 1: the switch is a switch, so anything else is a
                    // client that has made the byte up rather than one asking for a third state.
                    if (payload.Length != 1 || payload[0] > 1) return (Status.BadArg, null);
                    _session = payload[0] != 0
                        ? _session with { Flags = _session.Flags & ~SessionFlags.CombosOff }
                        : _session with { Flags = _session.Flags | SessionFlags.CombosOff };
                    return (Status.Ok, null);
                }

                case Opcode.MenuHelp:
                {
                    // `u8 on`, 0 or 1, as COMBO_ENABLE. No console menu where code is not patched, but
                    // revision 1.29's qwark-rpcs3 takes it, for ToD's pause menu, which works there.
                    if (payload.Length < 1 || payload[0] > 1) return (Status.BadArg, null);
                    _session = payload[0] != 0
                        ? _session with { Flags = _session.Flags & ~SessionFlags.MenuHelpOff }
                        : _session with { Flags = _session.Flags | SessionFlags.MenuHelpOff };
                    return (Status.Ok, null);
                }

                case Opcode.RunWarn:
                {
                    // Revision 1.30: `u8 on`, 0 or 1, as MENU_HELP, on every platform and in a release too.
                    // Revision 1.33: and 2, cheats only, from a module with the revision's settings.
                    if (!_reportsRunWarnings) return (Status.UnknownOp, null);
                    if (payload.Length < 1 || payload[0] > (_reportsSettings133 ? 2 : 1)) return (Status.BadArg, null);
                    _runWarnings = (RunWarningMode)payload[0];
                    return (Status.Ok, null);
                }

                case Opcode.RebootApply:
                {
                    // Revision 1.33: `u8 mode` writes reboot.apply; no byte reads it back.
                    if (!_reportsSettings133) return (Status.UnknownOp, null);
                    if (payload.Length == 0) return (Status.Ok, new[] { (byte)_rebootApply });
                    if (payload[0] > 2) return (Status.BadArg, null);
                    _rebootApply = (RebootApplyMode)payload[0];
                    return (Status.Ok, null);
                }

                case Opcode.PreviousList:
                {
                    // Section 4.1: the record's toggles, and no mods, freezes or patches in this fake.
                    var reply = new byte[8 + 4 + 1 + 1];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(reply, _previousToggles);
                    return (Status.Ok, reply);
                }

                case Opcode.PreviousReapply:
                {
                    if (payload.Length < 1) return (Status.BadArg, null);
                    if ((payload[0] & (byte)PreviousCategories.Toggles) != 0)
                    {
                        _session = _session with { ToggleState = _session.ToggleState | _previousToggles };
                    }

                    ClearPrevious();
                    return (Status.Ok, null);
                }

                case Opcode.PreviousDismiss:
                    ClearPrevious();
                    return (Status.Ok, null);

                case Opcode.TelemetryRate:
                {
                    // Revision 1.32: `u8 hz`, 30, 60 or 120, console-wide, on every platform; 15 too
                    // since revision 1.37 (build 62), which an older module refuses.
                    if (!_reportsTelemetryRate) return (Status.UnknownOp, null);
                    if (payload.Length < 1 || !SessionInfo.ModuleTakesTelemetryRate(payload[0], _session.QwarkVersion))
                        return (Status.BadArg, null);
                    _telemetryHz = payload[0];
                    TelemetryInterval = TimeSpan.FromMilliseconds(1000.0 / _telemetryHz);
                    return (Status.Ok, null);
                }

                case Opcode.VshPad:
                {
                    // Revision 1.37: `u8 on`, 0 or 1, console-wide; no byte reads it back.
                    if (!_reportsVshPad) return (Status.UnknownOp, null);
                    if (payload.Length == 0) return (Status.Ok, new[] { _showXmbInputs ? (byte)1 : (byte)0 });
                    if (payload[0] > 1) return (Status.BadArg, null);
                    _showXmbInputs = payload[0] != 0;
                    return (Status.Ok, null);
                }

                case Opcode.ProfileInfo:
                case Opcode.ProfileEnable:
                case Opcode.ComboOverride:
                    if (_releaseModule) return (Status.Unsupported, null);
                    return HandleProfiles(opcode, payload);

                case Opcode.DirCreate:
                {
                    string path = Encoding.UTF8.GetString(payload).TrimEnd('/');
                    if (path.Length == 0) return (Status.BadArg, null);
                    if (!Directories.Contains(path, StringComparer.Ordinal)) Directories.Add(path);
                    return (Status.Ok, null);
                }

                // Recursive, and NOT_FOUND for a path with nothing at it, as qwark's rmdir_recursive.
                case Opcode.DirDelete:
                {
                    string path = Encoding.UTF8.GetString(payload).TrimEnd('/');
                    if (path.Length == 0) return (Status.BadArg, null);
                    if (!PathExists(path)) return (Status.NotFound, null);

                    Directories.RemoveAll(d => d == path || d.StartsWith(path + "/", StringComparison.Ordinal));
                    foreach (var key in Files.Keys.Where(k => k.StartsWith(path + "/", StringComparison.Ordinal)).ToArray())
                    {
                        Files.Remove(key);
                    }

                    // A folder above the pak took it with it.
                    if (UiPak.ConsolePath.StartsWith(path + "/", StringComparison.Ordinal)) CheckUiPak();
                    return (Status.Ok, null);
                }

                case Opcode.FileOpen:
                {
                    if (payload.Length < 2) return (Status.BadArg, null);
                    var mode = (FileMode)payload[0];
                    string path = Encoding.UTF8.GetString(payload, 1, payload.Length - 1);

                    if (mode == FileMode.Read)
                    {
                        if (!Files.ContainsKey(path)) return (Status.NotFound, null);
                    }
                    else
                    {
                        Files[path] = Array.Empty<byte>();
                    }

                    uint handle = _nextHandle++;
                    _openFiles[handle] = new OpenFile(path, mode);
                    var reply = new byte[4];
                    new SpanWriter(reply).WriteU32(handle);
                    return (Status.Ok, reply);
                }

                case Opcode.FileWrite:
                {
                    if (payload.Length < 4) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    uint handle = r.ReadU32();
                    if (!_openFiles.TryGetValue(handle, out var file)) return (Status.NotFound, null);
                    if (file.Mode != FileMode.WriteTruncate) return (Status.BadArg, null);
                    if (FileWriteStatus != Status.Ok) return (FileWriteStatus, null);

                    var chunk = r.ReadRest();
                    if (chunk.Length > QwarkClient.MaxWriteLength) return (Status.BadArg, null);
                    Files[file.Path] = Files[file.Path].Concat(chunk.ToArray()).ToArray();
                    file.Position += chunk.Length;
                    return (Status.Ok, null);
                }

                case Opcode.FileRead:
                {
                    if (payload.Length < 8) return (Status.BadArg, null);
                    var r = new SpanReader(payload);
                    uint handle = r.ReadU32();
                    uint length = r.ReadU32();
                    if (!_openFiles.TryGetValue(handle, out var file)) return (Status.NotFound, null);
                    if (file.Mode != FileMode.Read) return (Status.BadArg, null);
                    if (length > QwarkClient.MaxReadLength) return (Status.BadArg, null);

                    var content = Files.TryGetValue(file.Path, out var bytes) ? bytes : Array.Empty<byte>();
                    int available = Math.Max(0, content.Length - file.Position);
                    int take = (int)Math.Min(length, (uint)available);
                    var chunk = content.AsSpan(file.Position, take).ToArray();
                    file.Position += take;
                    return (Status.Ok, chunk);
                }

                case Opcode.FileClose:
                {
                    if (payload.Length < 4) return (Status.BadArg, null);
                    uint handle = new SpanReader(payload).ReadU32();
                    if (!_openFiles.Remove(handle, out var closed)) return (Status.NotFound, null);

                    // A write to the pak is finished only when its handle closes, and that is when
                    // the module looks at it again.
                    if (closed.Mode == FileMode.WriteTruncate && closed.Path == UiPak.ConsolePath) CheckUiPak();
                    return (Status.Ok, null);
                }

                case Opcode.FileDelete:
                {
                    string path = Encoding.UTF8.GetString(payload);
                    bool removed = Files.Remove(path);
                    if (path == UiPak.ConsolePath) CheckUiPak();
                    return removed ? (Status.Ok, null) : (Status.NotFound, null);
                }

                // NOT_FOUND for a folder that is not there, as qwark answers when it cannot open it.
                case Opcode.DirList:
                {
                    string path = Encoding.UTF8.GetString(payload).TrimEnd('/');
                    if (path.Length == 0) return (Status.BadArg, null);
                    if (!PathExists(path)) return (Status.NotFound, null);

                    string prefix = path + "/";
                    var entries = new List<(bool IsDir, uint Size, string Name)>();

                    foreach (var directory in Directories)
                    {
                        if (!directory.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var rest = directory[prefix.Length..];
                        if (rest.Length == 0 || rest.Contains('/')) continue;
                        entries.Add((true, 0, rest));
                    }

                    foreach (var (file, content) in Files)
                    {
                        if (!file.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var rest = file[prefix.Length..];
                        int slash = rest.IndexOf('/');
                        if (slash < 0) entries.Add((false, (uint)content.Length, rest));
                        else
                        {
                            var child = rest[..slash];
                            if (!entries.Any(e => e.IsDir && e.Name == child)) entries.Add((true, 0, child));
                        }
                    }

                    int size = 2 + entries.Sum(e => 6 + Encoding.UTF8.GetByteCount(e.Name));
                    var buffer = new byte[size];
                    var w = new SpanWriter(buffer);
                    w.WriteU16((ushort)entries.Count);
                    foreach (var entry in entries)
                    {
                        var name = Encoding.UTF8.GetBytes(entry.Name);
                        w.WriteU8(entry.IsDir ? (byte)1 : (byte)0);
                        w.WriteU8((byte)name.Length);
                        w.WriteU32(entry.Size);
                        w.WriteBytes(name);
                    }

                    return (Status.Ok, buffer);
                }

                // ------------------------------------------- 5.12 save files, revision 1.9

                case Opcode.SaveFileInfo:
                {
                    // A module before revision 1.15 on a platform that cannot patch code refuses
                    // the block outright; a game with no helper is an OK answer with `supported` 0.
                    if (SaveFileUnsupported) return (Status.Unsupported, null);
                    if (!SaveFileSupported) return (Status.Ok, SaveFileInfo.None.ToBytes());

                    // Revision 1.15: where code cannot be patched, `installed` is whether the RPCS3
                    // patch put the helper in at this boot, and a helper that is not in never runs.
                    bool installed = !NoCodePatches || SaveFileHelperInstalled || SaveFileOwnSystem;

                    byte pending = 0;
                    if (_setAsidePending > 0) pending |= SaveFileInfo.PendingSetAside;
                    if (_loadPending > 0) pending |= SaveFileInfo.PendingLoad;
                    if (TransferRunning) pending |= SaveFileInfo.PendingTransfer;

                    // The helper clears its own request byte a frame or two later; counting the
                    // polls down stands in for that, so a client's wait loop is exercised.
                    if (_setAsidePending > 0) _setAsidePending--;
                    if (_loadPending > 0) _loadPending--;
                    AdvanceTransfer();

                    var info = new SaveFileInfo(true, installed, installed && SaveFileRunning, pending,
                                                (uint)SaveFileBuffer.Length,
                                                _transferDone, _transferTotal, _transferError, _transferReason);
                    return (Status.Ok, info.ToBytes());
                }

                // Revision 1.15: the helper as words and bytes, for the RPCS3 patch the client
                // writes. A module from before it does not know the op at all.
                case Opcode.SaveFilePatch:
                {
                    if (SaveFileUnsupported) return (Status.UnknownOp, null);
                    if (EnforceIngame && _session.State != SessionState.Ingame) return (Status.NotIngame, null);
                    if (!SaveFileSupported || SaveFileOwnSystem) return (Status.Unsupported, null);

                    return (Status.Ok,
                        new PatchReply(SaveFilePatchStamp, SaveFilePatchWords, SaveFilePatchBytes).ToBytes());
                }

                // Revision 1.17: the running game's code switches, for the same RPCS3 patch file.
                case Opcode.SwitchPatch:
                {
                    if (SwitchPatchUnknown) return (Status.UnknownOp, null);
                    if (EnforceIngame && _session.State != SessionState.Ingame) return (Status.NotIngame, null);
                    if (!CodeSwitchesSupported) return (Status.Unsupported, null);

                    if (SwitchPatchPayload is { } raw) return (Status.Ok, raw);

                    var reply = SwitchPatch ?? SwitchPatchFor(_session.Game, Describe.Features);
                    SwitchPatchCount++;
                    return (Status.Ok, reply.ToBytes());
                }

                case Opcode.SaveFileRead:
                {
                    if (SaveFileHelperMissing || !SaveFileSupported) return (Status.Unsupported, null);
                    if (payload.Length < 8) return (Status.BadArg, null);

                    var r = new SpanReader(payload);
                    uint offset = r.ReadU32();
                    uint length = r.ReadU32();

                    if (length == 0 || length > QwarkClient.MaxReadLength) return (Status.BadArg, null);
                    if (offset >= (uint)SaveFileBuffer.Length) return (Status.BadArg, null);
                    if (SaveFileReadFailsFrom is uint fails && offset >= fails)
                    {
                        return (Status.Busy, null);
                    }

                    // A read that runs off the end is trimmed, as section 5.12 has it.
                    uint left = (uint)SaveFileBuffer.Length - offset;
                    if (length > left) length = left;

                    return (Status.Ok, SaveFileBuffer.AsSpan((int)offset, (int)length).ToArray());
                }

                case Opcode.SaveFileWrite:
                {
                    if (SaveFileHelperMissing || !SaveFileSupported) return (Status.Unsupported, null);
                    if (payload.Length < 5) return (Status.BadArg, null);

                    var r = new SpanReader(payload);
                    uint offset = r.ReadU32();
                    var data = r.ReadRest();

                    if (data.Length > QwarkClient.MaxWriteLength) return (Status.BadArg, null);
                    if (offset >= (uint)SaveFileBuffer.Length) return (Status.BadArg, null);
                    // Unlike a read, a write past the end is refused rather than trimmed.
                    if (offset + (uint)data.Length > (uint)SaveFileBuffer.Length) return (Status.BadArg, null);

                    data.CopyTo(SaveFileBuffer.AsSpan((int)offset));
                    SaveFileOrder.Add($"write {offset}");
                    return (Status.Ok, null);
                }

                // ------------------------------------ 5.13 the library, revision 1.10

                case Opcode.SaveFileCategories:
                {
                    if (SaveFileUnsupported || !SaveFileSupported) return (Status.Unsupported, null);
                    if (TransferRunning) return (Status.Busy, null);

                    var categories = SaveFileCategories();
                    var buffer = new byte[1 + categories.Length * ConsoleSaveFile.NameLength];
                    var w = new SpanWriter(buffer);
                    w.WriteU8((byte)categories.Length);
                    foreach (var category in categories) w.WriteFixedString(category, ConsoleSaveFile.NameLength);
                    return (Status.Ok, buffer);
                }

                case Opcode.SaveFileList:
                {
                    if (SaveFileUnsupported || !SaveFileSupported) return (Status.Unsupported, null);
                    if (payload.Length < ConsoleSaveFile.NameLength) return (Status.BadArg, null);
                    if (TransferRunning) return (Status.Busy, null);

                    var category = new SpanReader(payload).ReadFixedString(ConsoleSaveFile.NameLength);
                    if (!SaveFileCategories().Contains(category, StringComparer.OrdinalIgnoreCase))
                    {
                        return (Status.NotFound, null);
                    }

                    return (Status.Ok, ConsoleSaveFile.EncodeList(SaveFileList(category)));
                }

                case Opcode.SaveFileStore:
                case Opcode.SaveFileRestore:
                {
                    if (SaveFileHelperMissing || !SaveFileSupported) return (Status.Unsupported, null);
                    if (payload.Length < 2 * ConsoleSaveFile.NameLength) return (Status.BadArg, null);

                    var r = new SpanReader(payload);
                    var category = r.ReadFixedString(ConsoleSaveFile.NameLength);
                    var name = r.ReadFixedString(ConsoleSaveFile.NameLength);

                    if (!name.EndsWith(SaveFileLibrary.Extension, StringComparison.Ordinal))
                    {
                        return (Status.BadArg, null);
                    }

                    // One aside buffer, so one transfer: a second is refused, not queued.
                    if (TransferRunning || _loadPending > 0 || _setAsidePending > 0)
                    {
                        _transferError = SaveFileError.BufferBusy;
                        _transferReason = SaveFileReason.None;
                        return (Status.Busy, null);
                    }

                    // Builds 43 and 53: a game that is not sitting still refuses both before a file
                    // is touched, and one with no save yet refuses a STORE. A RESTORE brings its own
                    // save, so "no save" only stops one after the copy (SaveFileTransferError).
                    if (SaveFileRefusal is SaveFileError.NotIdle or SaveFileError.NoUiPak
                        || (SaveFileRefusal == SaveFileError.NoSave && opcode == Opcode.SaveFileStore))
                    {
                        _transferError = SaveFileRefusal;
                        _transferReason = SaveFileRefusalReason;
                        return (Status.Busy, null);
                    }

                    var path = SaveFilePath(category, name);

                    if (opcode == Opcode.SaveFileStore)
                    {
                        SaveFileLibraryOrder.Add($"store {category}/{name}");

                        // The game fills the buffer first, then the console copies it out.
                        SaveFileBuffer = (byte[])SaveAsideContent.Clone();
                        var stored = (byte[])SaveFileBuffer.Clone();
                        BeginTransfer((uint)stored.Length, waitForSetAside: true, () =>
                        {
                            Files[path] = stored;
                            Files[path + QwarkClient.SaveFileSumExtension] =
                                Encoding.ASCII.GetBytes(Crc32.ToSumText(Crc32.Compute(stored)));
                        });

                        return (Status.Ok, null);
                    }

                    SaveFileLibraryOrder.Add($"restore {category}/{name}");

                    if (!Files.TryGetValue(path, out var content))
                    {
                        _transferError = SaveFileError.FileMissing;
                        _transferReason = SaveFileReason.None;
                        return (Status.NotFound, null);
                    }

                    if (content.Length != SaveFileBuffer.Length)
                    {
                        _transferError = SaveFileError.ShortFile;
                        _transferReason = SaveFileReason.None;
                        return (Status.BadArg, null);
                    }

                    BeginTransfer((uint)content.Length, waitForSetAside: false, () =>
                    {
                        SaveFileBuffer = (byte[])content.Clone();
                        LoadedSaveFile = (byte[])content.Clone();
                        _loadPending = Math.Max(1, SaveFilePendingPolls);
                    });

                    return (Status.Ok, null);
                }

                case Opcode.SaveFileCategory:
                {
                    if (SaveFileUnsupported || !SaveFileSupported) return (Status.Unsupported, null);
                    if (payload.Length < 1 + ConsoleSaveFile.NameLength) return (Status.BadArg, null);
                    if (TransferRunning) return (Status.Busy, null);

                    var op = (SaveFileCategoryOp)payload[0];
                    var name = new SpanReader(payload[1..]).ReadFixedString(ConsoleSaveFile.NameLength);
                    if (name.Length == 0 || name.Contains('/') || name.StartsWith('.'))
                    {
                        return (Status.BadArg, null);
                    }

                    var folder = $"{SaveFileRoot}/{name}";

                    if (op == SaveFileCategoryOp.Create)
                    {
                        if (!Directories.Contains(folder, StringComparer.Ordinal)) Directories.Add(folder);
                        return (Status.Ok, null);
                    }

                    if (op != SaveFileCategoryOp.Delete) return (Status.BadArg, null);
                    if (!SaveFileCategories().Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        return (Status.NotFound, null);
                    }

                    // The sidecars are swept up; a save that is still there refuses the delete.
                    var prefix = folder + "/";
                    var left = Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                    foreach (var key in left.Where(k => k.EndsWith(QwarkClient.SaveFileSumExtension, StringComparison.Ordinal)))
                    {
                        Files.Remove(key);
                    }

                    if (Files.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)))
                    {
                        return (Status.IoError, null);
                    }

                    Directories.RemoveAll(d => d == folder);
                    return (Status.Ok, null);
                }

                case Opcode.FileRename:
                {
                    if (payload.Length < 3) return (Status.BadArg, null);

                    int fromLength = (payload[0] << 8) | payload[1];
                    if (fromLength <= 0 || payload.Length <= 2 + fromLength) return (Status.BadArg, null);

                    string from = Encoding.UTF8.GetString(payload, 2, fromLength);
                    string to = Encoding.UTF8.GetString(payload, 2 + fromLength, payload.Length - 2 - fromLength);

                    if (!Files.TryGetValue(from, out var moving)) return (Status.NotFound, null);
                    if (Files.ContainsKey(to)) return (Status.BadArg, null);

                    Files.Remove(from);
                    Files[to] = moving;
                    if (from == UiPak.ConsolePath || to == UiPak.ConsolePath) CheckUiPak();
                    return (Status.Ok, null);
                }

                case Opcode.ManipList:
                case Opcode.ManipSelect:
                case Opcode.ManipOptions:
                case Opcode.ManipApply:
                    return HandleManips(opcode, payload);

                // ------------------------------------------- 5.15 Lua, revision 1.27

                case Opcode.LuaExec:
                case Opcode.LuaStatus:
                case Opcode.LuaPatch:
                    return HandleLua(opcode, payload);

                default:
                    return (Status.UnknownOp, null);
            }
        }
    }

    private sealed class OpenFile
    {
        public OpenFile(string path, FileMode mode)
        {
            Path = path;
            Mode = mode;
        }

        public string Path { get; }

        public FileMode Mode { get; }

        public int Position { get; set; }
    }

    private readonly Dictionary<uint, OpenFile> _openFiles = new();
    private uint _nextHandle = 1;

    private bool InRange(uint address, uint length) =>
        address >= MemoryBase && address + length <= MemoryBase + (uint)Memory.Length;

    private TelemetryPacket BuildTelemetry()
    {
        var watches = Watches.Select(w =>
        {
            bool valid = InRange(w.Address, w.Size) && _session.State == SessionState.Ingame;
            ulong value = 0;
            if (valid)
            {
                int offset = (int)(w.Address - MemoryBase);
                for (int i = 0; i < w.Size; i++) value = (value << 8) | Memory[offset + i];
            }

            return new WatchValue(w.Id, w.Size, valid, value);
        }).ToArray();

        return new TelemetryPacket(ReportedSession(), watches);
    }

    private async Task TelemetryLoopAsync()
    {
        using var udp = new UdpClient();
        while (!_cts.IsCancellationRequested)
        {
            IPEndPoint? target;
            byte[] bytes;
            List<byte[]>? pushes = null;
            lock (_gate)
            {
                // The tick thread runs at 120 Hz and telemetry goes out every fourth tick.
                _session = _session with { Tick = _session.Tick + 4 };

                // The pad is read through the game module, so a title there is none for leaves it
                // where the session put it: at rest.
                if (AnimateInput && !_unknownGame) _session = _session with
                {
                    PadMask = (uint)PadButtons.All[(_session.Tick / 60) % PadButtons.All.Length].Button,
                    Analog = new[]
                    {
                        MathF.Sin(_session.Tick / 40f),
                        MathF.Cos(_session.Tick / 40f),
                        MathF.Sin(_session.Tick / 25f),
                        MathF.Cos(_session.Tick / 25f),
                    },
                };

                target = _telemetryTarget;
                bytes = target is null ? Array.Empty<byte>() : BuildTelemetry().ToBytes();

                // One copy of each pending autosplit event per tick, on the telemetry socket.
                if (target is not null && _autosplitPushes.Count > 0)
                {
                    pushes = _autosplitPushes.Select(p => AutosplitDatagram.Build(p.Event)).ToList();
                    for (int i = _autosplitPushes.Count - 1; i >= 0; i--)
                    {
                        var (ev, left) = _autosplitPushes[i];
                        if (left <= 1) _autosplitPushes.RemoveAt(i);
                        else _autosplitPushes[i] = (ev, left - 1);
                    }
                }
            }

            if (target is not null && !TelemetryMuted)
            {
                try
                {
                    await udp.SendAsync(bytes, bytes.Length, target);
                    foreach (var push in pushes ?? Enumerable.Empty<byte[]>())
                    {
                        await udp.SendAsync(push, push.Length, target);
                    }
                }
                catch (SocketException)
                {
                    // The subscriber went away.
                }
            }

            try
            {
                await Task.Delay(TelemetryInterval, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The AUTO bit each TOGGLE row carries on the wire: the row's own, and the toggle's bit in
    /// <c>toggle_auto</c>, which qwark ORs in as it answers (features.c). It is why two DESCRIBE
    /// answers from one module differ once an "on boot" box has been ticked in between.
    /// </summary>
    /// <summary>On answers ACTION_STATUS UNKNOWN_OP, as a module before build 59 does.</summary>
    public bool ActionStatusUnknown { get; set; }

    /// <summary>How many ACTION_STATUS requests the fake has answered, for the tests of the client's asking.</summary>
    public int ActionStatusAsks { get; private set; }

    /// <summary>
    /// The line qwark words for an ACTION's status word (ACTION_STATUS, revision 1.34), as its
    /// action_status does for UYA's Reset trophies and ToD's Cache cutscenes (rac3.c, tod_cache.c):
    /// the fake console stands in for the module here, and the client draws what it is sent.
    /// </summary>
    public static ActionStatusLine ActionLine(GameId game, Feature action, uint word)
    {
        if (game == GameId.Tod && action.Id == CutsceneCacheStatus.FeatureId)
        {
            var c = CutsceneCacheStatus.Parse(word);
            return c.State switch
            {
                CutsceneCacheState.Waiting => new(StatusTone.Busy, c.Wait == CutsceneCacheWait.Warmer
                    ? "Cutscene cache: waiting for the game's level caching to start..."
                    : "Cutscene cache: waiting for gameplay..."),
                CutsceneCacheState.Caching => new(StatusTone.Busy, $"Caching cutscenes: {c.Planet ?? "a planet"} {c.Percent}%"),
                // Revision 1.34: Done's detail bit0 is the Japanese sound files.
                CutsceneCacheState.Done => new(StatusTone.Good, c.MiBPerSecond is { } rate
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"Cutscenes cached ({c.Seconds} s, {rate:0.0} MiB/s{((c.Detail & 1) != 0 ? ", Japanese audio" : "")})")
                    : (c.Detail & 1) != 0 ? "Cutscenes already cached (all three planets, Japanese audio)"
                    : "Cutscenes already cached (all three planets)"),
                CutsceneCacheState.Failed => new(StatusTone.Bad, c.Failure switch
                {
                    CutsceneCacheFailure.TooLateCobalia => "Cutscene cache: too late for Cobalia, the run got there first",
                    CutsceneCacheFailure.TooLateStratusCity => "Cutscene cache: too late for Stratus City, the run got there first",
                    CutsceneCacheFailure.TooLateFastoon => "Cutscene cache: too late for Fastoon, the run got there first",
                    CutsceneCacheFailure.Disabled => "Cutscene caching stopped: Disable cutscene caching is on",
                    CutsceneCacheFailure.UnknownSoundFile => "Cutscene caching stopped: the game's cutscene sound file is not one qwark knows",
                    _ => "Cutscene caching stopped: the game stopped reading",
                }),
                _ => new(StatusTone.None, ""),
            };
        }

        var s = TrophyResetStatus.Parse(word);
        return s.State switch
        {
            TrophyResetState.Running => new(StatusTone.Busy, s.Step switch
            {
                TrophyResetStep.Deleting => "Trophies: resetting... (deleting)",
                TrophyResetStep.Registering when s.Registrations >= 2 => $"Trophies: resetting... (registering, attempt {s.Registrations})",
                TrophyResetStep.Registering => "Trophies: resetting... (registering)",
                _ => "Trophies: resetting...",
            }),
            TrophyResetState.Ready => new(StatusTone.Good, $"Trophies ready ({s.Seconds} s)"),
            TrophyResetState.Failed => new(StatusTone.Bad, "Trophy reset failed: " + s.Failure switch
            {
                TrophyResetFailure.DeleteStopped => "a trophy file could not be deleted",
                TrophyResetFailure.Unregistered => "the game could not re-register its trophies",
                TrophyResetFailure.NoAnswer => "your console did not answer, restart the game",
                TrophyResetFailure.LoadEnded => "the Veldin load ended first",
                TrophyResetFailure.GameRefused => "the game refused it",
                TrophyResetFailure.NotTaken => "the game did not respond",
                TrophyResetFailure.Refused when s.RefusedWith == Status.NotFound => "trophy folder not found",
                TrophyResetFailure.Refused => $"refused (status {(int)s.RefusedWith})",
                TrophyResetFailure.Stopped => "the game changed under it",
                _ => $"reason {s.Detail}",
            }),
            _ => new(StatusTone.None, ""),
        };
    }
    public static DescribeResult WithAutoFlags(DescribeResult describe, ulong toggleAuto) =>
        describe with
        {
            Features = describe.Features
                .Select(f => f.Kind == FeatureKind.Toggle && f.Id < 64 && (toggleAuto & (1UL << f.Id)) != 0
                    ? f with { Flags = f.Flags | FeatureFlags.Auto }
                    : f)
                .ToArray(),
        };

    public static byte[] EncodeDescribe(DescribeResult describe)
    {
        int size = 1 + 1 + describe.Groups.Length * 24 + 1 + describe.Readouts.Length * 24 + 1
                   + describe.Features.Length * Feature.Size
                   + (describe.Extension is null ? 0 : 1 + DescribeExtension.Length);
        var buffer = new byte[size];
        var w = new SpanWriter(buffer);
        w.WriteU8((byte)describe.Game);
        w.WriteU8((byte)describe.Groups.Length);
        foreach (var group in describe.Groups) w.WriteFixedString(group, 24);
        w.WriteU8((byte)describe.Readouts.Length);
        foreach (var readout in describe.Readouts) w.WriteFixedString(readout, 24);
        w.WriteU8((byte)describe.Features.Length);
        foreach (var feature in describe.Features) w.WriteBytes(feature.ToBytes());
        // Qwark revision 1.34: the extension after the features, as a module from build 59 sends it.
        if (describe.Extension is { } ext) w.WriteBytes(ext.ToBytes());
        return buffer;
    }

    public void Dispose()
    {
        _cts.Cancel();
        DropClients();
        try { _listener.Stop(); } catch { /* already stopped */ }
        _cts.Dispose();
    }
}
