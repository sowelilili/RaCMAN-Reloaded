using System.Text;

namespace RaCMAN.Protocol;

/// <summary>The 164-byte session info block, section 3 of PROTOCOL.md (revision 1.1).</summary>
public sealed record SessionInfo(
    byte ProtocolVersion,
    byte QwarkVersion,
    SessionState State,
    GameId Game,
    uint Generation,
    uint Tick,
    string TitleId,
    SessionFlags Flags,
    byte SelectedSlot,
    byte SelectedPlanet,
    PlanetFlags PlanetFlags,
    byte CurrentPlanet,
    float PosX,
    float PosY,
    float PosZ,
    uint PadMask,
    float[] Analog,
    uint[] Readout,
    ulong ToggleState,
    ulong ToggleAuto,
    ulong FreezeActive,
    uint ModLoaded,
    uint ModAuto,
    uint ModPrevious)
{
    public const int Size = 164;

    /// <summary>Length of <c>readout[]</c>, section 3. Sixteen since revision 1.1.</summary>
    public const int ReadoutCount = 16;

    /// <summary>A <c>Feature.Readout</c> of this value means the feature mirrors no readout.</summary>
    public const byte NoReadout = 0xFF;

    public bool PreviousPending => (Flags & SessionFlags.PreviousPending) != 0;

    /// <summary>qwark is running against an emulator (RPCS3) rather than on a console.</summary>
    public bool IsEmulator => (Flags & SessionFlags.Emulator) != 0;

    /// <summary>
    /// The platform refuses code patches, so everything that would write an instruction — a
    /// WRITES_CODE toggle, a mod, a client patch — is answered UNSUPPORTED. The panels grey those
    /// controls out rather than offer a button whose only outcome is an error toast.
    /// </summary>
    public bool CodePatchesUnsupported => (Flags & SessionFlags.NoCodePatches) != 0;

    /// <summary>
    /// The running game's code switches are in memory (revision 1.17): an RPCS3 patch put them there
    /// when the game booted, so the WRITES_CODE features work on a platform that refuses code
    /// patches, through their flag bytes. Never set on a console.
    /// </summary>
    public bool CodeSwitches => (Flags & SessionFlags.CodeSwitches) != 0;

    /// <summary>
    /// Whether a WRITES_CODE feature is out of reach this session: the platform refuses code patches
    /// and the code switches are not in the game. On a console, and under RPCS3 once the switches
    /// are in, those features work like any other.
    /// </summary>
    public bool CodeFeaturesUnavailable => CodePatchesUnsupported && !CodeSwitches;

    /// <summary>
    /// The module can say how much memory the VSH has free (revision 1.22): VSH_MEMORY answers
    /// with figures. Set by the PS3 module, never by qwark-rpcs3 or a module from before the op,
    /// so it is what the client asks on rather than sending a request that can only be refused.
    /// </summary>
    public bool VshMemory => (Flags & SessionFlags.VshMemory) != 0;

    /// <summary>
    /// The console is holding every combo off until COMBO_ENABLE turns them back on (revision
    /// 1.12). The switch is the console's, kept in its config, so this is what the checkbox on the
    /// Combos panel draws itself from rather than anything the client remembers.
    /// </summary>
    public bool CombosOff => (Flags & SessionFlags.CombosOff) != 0;

    /// <summary>
    /// The console menu leaves the game's Help row alone (revision 1.23): MENU_HELP's setting, kept
    /// in the console's config, which the Combos panel's In-game menus box draws itself from.
    /// </summary>
    public bool MenuHelpOff => (Flags & SessionFlags.MenuHelpOff) != 0;

    /// <summary>
    /// The console's ui.pak is missing or not the running module's (revision 1.23, build 55), so
    /// the Trainer menu cannot load in games. Only a console module of build 55 or later sets it.
    /// </summary>
    public bool UiPakBad => (Flags & SessionFlags.UiPakBad) != 0;

    /// <summary>
    /// The per-user settings bits of byte 29, <c>flags2</c> (revision 1.24, build 56): bits 1 to 3,
    /// and nothing else. Byte 29 was pad, and so 0, on every earlier module. Its bit0 is USB_MODS,
    /// which is not a profile bit: it is masked out here (<see cref="ProfileBits"/>), so a console
    /// with USB mods and no per-user settings reads as having none. Not a positional member, so
    /// every <c>new SessionInfo(...)</c> and <c>with</c> written before it still compiles.
    /// </summary>
    public ProfileFlags ProfileFlags { get; init; }

    /// <summary>The bits of byte 29 that are about per-user settings: 0x0E.</summary>
    public const ProfileFlags ProfileBits = ProfileFlags.Supported | ProfileFlags.On | ProfileFlags.Active;

    /// <summary>
    /// Byte 30, <c>profile_seq</c> (revision 1.24): goes up by one, wrapping, whenever the active
    /// profile or the settings behind it change other than by a single key write. A client that
    /// sees it move reads PROFILE_INFO and its usual lists again.
    /// </summary>
    public byte ProfileSeq { get; init; }

    /// <summary>Byte 29 bit1: the module has per-user settings for this console's users. The capability bit.</summary>
    public bool ProfilesSupported => (ProfileFlags & ProfileFlags.Supported) != 0;

    /// <summary>Byte 29 bit2: the console-wide per-user settings switch is on.</summary>
    public bool ProfilesOn => (ProfileFlags & ProfileFlags.On) != 0;

    /// <summary>Byte 29 bit3: the per-user settings in use are a signed-in user's profile.</summary>
    public bool ProfileActive => (ProfileFlags & ProfileFlags.Active) != 0;

    /// <summary>Byte 29, <c>flags2</c> (revision 1.24); 0 from every earlier module.</summary>
    public SessionFlags2 Flags2 { get; init; }

    /// <summary>Byte 31, <c>flags3</c> (revision 1.30); 0 from every earlier module.</summary>
    public SessionFlags3 Flags3 { get; init; }

    /// <summary>The module has the run-start warnings and answers RUN_WARN (flags3 bit0).</summary>
    public bool HasRunWarnings => (Flags3 & SessionFlags3.RunWarnings) != 0;

    /// <summary>The console's <c>run.warnings</c> is 0 (flags3 bit1): a run start says nothing.</summary>
    public bool RunWarningsOff => (Flags3 & SessionFlags3.RunWarningsOff) != 0;

    /// <summary>
    /// The module has qwark revision 1.33's settings (flags3 bit5): RUN_WARN takes 2, cheats only,
    /// and it answers REBOOT_APPLY.
    /// </summary>
    public bool HasSettings133 => (Flags3 & SessionFlags3.Settings133) != 0;

    /// <summary>The console's <c>run.warnings</c> is 2 (flags3 bit6): a run start says the cheats line alone.</summary>
    public bool RunWarningsCheatsOnly => (Flags3 & SessionFlags3.RunWarningsCheats) != 0;

    /// <summary>The console's Cheat warnings, from flags3 bits 1 and 6.</summary>
    public RunWarningMode RunWarnings =>
        RunWarningsOff ? RunWarningMode.Off
        : RunWarningsCheatsOnly ? RunWarningMode.CheatsOnly
        : RunWarningMode.ModsAndCheats;

    /// <summary>The module answers TELEMETRY_RATE (flags3 bit2, qwark revision 1.32).</summary>
    public bool HasTelemetryRate => (Flags3 & SessionFlags3.TelemetryRate) != 0;

    /// <summary>The module has Show XMB inputs and answers VSH_PAD (flags3 bit7, qwark revision 1.37).</summary>
    public bool HasVshPad => (Flags3 & SessionFlags3.VshPad) != 0;

    /// <summary>
    /// The telemetry rates TELEMETRY_RATE takes, in the order of flags3 bits 3-4's codes: 15 Hz,
    /// code 3, since revision 1.37 (module build 62), which a module before it refuses with BAD_ARG.
    /// </summary>
    public static IReadOnlyList<int> TelemetryRates { get; } = new[] { 30, 60, 120, 15 };

    /// <summary>The first qwark build whose TELEMETRY_RATE takes 15 Hz (revision 1.37).</summary>
    public const byte TelemetryRate15Build = 62;

    /// <summary>
    /// Whether a module of <paramref name="qwarkBuild"/> with the switch takes <paramref name="hz"/>:
    /// no bit says it, so 15 Hz goes by the build, as qwark's own refusal does.
    /// </summary>
    public static bool ModuleTakesTelemetryRate(int hz, byte qwarkBuild) =>
        TelemetryRates.Contains(hz) && (hz != 15 || qwarkBuild >= TelemetryRate15Build);

    /// <summary>
    /// How often the console sends telemetry, in Hz: flags3 bits 3-4 (revision 1.32). 30 from a
    /// module without the switch, which always sent at 30 Hz. A module from revision 1.33 sends 60
    /// when its config.txt does not name a rate, which these bits say like any other.
    /// </summary>
    public int TelemetryHz
    {
        get
        {
            if (!HasTelemetryRate) return 30;
            int code = ((int)(Flags3 & SessionFlags3.TelemetryRateMask)) >> 3;
            return code < TelemetryRates.Count ? TelemetryRates[code] : 30;
        }
    }

    /// <summary>The flags3 bits a module with the switch sends for <paramref name="hz"/>; for the fake and the tests.</summary>
    public static SessionFlags3 TelemetryRateBits(int hz) =>
        SessionFlags3.TelemetryRate | (SessionFlags3)(Math.Max(0, TelemetryRates.ToList().IndexOf(hz)) << 3);

    /// <summary>
    /// The module reads mods off the console's USB drives (revision 1.24): MOD_USB_LIST answers,
    /// and a mod only a drive has loads with MOD_LOAD, which copies it in first.
    /// </summary>
    public bool UsbMods => (Flags2 & SessionFlags2.UsbMods) != 0;

    /// <summary>
    /// The bits of byte 29 that are not the profile's: USB_MODS, DEV, the two game-module bits and
    /// NO_MENU.
    /// </summary>
    public const SessionFlags2 Flags2Bits =
        SessionFlags2.UsbMods | SessionFlags2.Dev | SessionFlags2.GameModuleBad | SessionFlags2.GameWaiting
        | SessionFlags2.NoMenu;

    /// <summary>
    /// The running game has no console menu (revision 1.28, <c>flags2</c> bit7): Tools of
    /// Destruction. The Combos panel then leaves out the menu's combo and the In-game menus switch.
    /// </summary>
    public bool NoConsoleMenu => (Flags2 & SessionFlags2.NoMenu) != 0;

    /// <summary>
    /// The module is a test build (revision 1.24, <c>flags2</c> bit4): its build number is the one
    /// every test build before the next release reports, so <see cref="BuildId"/> says which it is.
    /// </summary>
    public bool DevBuild => (Flags2 & SessionFlags2.Dev) != 0;

    /// <summary>
    /// The running game's module is missing, broken, would not load or is another build's
    /// (revision 1.26, <c>flags2</c> bit5). Only a module whose games are modules sets it, only
    /// while INGAME, and <see cref="Game"/> reads <see cref="GameId.None"/> while it does.
    /// GAME_MODULE says which game and why.
    /// </summary>
    public bool GameModuleBad => (Flags2 & SessionFlags2.GameModuleBad) != 0;

    /// <summary>
    /// The running game's module is on the console and waits for the VSH's memory; it loads by
    /// itself when there is room (revision 1.26, <c>flags2</c> bit6). <see cref="Game"/> reads
    /// <see cref="GameId.None"/> until it does.
    /// </summary>
    public bool GameWaiting => (Flags2 & SessionFlags2.GameWaiting) != 0;

    /// <summary>
    /// The session is a game whose module is not in yet, waiting or with none to be had: INGAME
    /// with <c>game</c> 0, as an unknown title reads, but a game this client can name all the same
    /// (from GAME_MODULE). The memory tools work, and the unknown-title wording does not apply.
    /// </summary>
    public bool GameModulePending => IsIngame && (GameModuleBad || GameWaiting);

    /// <summary>
    /// The build ID HELLO carries after SessionInfo (revision 1.24): the CRC of the module's
    /// sources, or 0 when there is none (qwark-rpcs3, or a module before the revision, whose HELLO
    /// is SessionInfo alone). Only <see cref="ParseHello"/> fills it in; GET_STATE and telemetry
    /// carry no ID, so a session read from them has 0 here.
    /// </summary>
    public uint BuildId { get; init; }

    /// <summary>The bytes HELLO's ID takes after SessionInfo.</summary>
    public const int HelloBuildIdSize = 4;

    public bool IsIngame => State == SessionState.Ingame;

    /// <summary>
    /// The console is running a title qwark has no game module for: INGAME, the title id filled in
    /// and the game left at <see cref="GameId.None"/>. The memory ops answer for such a session and
    /// every game op answers UNSUPPORTED, so the client offers the memory tools and nothing else.
    /// </summary>
    public bool IsUnknownGame => State == SessionState.Ingame && Game == GameId.None;

    /// <summary>
    /// What to call the game on screen. "no game" belongs to the XMB, where nothing is running at
    /// all; a title the module has nothing for is a game, just not one this client can name.
    /// </summary>
    public string GameName => GameModulePending ? "Game support not loaded"
        : IsUnknownGame ? "Unknown game" : Game.DisplayName();

    /// <summary>The readout at <paramref name="index"/>, or null when the index names none.</summary>
    public uint? ReadoutAt(int index) =>
        index >= 0 && index < Readout.Length ? Readout[index] : null;

    public static SessionInfo Empty { get; } = new(
        1, 0, SessionState.Xmb, GameId.None, 0, 0, string.Empty, SessionFlags.None, 0, 0,
        Protocol.PlanetFlags.None, 0, 0, 0, 0, 0, new float[4], new uint[ReadoutCount], 0, 0, 0, 0, 0, 0);

    public static SessionInfo Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < Size)
        {
            throw new ProtocolException($"SessionInfo needs {Size} bytes, got {payload.Length}");
        }

        var r = new SpanReader(payload[..Size]);
        byte protocolVersion = r.ReadU8();
        byte qwarkVersion = r.ReadU8();
        var state = (SessionState)r.ReadU8();
        var game = (GameId)r.ReadU8();
        uint generation = r.ReadU32();
        uint tick = r.ReadU32();
        string titleId = r.ReadFixedString(12);
        var flags = (SessionFlags)r.ReadU8();
        byte selectedSlot = r.ReadU8();
        byte selectedPlanet = r.ReadU8();
        var planetFlags = (PlanetFlags)r.ReadU8();
        byte currentPlanet = r.ReadU8();
        byte flags2Byte = r.ReadU8();
        var profileFlags = (ProfileFlags)flags2Byte & ProfileBits;
        var flags2 = (SessionFlags2)flags2Byte & Flags2Bits;
        byte profileSeq = r.ReadU8();
        var flags3 = (SessionFlags3)r.ReadU8() & (SessionFlags3.RunWarnings | SessionFlags3.RunWarningsOff
                                                  | SessionFlags3.TelemetryRate | SessionFlags3.TelemetryRateMask
                                                  | SessionFlags3.Settings133 | SessionFlags3.RunWarningsCheats
                                                  | SessionFlags3.VshPad);
        float x = r.ReadF32();
        float y = r.ReadF32();
        float z = r.ReadF32();
        uint padMask = r.ReadU32();
        var analog = new float[4];
        for (int i = 0; i < 4; i++) analog[i] = r.ReadF32();
        var readout = new uint[ReadoutCount];
        for (int i = 0; i < ReadoutCount; i++) readout[i] = r.ReadU32();
        ulong toggleState = r.ReadU64();
        ulong toggleAuto = r.ReadU64();
        ulong freezeActive = r.ReadU64();
        uint modLoaded = r.ReadU32();
        uint modAuto = r.ReadU32();
        uint modPrevious = r.ReadU32();

        return new SessionInfo(protocolVersion, qwarkVersion, state, game, generation, tick, titleId, flags,
            selectedSlot, selectedPlanet, planetFlags, currentPlanet, x, y, z, padMask, analog, readout,
            toggleState, toggleAuto, freezeActive, modLoaded, modAuto, modPrevious)
        {
            ProfileFlags = profileFlags,
            ProfileSeq = profileSeq,
            Flags2 = flags2,
            Flags3 = flags3,
        };
    }

    /// <summary>
    /// HELLO's reply: SessionInfo, then (revision 1.24) the module's build ID, big-endian. A module
    /// before the revision sends SessionInfo alone, which reads as ID 0.
    /// </summary>
    public static SessionInfo ParseHello(ReadOnlySpan<byte> payload)
    {
        var info = Parse(payload);
        if (payload.Length < Size + HelloBuildIdSize) return info;

        uint id = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(Size, HelloBuildIdSize));
        return info with { BuildId = id };
    }

    /// <summary>HELLO's reply as a module of revision 1.24 sends it: SessionInfo and <see cref="BuildId"/>.</summary>
    public byte[] ToHelloBytes()
    {
        var buffer = new byte[Size + HelloBuildIdSize];
        Write(buffer);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(Size), BuildId);
        return buffer;
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[Size];
        Write(buffer);
        return buffer;
    }

    public void Write(Span<byte> destination)
    {
        var w = new SpanWriter(destination);
        w.WriteU8(ProtocolVersion);
        w.WriteU8(QwarkVersion);
        w.WriteU8((byte)State);
        w.WriteU8((byte)Game);
        w.WriteU32(Generation);
        w.WriteU32(Tick);
        w.WriteFixedString(TitleId, 12);
        w.WriteU8((byte)Flags);
        w.WriteU8(SelectedSlot);
        w.WriteU8(SelectedPlanet);
        w.WriteU8((byte)PlanetFlags);
        w.WriteU8(CurrentPlanet);
        w.WriteU8((byte)((byte)(ProfileFlags & ProfileBits) | (byte)(Flags2 & Flags2Bits)));
        w.WriteU8(ProfileSeq);
        w.WriteU8((byte)Flags3);
        w.WriteF32(PosX);
        w.WriteF32(PosY);
        w.WriteF32(PosZ);
        w.WriteU32(PadMask);
        for (int i = 0; i < 4; i++) w.WriteF32(i < Analog.Length ? Analog[i] : 0f);
        for (int i = 0; i < ReadoutCount; i++) w.WriteU32(i < Readout.Length ? Readout[i] : 0u);
        w.WriteU64(ToggleState);
        w.WriteU64(ToggleAuto);
        w.WriteU64(FreezeActive);
        w.WriteU32(ModLoaded);
        w.WriteU32(ModAuto);
        w.WriteU32(ModPrevious);
    }
}

/// <summary>One live watch value out of a telemetry packet.</summary>
public readonly record struct WatchValue(byte Id, byte Size, bool Valid, ulong Value);

/// <summary>The UDP telemetry packet, section 4 of PROTOCOL.md. GET_STATE returns these bytes too.</summary>
public sealed record TelemetryPacket(SessionInfo Session, WatchValue[] Watches)
{
    public static ReadOnlySpan<byte> Magic => "QWRK"u8;

    public const int MaxWatches = 64;

    public static TelemetryPacket Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4 + SessionInfo.Size + 1)
        {
            throw new ProtocolException($"telemetry packet too short: {payload.Length} bytes");
        }

        if (!payload[..4].SequenceEqual(Magic))
        {
            throw new ProtocolException("telemetry packet is missing the QWRK magic");
        }

        var session = SessionInfo.Parse(payload.Slice(4, SessionInfo.Size));
        var r = new SpanReader(payload[(4 + SessionInfo.Size)..]);
        int count = r.ReadU8();
        var watches = new WatchValue[count];
        for (int i = 0; i < count; i++)
        {
            byte id = r.ReadU8();
            byte size = r.ReadU8();
            bool valid = r.ReadU8() != 0;
            r.Skip(1);
            ulong value = r.ReadU64();
            watches[i] = new WatchValue(id, size, valid, value);
        }

        return new TelemetryPacket(session, watches);
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[4 + SessionInfo.Size + 1 + Watches.Length * 12];
        var w = new SpanWriter(buffer);
        w.WriteBytes(Magic);
        Session.Write(buffer.AsSpan(4, SessionInfo.Size));
        var tail = new SpanWriter(buffer.AsSpan(4 + SessionInfo.Size));
        tail.WriteU8((byte)Watches.Length);
        foreach (var watch in Watches)
        {
            tail.WriteU8(watch.Id);
            tail.WriteU8(watch.Size);
            tail.WriteU8(watch.Valid ? (byte)1 : (byte)0);
            tail.WriteU8(0);
            tail.WriteU64(watch.Value);
        }

        return buffer;
    }
}

/// <summary>
/// One entry of a DESCRIBE feature table, 48 bytes since revision 1.1. <c>Bits</c> is the width of
/// the field behind a VALUE, which revision 1.7 took from the row's padding; 0 is what every row
/// sent before that revision and stands for 32.
/// </summary>
public sealed record Feature(
    byte Id,
    FeatureKind Kind,
    byte Group,
    byte Aux,
    FeatureFlags Flags,
    byte Readout,
    uint Min,
    uint Max,
    string Label,
    byte Bits = 0,
    FeatureFlags2 Flags2 = FeatureFlags2.None)
{
    public const int Size = 48;

    public bool Auto => (Flags & FeatureFlags.Auto) != 0;

    /// <summary>
    /// Qwark revision 1.34: the module declares this row run-legal (<c>flags2</c> bit0), so it is
    /// drawn on the Manips page and the console never counts it as a cheat at a run start. A module
    /// before the revision sends 0 there, the pad byte it always was.
    /// </summary>
    public bool RunLegal => (Flags2 & FeatureFlags2.RunLegal) != 0;

    public bool WritesCode => (Flags & FeatureFlags.WritesCode) != 0;

    /// <summary>Triggering this ACTION makes the game write its save to the tempsave path.</summary>
    public bool SavesAside => Kind == FeatureKind.Action && (Flags & FeatureFlags.SaveAside) != 0;

    /// <summary>Triggering this ACTION makes the game load the tempsave file.</summary>
    public bool LoadsAside => Kind == FeatureKind.Action && (Flags & FeatureFlags.LoadAside) != 0;

    /// <summary>
    /// This TOGGLE mirrors a game-memory byte qwark polls: its state comes from the game, and it
    /// has no "on boot" of its own because qwark refuses FEATURE_SET_AUTO for it.
    /// </summary>
    public bool IsLive => Kind == FeatureKind.Toggle && (Flags & FeatureFlags.Live) != 0;

    /// <summary>The ENUM option count. Zero for every other kind since revision 1.1.</summary>
    public byte OptionCount => Kind == FeatureKind.Enum ? Aux : (byte)0;

    /// <summary>
    /// Bit 24 of a shade's readout while qwark works the shade out, and the FEATURE_SET value that
    /// makes it automatic again (revision 1.24, PROTOCOL.md 5.3.3).
    /// </summary>
    public const uint ColorAuto = 0x01000000;

    /// <summary>This COLOR is a shade of another, optional: worked out from it unless overridden.</summary>
    public bool IsShade => Kind == FeatureKind.Color && (Flags & FeatureFlags.Shade) != 0;

    /// <summary>This COLOR has the game's own colour to go back to (revision 1.24).</summary>
    public bool IsStock => Kind == FeatureKind.Color && (Flags & FeatureFlags.Stock) != 0;

    /// <summary>The id of the COLOR a shade follows, or null for any other row.</summary>
    public byte? ShadeOf => IsShade ? Aux : null;

    /// <summary>
    /// The width in bits of the field behind this VALUE: 8, 16 or 32, and 32 for the 0 an older
    /// module sends and for anything the console names that is not one of the three. Meaningless
    /// for the other kinds, which never carry a width.
    /// </summary>
    public int FieldBits => Bits is 8 or 16 or 32 ? Bits : 32;

    /// <summary>
    /// The field behind this VALUE is two's complement, so what the readout carries is bits rather
    /// than a number and the client has to sign-extend it (revision 1.7).
    /// </summary>
    public bool IsSigned => Kind == FeatureKind.Value && (Flags & FeatureFlags.Signed) != 0;

    /// <summary>
    /// True when there is a range worth showing the user: the console named one, or the row is
    /// signed and its width names one for it.
    /// </summary>
    public bool HasRange => IsSigned || Max > Min;

    /// <summary>
    /// The smallest value this feature accepts. A signed row takes its floor from the width, a
    /// bounded one from <see cref="Min"/>, and an unbounded unsigned one bottoms out at zero.
    /// </summary>
    public long RangeMin => IsSigned ? -(1L << (FieldBits - 1)) : Max > Min ? Min : 0L;

    /// <summary>
    /// The largest value this feature accepts, by the same reading: the width's ceiling, the
    /// console's <see cref="Max"/>, or the whole unsigned word.
    /// </summary>
    public long RangeMax =>
        IsSigned ? (1L << (FieldBits - 1)) - 1 : Max > Min ? Max : uint.MaxValue;

    /// <summary>
    /// The number behind a readout: the raw word for an unsigned feature, and the same word read
    /// as two's complement in <see cref="FieldBits"/> bits for a signed one, so the -1 the game
    /// holds in a halfword reads as -1 rather than 65535.
    /// </summary>
    public long SignExtend(uint raw)
    {
        if (!IsSigned) return raw;

        int bits = FieldBits;
        if (bits >= 32) return (int)raw;

        long mask = (1L << bits) - 1;
        long value = raw & mask;
        long sign = 1L << (bits - 1);
        return (value ^ sign) - sign;
    }

    /// <summary>
    /// What FEATURE_SET carries for <paramref name="value"/>: the low <see cref="FieldBits"/> bits,
    /// so -1 on a 16-bit field goes out as 0xFFFF and qwark writes the halfword it always wrote.
    /// The value is clamped to <see cref="RangeMin"/>..<see cref="RangeMax"/> first, so a number
    /// typed past the end of the field never wraps round into a different one.
    /// </summary>
    public uint Encode(long value)
    {
        long clamped = Math.Clamp(value, RangeMin, RangeMax);
        int bits = FieldBits;
        if (!IsSigned || bits >= 32) return unchecked((uint)clamped);
        return (uint)(clamped & ((1L << bits) - 1));
    }

    /// <summary>
    /// The index into <c>SessionInfo.readout[]</c> that mirrors this feature's current value,
    /// or null when the feature names none. Only VALUE, ENUM and COLOR ever do.
    /// </summary>
    public byte? MirrorReadout =>
        Kind is FeatureKind.Value or FeatureKind.Enum or FeatureKind.Color
        && Readout != SessionInfo.NoReadout
        && Readout < SessionInfo.ReadoutCount
            ? Readout
            : null;

    /// <summary>
    /// The index of this ACTION's status readout, a word that says what the action is doing and how
    /// it last ended (revision 1.21, PROTOCOL.md section 5.3), or null when it names none, as every
    /// ACTION did before that revision. UYA's Reset trophies is the one that does, and its word is a
    /// <see cref="TrophyResetStatus"/>.
    /// </summary>
    public byte? StatusReadout =>
        Kind == FeatureKind.Action
        && Readout != SessionInfo.NoReadout
        && Readout < SessionInfo.ReadoutCount
            ? Readout
            : null;

    public static Feature Parse(ReadOnlySpan<byte> entry)
    {
        if (entry.Length < Size)
        {
            throw new ProtocolException($"Feature needs {Size} bytes, got {entry.Length}");
        }

        var r = new SpanReader(entry[..Size]);
        byte id = r.ReadU8();
        var kind = (FeatureKind)r.ReadU8();
        byte group = r.ReadU8();
        byte aux = r.ReadU8();
        var flags = (FeatureFlags)r.ReadU8();
        byte readout = r.ReadU8();
        byte bits = r.ReadU8();
        var flags2 = (FeatureFlags2)r.ReadU8();
        uint min = r.ReadU32();
        uint max = r.ReadU32();
        string label = r.ReadFixedString(32);
        return new Feature(id, kind, group, aux, flags, readout, min, max, label, bits, flags2);
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[Size];
        var w = new SpanWriter(buffer);
        w.WriteU8(Id);
        w.WriteU8((byte)Kind);
        w.WriteU8(Group);
        w.WriteU8(Aux);
        w.WriteU8((byte)Flags);
        w.WriteU8(Readout);
        w.WriteU8(Bits);
        w.WriteU8((byte)Flags2);
        w.WriteU32(Min);
        w.WriteU32(Max);
        w.WriteFixedString(Label, 32);
        return buffer;
    }
}

/// <summary>
/// The DESCRIBE reply: groups, readout names and the feature table, and since qwark revision 1.34
/// the extension after the features (<see cref="Extension"/>), null from a module before it.
/// </summary>
public sealed record DescribeResult(GameId Game, string[] Groups, string[] Readouts, Feature[] Features)
{
    /// <summary>
    /// Qwark revision 1.34: what the module says of the game beyond its rows, or null when the
    /// reply ends with the features, as every module before the revision's does.
    /// </summary>
    public DescribeExtension? Extension { get; init; }

    public static DescribeResult Empty { get; } =
        new(GameId.None, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<Feature>());

    public static DescribeResult Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var game = (GameId)r.ReadU8();

        int ngroups = r.ReadU8();
        var groups = new string[ngroups];
        for (int i = 0; i < ngroups; i++) groups[i] = r.ReadFixedString(24);

        int nreadouts = r.ReadU8();
        var readouts = new string[nreadouts];
        for (int i = 0; i < nreadouts; i++) readouts[i] = r.ReadFixedString(24);

        int nfeatures = r.ReadU8();
        var features = new Feature[nfeatures];
        if (nfeatures > 0)
        {
            if (r.Remaining < nfeatures * Feature.Size)
            {
                throw new ProtocolException(
                    $"DESCRIBE has {r.Remaining} bytes for {nfeatures} features, needs {nfeatures * Feature.Size}");
            }

            for (int i = 0; i < nfeatures; i++) features[i] = Feature.Parse(r.ReadSpan(Feature.Size));
        }

        return new DescribeResult(game, groups, readouts, features) { Extension = DescribeExtension.Read(ref r) };
    }

    /// <summary>The ACTION flagged SAVE_ASIDE, or null when this game has no savefile helper.</summary>
    public Feature? SaveAsideAction => Array.Find(Features, f => f.SavesAside);

    /// <summary>The ACTION flagged LOAD_ASIDE, or null when this game has no savefile helper.</summary>
    public Feature? LoadAsideAction => Array.Find(Features, f => f.LoadsAside);

    /// <summary>
    /// True when the game declares both halves of the savefile helper. Whether the console
    /// actually has a helper for it is SAVEFILE_INFO's <c>supported</c> byte (revision 1.9);
    /// this only says the game asks for one.
    /// </summary>
    public bool HasSaveFileHelper => SaveAsideAction is not null && LoadAsideAction is not null;

    public string GroupName(byte index) => index < Groups.Length ? Groups[index] : $"Group {index}";

    public string ReadoutName(int index) => index >= 0 && index < Readouts.Length ? Readouts[index] : $"readout[{index}]";

    /// <summary>
    /// Whether <paramref name="other"/> lays the game out exactly as this does: the same game, the
    /// same groups and readout names in the same order, and the same rows field for field. The
    /// one thing left out is each row's AUTO bit. qwark fills it in from <c>toggle_auto</c> as it
    /// answers, so it is the user's "on boot" choice rather than part of the table: it changes with
    /// every FEATURE_SET_AUTO, telemetry carries the same bits, and two answers from one module
    /// would otherwise differ for nothing. A new connection compares the description on screen
    /// with the module's answer this way rather than byte for byte, which would take a box ticked
    /// before the link went for a different module.
    /// </summary>
    public bool SameLayoutAs(DescribeResult other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (Game != other.Game) return false;
        if (!Groups.AsSpan().SequenceEqual(other.Groups)) return false;
        if (!Readouts.AsSpan().SequenceEqual(other.Readouts)) return false;
        if (Features.Length != other.Features.Length) return false;
        if (!Equals(Extension, other.Extension)) return false;

        for (int i = 0; i < Features.Length; i++)
        {
            if (WithoutAuto(Features[i]) != WithoutAuto(other.Features[i])) return false;
        }

        return true;
    }

    private static Feature WithoutAuto(Feature feature) =>
        feature with { Flags = feature.Flags & ~FeatureFlags.Auto };
}

/// <summary>
/// Qwark revision 1.34: DESCRIBE's extension, after the features: <c>u8 ext_len</c>, then
/// <c>u8 planet_flags</c> (the PLANET_LOAD flag bits the game's load acts on), <c>u8 menu_flags</c>
/// (bit0: the in-game Trainer can come up in this game on this platform) and <c>char menu_row[16]</c>
/// (the pause-menu row the Trainer takes). What the module knows of its game, so the client keeps
/// none of it. A longer extension from a later revision is read for what this one knows.
/// </summary>
public sealed record DescribeExtension(PlanetFlags PlanetFlags, bool MenuHere, string MenuRow)
{
    /// <summary>The bytes after <c>ext_len</c> this revision sends.</summary>
    public const int Length = 18;

    public static DescribeExtension? Read(ref SpanReader r)
    {
        if (r.Remaining < 1) return null;
        int length = r.ReadU8();
        if (length < Length || r.Remaining < length) return null;
        var flags = (PlanetFlags)(r.ReadU8() & (byte)(PlanetFlags.ResetLevelFlags | PlanetFlags.ResetSpecialBolts));
        bool here = (r.ReadU8() & 1) != 0;
        string row = r.ReadFixedString(16);
        return new DescribeExtension(flags, here, row);
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[1 + Length];
        var w = new SpanWriter(buffer);
        w.WriteU8(Length);
        w.WriteU8((byte)PlanetFlags);
        w.WriteU8(MenuHere ? (byte)1 : (byte)0);
        w.WriteFixedString(MenuRow, 16);
        return buffer;
    }
}
/// <summary>How a status line is drawn: nothing, grey while under way, green once done, red when it failed.</summary>
public enum StatusTone : byte
{
    None = 0,
    Busy = 1,
    Good = 2,
    Bad = 3,
}

/// <summary>ACTION_STATUS's reply (qwark revision 1.34): the line under an ACTION's button and its tone.</summary>
public sealed record ActionStatusLine(StatusTone Tone, string Text)
{
    public static ActionStatusLine Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var tone = (StatusTone)r.ReadU8();
        int length = r.ReadU8();
        if (r.Remaining < length) throw new ProtocolException($"ACTION_STATUS has {r.Remaining} bytes for a text of {length}");
        return new ActionStatusLine(tone, System.Text.Encoding.ASCII.GetString(r.ReadSpan(length)));
    }

    public byte[] ToBytes()
    {
        var text = System.Text.Encoding.ASCII.GetBytes(Text);
        var buffer = new byte[2 + text.Length];
        buffer[0] = (byte)Tone;
        buffer[1] = (byte)text.Length;
        text.CopyTo(buffer, 2);
        return buffer;
    }
}
/// <summary>WATCH_LIST entry.</summary>
public readonly record struct WatchEntry(byte Id, byte Size, uint Address)
{
    public static WatchEntry[] ParseList(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int n = r.ReadU8();
        var result = new WatchEntry[n];
        for (int i = 0; i < n; i++)
        {
            byte id = r.ReadU8();
            byte size = r.ReadU8();
            r.Skip(2);
            uint addr = r.ReadU32();
            result[i] = new WatchEntry(id, size, addr);
        }

        return result;
    }
}

/// <summary>FREEZE_LIST entry.</summary>
public readonly record struct FreezeEntry(byte Id, byte Size, uint Address, ulong Value)
{
    public static FreezeEntry[] ParseList(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int n = r.ReadU8();
        var result = new FreezeEntry[n];
        for (int i = 0; i < n; i++)
        {
            byte id = r.ReadU8();
            byte size = r.ReadU8();
            r.Skip(2);
            uint addr = r.ReadU32();
            ulong value = r.ReadU64();
            result[i] = new FreezeEntry(id, size, addr, value);
        }

        return result;
    }
}

/// <summary>PATCH_LIST entry.</summary>
public sealed record PatchEntry(uint FirstAddress, ushort WordCount, PatchKind Kind, string Name)
{
    public static PatchEntry[] ParseList(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int n = r.ReadU8();
        var result = new PatchEntry[n];
        for (int i = 0; i < n; i++)
        {
            uint addr = r.ReadU32();
            ushort words = r.ReadU16();
            var kind = (PatchKind)r.ReadU8();
            r.Skip(1);
            string name = r.ReadFixedString(32);
            result[i] = new PatchEntry(addr, words, kind, name);
        }

        return result;
    }
}

/// <summary>One position slot of POS_LIST.</summary>
public readonly record struct PositionSlot(byte Slot, bool Filled, float X, float Y, float Z);

public sealed record PositionList(byte Planet, PositionSlot[] Slots)
{
    public static PositionList Empty { get; } = new(0, Array.Empty<PositionSlot>());

    public static PositionList Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        byte planet = r.ReadU8();
        int n = r.ReadU8();
        var slots = new PositionSlot[n];
        for (int i = 0; i < n; i++)
        {
            bool filled = r.ReadU8() != 0;
            r.Skip(3);
            float x = r.ReadF32();
            float y = r.ReadF32();
            float z = r.ReadF32();
            slots[i] = new PositionSlot((byte)i, filled, x, y, z);
        }

        return new PositionList(planet, slots);
    }
}

/// <summary>
/// PLANET_LIST, section 5.5: the names, each at the planet id a request carries, and since build
/// 53 the order a menu lists them in, which is the order the game visits them rather than the order
/// it numbers them. <see cref="Order"/> is always every index exactly once: a module before build 53
/// sends no order, and a reply whose bytes after the names are anything but every index once is
/// read the same way, so either lists in id order.
/// </summary>
public sealed record PlanetList(string[] Names, int[] Order)
{
    public static PlanetList Empty { get; } = new(Array.Empty<string>(), Array.Empty<int>());

    /// <summary>True when the reply carried an order (build 53 on), false when id order stands in for a missing or broken one.</summary>
    public bool OrderSent { get; init; }

    public static PlanetList Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int count = r.ReadU8();
        var names = new string[count];
        for (int i = 0; i < count; i++) names[i] = r.ReadFixedString(24);

        if (r.Remaining >= count && count > 0)
        {
            var order = new int[count];
            var seen = new bool[count];
            bool whole = true;
            for (int i = 0; i < count; i++)
            {
                int index = r.ReadU8();
                if (index >= count || seen[index])
                {
                    whole = false;
                    break;
                }

                seen[index] = true;
                order[i] = index;
            }

            if (whole) return new PlanetList(names, order) { OrderSent = true };
        }

        return new PlanetList(names, Enumerable.Range(0, count).ToArray());
    }
}

/// <summary>UNLOCK_LIST entry, 44 bytes.</summary>
public sealed record Unlock(byte Id, byte Category, byte Fields, uint[] Values, string Name)
{
    public const int Size = 44;

    public bool HasField(int field) => (Fields & (1 << field)) != 0;

    public static Unlock Parse(ReadOnlySpan<byte> entry)
    {
        var r = new SpanReader(entry);
        byte id = r.ReadU8();
        byte category = r.ReadU8();
        byte fields = r.ReadU8();
        r.Skip(1);
        var values = new uint[4];
        for (int i = 0; i < 4; i++) values[i] = r.ReadU32();
        string name = r.ReadFixedString(24);
        return new Unlock(id, category, fields, values, name);
    }
}

/// <summary>
/// What one of the four Unlock value slots means for the running game, 16 bytes (revision 1.3).
/// The console names the slot and says how to edit it, so the client no longer has to guess that
/// slot 1 is a "Gold" flag: in RaC3 it is the weapon's version and slot 2 its XP.
/// A slot with an empty name is one this game does not use, and is not drawn at all.
/// </summary>
public readonly record struct UnlockField(string Name, UnlockFieldKind Kind, byte Max)
{
    public const int Size = 16;

    /// <summary>The stand-in for a slot the reply did not describe: nothing is drawn for it.</summary>
    public static UnlockField None { get; } = new(string.Empty, UnlockFieldKind.Flag, 0);

    public bool IsNamed => !string.IsNullOrEmpty(Name);

    /// <summary>A number slot's ceiling, or null when the descriptor names no limit.</summary>
    public uint? Ceiling => Kind == UnlockFieldKind.Number && Max > 0 ? Max : null;

    public static UnlockField Parse(ReadOnlySpan<byte> entry)
    {
        var r = new SpanReader(entry);
        string name = r.ReadFixedString(12);
        var kind = (UnlockFieldKind)r.ReadU8();
        byte max = r.ReadU8();
        r.Skip(2);
        return new UnlockField(name, kind, max);
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[Size];
        var w = new SpanWriter(buffer);
        w.WriteFixedString(Name, 12);
        w.WriteU8((byte)Kind);
        w.WriteU8(Max);
        w.WriteZeros(2);
        return buffer;
    }
}

public sealed record UnlockList(string[] Categories, UnlockField[] Fields, Unlock[] Unlocks)
{
    /// <summary>Every entry carries four value slots, described or not.</summary>
    public const int SlotCount = 4;

    /// <summary>
    /// Slot 0, every game's "do I have this" flag and the one the bulk buttons drive. The other
    /// three mean whatever the descriptors say, so only this one is named here.
    /// </summary>
    public const byte PrimarySlot = 0;

    public static UnlockList Empty { get; } =
        new(Array.Empty<string>(), Array.Empty<UnlockField>(), Array.Empty<Unlock>());

    /// <summary>The descriptor for one slot, or <see cref="UnlockField.None"/> when there is none.</summary>
    public UnlockField FieldAt(int slot) =>
        slot >= 0 && slot < Fields.Length ? Fields[slot] : UnlockField.None;

    public static UnlockList Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int ncat = r.ReadU8();
        var categories = new string[ncat];
        for (int i = 0; i < ncat; i++) categories[i] = r.ReadFixedString(24);

        var fields = new UnlockField[SlotCount];
        for (int i = 0; i < SlotCount; i++) fields[i] = UnlockField.Parse(r.ReadSpan(UnlockField.Size));

        int n = r.ReadU8();
        var unlocks = new Unlock[n];
        for (int i = 0; i < n; i++) unlocks[i] = Unlock.Parse(r.ReadSpan(Unlock.Size));
        return new UnlockList(categories, fields, unlocks);
    }
}

/// <summary>
/// One group of a game's level-flag names: the PLANET_LIST id whose flags these are, or
/// <see cref="NoPlanet"/>, and the group's name. The names come from the client's own data file for
/// the game (LEVELFLAGS_NAMES, which used to send them, is retired since revision 1.29).
/// </summary>
public sealed record LevelFlagGroup(byte Planet, string Name)
{
    /// <summary>A group that is no planet's: ToD's hints, RYNO messages and items, "Other".</summary>
    public const byte NoPlanet = 0xFF;

    public bool IsPlanet => Planet != NoPlanet;
}

/// <summary>
/// One named level flag: its bit in LEVELFLAGS_GET's region (byte <see cref="Offset"/>, mask
/// <see cref="Mask"/>, the numbering LEVELFLAGS_BIT takes), the game's own number for it, its group
/// and its name.
/// </summary>
public sealed record LevelFlagName(ushort Bit, ushort Number, byte Group, string Name)
{
    public int Offset => Bit >> 3;

    public byte Mask => (byte)(1 << (Bit & 7));

    /// <summary>What a row shows: the name, or the game's number when the file has none.</summary>
    public string Label => Name.Length > 0 ? Name : $"Flag {Number}";

    /// <summary>Whether the flag is set in a region as LEVELFLAGS_GET returned it; false past its end.</summary>
    public bool IsSetIn(ReadOnlySpan<byte> region) => Offset < region.Length && (region[Offset] & Mask) != 0;
}

/// <summary>
/// The names of a game's level flag bits, grouped, for a game whose flags are named one by one
/// (Tools of Destruction). Static for the game; the values come from LEVELFLAGS_GET.
/// </summary>
public sealed record LevelFlagNames(LevelFlagGroup[] Groups, LevelFlagName[] Flags)
{
    /// <summary>A group's name, or a placeholder for an index the names do not list.</summary>
    public string GroupName(int group) =>
        group >= 0 && group < Groups.Length ? Groups[group].Name : $"Group {group}";
}

/// <summary>MOD_LIST entry, 120 bytes.</summary>
public sealed record ModEntry(
    byte Index,
    ModFlags Flags,
    uint Hash,
    string DirName,
    string Name,
    string Version,
    string Author)
{
    public const int Size = 120;

    public bool Loaded => (Flags & ModFlags.Loaded) != 0;

    public bool Auto => (Flags & ModFlags.Auto) != 0;

    public bool NeedsLua => (Flags & ModFlags.NeedsLua) != 0;

    public bool Previous => (Flags & ModFlags.Previous) != 0;

    public bool ParseError => (Flags & ModFlags.ParseError) != 0;

    /// <summary>
    /// Revision 1.16, where code cannot be patched: qwark-rpcs3 has not yet looked for the mod in
    /// game memory this session, so <see cref="Loaded"/> says nothing yet.
    /// </summary>
    public bool Checking => (Flags & ModFlags.Checking) != 0;

    /// <summary>Revision 1.30: what the mod's <c>#- legal:</c> line says, as the console parsed it.</summary>
    public ModLegality Legality => ModLegalityText.FromFlags(Flags);

    public static ModEntry Parse(ReadOnlySpan<byte> entry)
    {
        var r = new SpanReader(entry);
        byte index = r.ReadU8();
        var flags = (ModFlags)r.ReadU8();
        r.Skip(2);
        uint hash = r.ReadU32();
        string dirName = r.ReadFixedString(32);
        string name = r.ReadFixedString(32);
        string version = r.ReadFixedString(16);
        string author = r.ReadFixedString(32);
        return new ModEntry(index, flags, hash, dirName, name, version, author);
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[Size];
        var w = new SpanWriter(buffer);
        w.WriteU8(Index);
        w.WriteU8((byte)Flags);
        w.WriteZeros(2);
        w.WriteU32(Hash);
        w.WriteFixedString(DirName, 32);
        w.WriteFixedString(Name, 32);
        w.WriteFixedString(Version, 16);
        w.WriteFixedString(Author, 32);
        return buffer;
    }

    public static ModEntry[] ParseList(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int n = r.ReadU8();
        var result = new ModEntry[n];
        for (int i = 0; i < n; i++) result[i] = Parse(r.ReadSpan(Size));
        return result;
    }
}

/// <summary>DIR_LIST entry.</summary>
public sealed record DirEntry(bool IsDirectory, uint Size, string Name)
{
    public static DirEntry[] ParseList(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int n = r.ReadU16();
        var result = new DirEntry[n];
        for (int i = 0; i < n; i++)
        {
            bool isDir = r.ReadU8() != 0;
            int namelen = r.ReadU8();
            uint size = r.ReadU32();
            string name = Encoding.UTF8.GetString(r.ReadSpan(namelen));
            result[i] = new DirEntry(isDir, size, name);
        }

        return result;
    }
}

/// <summary>
/// COMBO_LIST entry: <c>u8 action, u8 flags, u8 pad[2], u32 mask</c>. The flags byte was pad
/// before revision 1.24, and so 0 from every earlier module. The mask is always the one in force:
/// the active profile's override where the row is <see cref="Overridden"/>, the shared one otherwise.
/// <para>
/// Revision 1.34 (qwark build 59): <see cref="Page"/> is the Trainer page a page combo opens, by the
/// name the module gives it after the entries (<c>u8 m, { u8 action, u8 len, char name[len] }[m]</c>);
/// null for every other combo, and for every combo of a module before it, which sends no names.
/// </para>
/// </summary>
public readonly record struct ComboEntry(ComboAction Action, uint Mask, ComboEntryFlags Flags = ComboEntryFlags.None, string? Page = null)
{
    /// <summary>The mask is the active profile's override of this combo (revision 1.24).</summary>
    public bool Overridden => (Flags & ComboEntryFlags.Overridden) != 0;

    /// <summary>The combo opens a page of the in-game Trainer (revision 1.34).</summary>
    public bool IsTrainerPage => Page is not null;

    public static ComboEntry[] ParseList(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int n = r.ReadU8();
        var result = new ComboEntry[n];
        for (int i = 0; i < n; i++)
        {
            var action = (ComboAction)r.ReadU8();
            var flags = (ComboEntryFlags)r.ReadU8();
            r.Skip(2);
            uint mask = r.ReadU32();
            result[i] = new ComboEntry(action, mask, flags);
        }

        // Revision 1.34: the page combos' names, when the module sends them. A name for an action
        // the list has not, or a trailer cut short, names nothing more.
        if (r.Remaining < 1) return result;
        int m = r.ReadU8();
        for (int k = 0; k < m && r.Remaining >= 2; k++)
        {
            var action = (ComboAction)r.ReadU8();
            int len = r.ReadU8();
            if (len > r.Remaining) break;
            string name = Encoding.ASCII.GetString(r.ReadBytes(len));
            int at = Array.FindIndex(result, e => e.Action == action);
            if (at >= 0 && name.Length > 0) result[at] = result[at] with { Page = name };
        }

        return result;
    }
}

public readonly record struct PreviousFreeze(byte Size, uint Address, ulong Value);

public readonly record struct PreviousPatch(uint FirstAddress, ushort WordCount);

/// <summary>PREVIOUS_LIST: what the last same-game session left behind.</summary>
public sealed record PreviousSession(
    ulong Toggles,
    uint Mods,
    PreviousFreeze[] Freezes,
    PreviousPatch[] Patches)
{
    public static PreviousSession Empty { get; } =
        new(0, 0, Array.Empty<PreviousFreeze>(), Array.Empty<PreviousPatch>());

    public bool IsEmpty => Toggles == 0 && Mods == 0 && Freezes.Length == 0 && Patches.Length == 0;

    public static PreviousSession Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        ulong toggles = r.ReadU64();
        uint mods = r.ReadU32();

        int nfreeze = r.ReadU8();
        var freezes = new PreviousFreeze[nfreeze];
        for (int i = 0; i < nfreeze; i++)
        {
            byte size = r.ReadU8();
            r.Skip(3);
            uint addr = r.ReadU32();
            ulong value = r.ReadU64();
            freezes[i] = new PreviousFreeze(size, addr, value);
        }

        int npatch = r.ReadU8();
        var patches = new PreviousPatch[npatch];
        for (int i = 0; i < npatch; i++)
        {
            uint addr = r.ReadU32();
            ushort words = r.ReadU16();
            r.Skip(2);
            patches[i] = new PreviousPatch(addr, words);
        }

        return new PreviousSession(toggles, mods, freezes, patches);
    }
}

/// <summary>
/// The VSH_MEMORY reply, section 5.1.1 of PROTOCOL.md (revision 1.22, build 54): how much memory the
/// VSH had free at qwark's latest reading, and the lowest it has read since the module started.
/// <code>
/// u32 free, u32 total, u32 lowest, u32 start, u32 age_s, u32 lowest_age_s,
/// u8 lowest_at, u8 lowest_game, u8 pad[2]
/// </code>
/// Every figure is in bytes and every age in seconds before the reply. qwark reads the figure about
/// every ten seconds, and at the moments <see cref="VshMemoryReading"/> names, so <see cref="AgeSeconds"/>
/// is normally ten or less. <see cref="LowestGame"/> is the session's <c>game</c> byte at the lowest
/// reading, <see cref="GameId.None"/> at the XMB and for a title qwark has no module for, and
/// <see cref="Start"/> is 0 when the reading at module start failed. Nothing here is the client's
/// to act on: it is shown, because a console that runs out of VSH memory is a console whose menus
/// and plugins start failing, and that is the first thing to ask about when one does.
/// </summary>
public sealed record VshMemoryInfo(
    uint Free,
    uint Total,
    uint Lowest,
    uint Start,
    uint AgeSeconds,
    uint LowestAgeSeconds,
    VshMemoryReading LowestAt,
    GameId LowestGame)
{
    /// <summary>Twenty-eight bytes. A longer reply is a later revision's, and its first 28 are these.</summary>
    public const int WireSize = 28;

    /// <summary>The figures in KB, rounded down, which is how they are shown.</summary>
    public uint FreeKb => Free / 1024;

    public uint TotalKb => Total / 1024;

    public uint LowestKb => Lowest / 1024;

    public uint StartKb => Start / 1024;

    /// <summary>The module has a lowest reading to report; <c>lowest_at</c> 0 says it has none.</summary>
    public bool HasLowest => LowestAt != VshMemoryReading.None;

    /// <summary>The reading at module start went through; 0 says it failed or was never taken.</summary>
    public bool HasStart => Start != 0;

    /// <summary>
    /// A reply shorter than 28 bytes stops inside a field and throws, as every fixed-size reply
    /// here does. Bytes past the 28th are left for a later revision.
    /// </summary>
    public static VshMemoryInfo Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < WireSize)
        {
            throw new ProtocolException($"VSH_MEMORY needs {WireSize} bytes, got {payload.Length}");
        }

        var r = new SpanReader(payload[..WireSize]);
        uint free = r.ReadU32();
        uint total = r.ReadU32();
        uint lowest = r.ReadU32();
        uint start = r.ReadU32();
        uint age = r.ReadU32();
        uint lowestAge = r.ReadU32();
        var lowestAt = (VshMemoryReading)r.ReadU8();
        var lowestGame = (GameId)r.ReadU8();

        return new VshMemoryInfo(free, total, lowest, start, age, lowestAge, lowestAt, lowestGame);
    }

    /// <summary>The other direction, for the fake console the tests drive.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[WireSize];
        var w = new SpanWriter(bytes);
        w.WriteU32(Free);
        w.WriteU32(Total);
        w.WriteU32(Lowest);
        w.WriteU32(Start);
        w.WriteU32(AgeSeconds);
        w.WriteU32(LowestAgeSeconds);
        w.WriteU8((byte)LowestAt);
        w.WriteU8((byte)LowestGame);
        w.WriteZeros(2);
        return bytes;
    }
}

/// <summary>
/// The GAME_MODULE reply, section 5.1.2 of PROTOCOL.md (revision 1.26, build 57): the running
/// game's module and the memory gate in front of it, for a module whose games are modules (a test build, and a release from build 57).
/// <code>
/// u8 state, u8 game, u8 pages, u8 flags,
/// u32 lowest_kb, u32 now_kb, u32 need_kb, u32 floor_kb, u32 window_ms, u32 waited_ms,
/// u32 error, u32 load_us, u32 module_id
/// </code>
/// All big-endian, 40 bytes. The gate loads the module when <c>lowest_kb - need_kb &gt;= floor_kb</c>.
/// <see cref="Game"/> is the session's game by its title, which SessionInfo's <c>game</c> byte
/// does not say until the module is in.
/// </summary>
public sealed record GameModuleInfo(
    GameModuleState State,
    GameId Game,
    byte Pages,
    GameModuleFlags Flags,
    uint LowestKb,
    uint NowKb,
    uint NeedKb,
    uint FloorKb,
    uint WindowMs,
    uint WaitedMs,
    uint Error,
    uint LoadMicroseconds,
    uint ModuleId)
{
    /// <summary>Forty bytes. A later revision only adds at the end, so a longer reply's first 40 are these.</summary>
    public const int WireSize = 40;

    /// <summary>OTHER's <see cref="Error"/>: the module names another build number.</summary>
    public const uint OtherBuildNumber = 2;

    /// <summary>OTHER's <see cref="Error"/>: the module names another build ID.</summary>
    public const uint OtherBuildId = 3;

    /// <summary>OTHER's <see cref="Error"/>: the module was made for another core table.</summary>
    public const uint OtherCoreTable = 4;

    /// <summary>What a load needs free at the lowest: the module's own need and the floor on top of it, KB.</summary>
    public uint RequiredKb => NeedKb + FloorKb;

    /// <summary>How much more the console needs free before the gate passes, KB; 0 when it has enough.</summary>
    public uint ShortKb => RequiredKb > LowestKb ? RequiredKb - LowestKb : 0;

    /// <summary>The file is there and waits for memory (flags2 bit6).</summary>
    public bool IsWaiting => State == GameModuleState.Waiting;

    /// <summary>There is no module to be had until a client writes the file (flags2 bit5).</summary>
    public bool IsBad => State is GameModuleState.Missing or GameModuleState.Failed or GameModuleState.Other;

    /// <summary>
    /// A reply shorter than 40 bytes stops inside a field and throws, as every fixed-size reply
    /// here does. Bytes past the 40th are left for a later revision.
    /// </summary>
    public static GameModuleInfo Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < WireSize)
        {
            throw new ProtocolException($"GAME_MODULE needs {WireSize} bytes, got {payload.Length}");
        }

        var r = new SpanReader(payload[..WireSize]);
        var state = (GameModuleState)r.ReadU8();
        var game = (GameId)r.ReadU8();
        byte pages = r.ReadU8();
        var flags = (GameModuleFlags)r.ReadU8();
        uint lowest = r.ReadU32();
        uint now = r.ReadU32();
        uint need = r.ReadU32();
        uint floor = r.ReadU32();
        uint window = r.ReadU32();
        uint waited = r.ReadU32();
        uint error = r.ReadU32();
        uint load = r.ReadU32();
        uint id = r.ReadU32();

        return new GameModuleInfo(state, game, pages, flags, lowest, now, need, floor, window, waited, error, load, id);
    }

    /// <summary>The other direction, for the fake console the tests drive.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[WireSize];
        var w = new SpanWriter(bytes);
        w.WriteU8((byte)State);
        w.WriteU8((byte)Game);
        w.WriteU8(Pages);
        w.WriteU8((byte)Flags);
        w.WriteU32(LowestKb);
        w.WriteU32(NowKb);
        w.WriteU32(NeedKb);
        w.WriteU32(FloorKb);
        w.WriteU32(WindowMs);
        w.WriteU32(WaitedMs);
        w.WriteU32(Error);
        w.WriteU32(LoadMicroseconds);
        w.WriteU32(ModuleId);
        return bytes;
    }
}

/// <summary>
/// PROFILE_INFO's reply (revision 1.24, build 56): who is signed in on the console and whose
/// per-user settings are in use. 64 bytes, big-endian: flags, kind, seq, pad, the XMB user number,
/// the profile folder (24 bytes) and a name (32 bytes, UTF-8), both NUL-padded. The flags use the
/// same bit values as SessionInfo byte 29 (0x02, 0x04, 0x08) plus <see cref="ProfileFlags.HasProfile"/>.
/// The name is reserved for named profiles, a later revision: the module leaves it empty for a
/// console user, whose name it does not read, so the panels call that user "user N".
/// </summary>
public sealed record ProfileInfo(
    ProfileFlags Flags,
    ProfileKind Kind,
    byte Seq,
    uint UserId,
    string Folder,
    string Name)
{
    /// <summary>Sixty-four bytes. A longer reply is a later revision's, and its first 64 are these.</summary>
    public const int WireSize = 64;

    public const int FolderWidth = 24;

    public const int NameWidth = 32;

    /// <summary>What a module without per-user settings answers, and what the client holds before asking.</summary>
    public static ProfileInfo None { get; } = new(ProfileFlags.None, ProfileKind.Shared, 0, 0, string.Empty, string.Empty);

    public bool Supported => (Flags & ProfileFlags.Supported) != 0;

    public bool On => (Flags & ProfileFlags.On) != 0;

    public bool Active => (Flags & ProfileFlags.Active) != 0;

    /// <summary>bit5: the signed-in user's profile has been set up before, whether or not the switch is on.</summary>
    public bool HasProfile => (Flags & ProfileFlags.HasProfile) != 0;

    /// <summary>Somebody is signed in on the console.</summary>
    public bool SignedIn => UserId != 0;

    /// <summary>A reply shorter than 64 bytes throws; bytes past the 64th are left for a later revision.</summary>
    public static ProfileInfo Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < WireSize)
        {
            throw new ProtocolException($"PROFILE_INFO needs {WireSize} bytes, got {payload.Length}");
        }

        var r = new SpanReader(payload[..WireSize]);
        var flags = (ProfileFlags)r.ReadU8();
        var kind = (ProfileKind)r.ReadU8();
        byte seq = r.ReadU8();
        r.Skip(1);
        uint userId = r.ReadU32();
        string folder = r.ReadFixedString(FolderWidth);
        string name = r.ReadFixedString(NameWidth);
        return new ProfileInfo(flags, kind, seq, userId, folder, name);
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[WireSize];
        var w = new SpanWriter(bytes);
        w.WriteU8((byte)Flags);
        w.WriteU8((byte)Kind);
        w.WriteU8(Seq);
        w.WriteZeros(1);
        w.WriteU32(UserId);
        w.WriteFixedString(Folder, FolderWidth);
        w.WriteFixedString(Name, NameWidth);
        return bytes;
    }
}

/// <summary>
/// MOBY_TABLE reply: where the client should point MEM_READ. Revision 1.34: the reply's last
/// halfword, a pad until then and 0 in the four original games, is <see cref="Flags"/>.
/// <see cref="MobyTableFlags.LastIndex"/>: the end word is the index of the last row the table can
/// have live (an s32, negative for none), not a pointer past its end.
/// <see cref="MobyTableFlags.LiveTest"/>: two more halfwords follow, a row's offset and the value a
/// free row holds there (Tools of Destruction's pool keeps its free slots among the live ones).
/// </summary>
public readonly record struct MobyTableInfo(uint TablePointerAddress, uint TableEndPointerAddress, ushort Stride,
    MobyTableFlags Flags = MobyTableFlags.None, ushort LiveOffset = 0, ushort DeadValue = 0)
{
    public bool EndIsLastIndex => (Flags & MobyTableFlags.LastIndex) != 0;

    public bool HasLiveTest => (Flags & MobyTableFlags.LiveTest) != 0;

    public static MobyTableInfo Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        uint tablePtr = r.ReadU32();
        uint endPtr = r.ReadU32();
        ushort stride = r.ReadU16();
        var flags = payload.Length >= 12 ? (MobyTableFlags)r.ReadU16() : MobyTableFlags.None;
        ushort liveOffset = 0, deadValue = 0;
        if ((flags & MobyTableFlags.LiveTest) != 0)
        {
            if (payload.Length < 16) throw new ProtocolException("MOBY_TABLE names a live test and does not carry it");
            liveOffset = r.ReadU16();
            deadValue = r.ReadU16();
        }

        return new MobyTableInfo(tablePtr, endPtr, stride, flags, liveOffset, deadValue);
    }

    /// <summary>Whether a row (of this table) is a free slot by the reply's live test; never one without a test.</summary>
    public bool IsDead(ReadOnlySpan<byte> row) =>
        HasLiveTest && LiveOffset + 2 <= row.Length
        && System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(row[LiveOffset..]) == DeadValue;
}

/// <summary>MOBY_TABLE's flags, revision 1.34.</summary>
[Flags]
public enum MobyTableFlags : ushort
{
    None = 0,
    LastIndex = 0x0001,
    LiveTest = 0x0002,
}

/// <summary>One word of a client patch.</summary>
public readonly record struct PatchWord(uint Address, uint Word);

/// <summary>
/// SAVEFILE_INFO, sections 5.12 and 5.13 of PROTOCOL.md. Eight bytes of helper state, and since
/// revision 1.10 twelve more describing the copy the console runs between one of its own savefiles
/// and the aside buffer.
/// </summary>
public readonly record struct SaveFileInfo(
    bool Supported,
    bool Installed,
    bool Running,
    byte Pending,
    uint Size,
    uint Done = 0,
    uint Total = 0,
    SaveFileError Error = SaveFileError.None,
    SaveFileReason Reason = SaveFileReason.None)
{
    /// <summary>Twenty bytes since revision 1.10; the first eight are unchanged.</summary>
    public const int WireSize = 20;

    /// <summary>What a module built against revision 1.9 answers with.</summary>
    public const int WireSize19 = 8;

    /// <summary>bit0: the set-aside the client asked for has not been answered yet.</summary>
    public const byte PendingSetAside = 0x01;

    /// <summary>bit1: the load the client asked for has not been answered yet.</summary>
    public const byte PendingLoad = 0x02;

    /// <summary>bit2 (revision 1.10): the console is copying a savefile in or out right now.</summary>
    public const byte PendingTransfer = 0x04;

    public bool SetAsidePending => (Pending & PendingSetAside) != 0;

    public bool LoadPending => (Pending & PendingLoad) != 0;

    public bool TransferPending => (Pending & PendingTransfer) != 0;

    /// <summary>0 to 1 through the running transfer, and 0 when there is nothing to show.</summary>
    public float Progress => Total == 0 ? 0f : Math.Clamp((float)Done / Total, 0f, 1f);

    /// <summary>What a client shows before it has asked, and what an unsupported game means.</summary>
    public static readonly SaveFileInfo None = new(false, false, false, 0, 0);

    /// <summary>
    /// A short payload is a console built against revision 1.9: it knows nothing about transfers,
    /// so the three fields it never sent read as zero and every field it did send is still right.
    /// </summary>
    public static SaveFileInfo Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        bool supported = r.ReadU8() != 0;
        bool installed = r.ReadU8() != 0;
        bool running = r.ReadU8() != 0;
        byte pending = r.ReadU8();
        uint size = r.ReadU32();

        if (payload.Length < WireSize) return new SaveFileInfo(supported, installed, running, pending, size);

        uint done = r.ReadU32();
        uint total = r.ReadU32();
        var error = (SaveFileError)r.ReadU8();
        // Revision 1.29: the first pad byte says which check `error` came from; 0 from any older module.
        var reason = (SaveFileReason)r.ReadU8();
        return new SaveFileInfo(supported, installed, running, pending, size, done, total, error, reason);
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[WireSize];
        var w = new SpanWriter(bytes);
        w.WriteU8((byte)(Supported ? 1 : 0));
        w.WriteU8((byte)(Installed ? 1 : 0));
        w.WriteU8((byte)(Running ? 1 : 0));
        w.WriteU8(Pending);
        w.WriteU32(Size);
        w.WriteU32(Done);
        w.WriteU32(Total);
        w.WriteU8((byte)Error);
        w.WriteU8((byte)Reason);
        w.WriteZeros(2);
        return bytes;
    }
}

/// <summary>One single-byte write of a patch.</summary>
public readonly record struct PatchByte(uint Address, byte Value);

/// <summary>
/// A patch as qwark hands it out for an RPCS3 patch file: the reply of SAVEFILE_PATCH (revision
/// 1.15), of MOD_PATCH (revision 1.16) and of SWITCH_PATCH (revision 1.17), which share one layout.
/// <para>
/// For the savefile helper the words are the caves in address order and then the hook words; the
/// bytes are single bytes the patch sets at load, which today are the helper's request bytes
/// cleared to 0 (a console install clears them before it hooks). For a mod the words are its caves
/// as consecutive words and then its own patch words, and the bytes are the tails of caves whose
/// length is not a multiple of four. For the code switches the words are the trampolines and then
/// the branch words at each patched site, and the bytes zero the game's flag bytes at load.
/// </para>
/// <para>
/// <see cref="Stamp"/> is qwark's CRC-32 over every reply byte after the stamp field, and changes
/// exactly when the patch does. The client never looks inside any of it beyond the addresses: it
/// copies it into an RPCS3 patch file, and qwark says whether it reached the game.
/// </para>
/// <para>
/// Since qwark build 52 (revision 1.19) MOD_PATCH answers in pages, each one a
/// <see cref="PatchPage"/> in this layout; a whole mod is the pages put back together, and its
/// stamp is still the CRC-32 of what one reply would hold after the stamp field.
/// </para>
/// </summary>
public sealed record PatchReply(uint Stamp, PatchWord[] Words, PatchByte[] Bytes)
{
    /// <summary><c>u16 n, u16 pad, u32 stamp</c>.</summary>
    public const int HeaderSize = 8;

    /// <summary><c>u32 addr, u32 value</c>.</summary>
    public const int WordSize = 8;

    /// <summary><c>u16 nb, u16 pad</c>, after the words.</summary>
    public const int ByteHeaderSize = 4;

    /// <summary><c>u32 addr, u8 value, u8 pad[3]</c>.</summary>
    public const int ByteSize = 8;

    /// <summary>A patch with no single bytes in it.</summary>
    public PatchReply(uint stamp, PatchWord[] words) : this(stamp, words, Array.Empty<PatchByte>()) { }

    /// <summary>
    /// A reply that stops short of either list is a truncated reply, and a patch built from part of
    /// it would branch the game into half a cave: it throws rather than hand that over.
    /// <paramref name="op"/> is the op's name, for the message. The <c>u16</c> after <c>n</c> is
    /// padding here and is not looked at; MOD_PATCH's page count is there, which
    /// <see cref="PatchPage.Parse"/> reads.
    /// </summary>
    public static PatchReply Parse(ReadOnlySpan<byte> payload, string op = "SAVEFILE_PATCH") => Parse(payload, op, out _);

    /// <summary>
    /// <see cref="Parse(ReadOnlySpan{byte}, string)"/>, handing out the <c>u16</c> after <c>n</c>:
    /// the pad of SAVEFILE_PATCH and SWITCH_PATCH, MOD_PATCH's <c>pages</c>.
    /// </summary>
    internal static PatchReply Parse(ReadOnlySpan<byte> payload, string op, out ushort afterCount)
    {
        if (payload.Length < HeaderSize)
        {
            throw new ProtocolException($"{op} needs {HeaderSize} bytes of header, got {payload.Length}");
        }

        var r = new SpanReader(payload);
        int count = r.ReadU16();
        afterCount = r.ReadU16();
        uint stamp = r.ReadU32();

        if (r.Remaining < count * WordSize)
        {
            throw new ProtocolException(
                $"{op} names {count} words but carries {r.Remaining} bytes, {count * WordSize} were needed");
        }

        var words = new PatchWord[count];
        for (int i = 0; i < count; i++) words[i] = new PatchWord(r.ReadU32(), r.ReadU32());

        if (r.Remaining < ByteHeaderSize)
        {
            throw new ProtocolException($"{op} stops after its {count} words, before the byte list");
        }

        int byteCount = r.ReadU16();
        r.Skip(2);

        if (r.Remaining < byteCount * ByteSize)
        {
            throw new ProtocolException(
                $"{op} names {byteCount} bytes but carries {r.Remaining} bytes of them, {byteCount * ByteSize} were needed");
        }

        var bytes = new PatchByte[byteCount];
        for (int i = 0; i < byteCount; i++)
        {
            uint address = r.ReadU32();
            byte value = r.ReadU8();
            r.Skip(3);
            bytes[i] = new PatchByte(address, value);
        }

        return new PatchReply(stamp, words, bytes);
    }

    /// <summary>
    /// The CRC-32 qwark stamps a reply with: every byte after the stamp field, the word pairs, the
    /// byte list's header and its entries. What the fake console computes, and what a test checks.
    /// </summary>
    public static uint StampFor(PatchWord[] words, PatchByte[] bytes) =>
        Crc32.Compute(new PatchReply(0, words, bytes).ToBytes().AsSpan(HeaderSize));

    /// <summary>The other direction, for the fake console the tests drive.</summary>
    public byte[] ToBytes() => ToBytes(0);

    /// <summary><see cref="ToBytes()"/> with <paramref name="afterCount"/> after <c>n</c>: MOD_PATCH's <c>pages</c>.</summary>
    internal byte[] ToBytes(ushort afterCount)
    {
        var bytes = new byte[HeaderSize + Words.Length * WordSize + ByteHeaderSize + Bytes.Length * ByteSize];
        var w = new SpanWriter(bytes);
        w.WriteU16((ushort)Words.Length);
        w.WriteU16(afterCount);
        w.WriteU32(Stamp);
        foreach (var word in Words)
        {
            w.WriteU32(word.Address);
            w.WriteU32(word.Word);
        }

        w.WriteU16((ushort)Bytes.Length);
        w.WriteZeros(2);
        foreach (var single in Bytes)
        {
            w.WriteU32(single.Address);
            w.WriteU8(single.Value);
            w.WriteZeros(3);
        }

        return bytes;
    }

    /// <summary>
    /// The same words and the same bytes, in the same order. Two replies that agree on those are
    /// the same patch whatever their stamps say, and they are what an RPCS3 patch file holds.
    /// </summary>
    public bool SameWords(IReadOnlyList<PatchWord> words, IReadOnlyList<PatchByte> bytes) =>
        Words.SequenceEqual(words) && Bytes.SequenceEqual(bytes);
}

/// <summary>
/// One page of a MOD_PATCH reply (revision 1.19, paged since qwark build 52): the layout of
/// <see cref="PatchReply"/> with the pad after <c>n</c> now <c>u16 pages</c>, because one frame
/// holds at most <see cref="MaxRows"/> rows and a large mod takes more. The word rows are split
/// across the pages in order, as many per page as fit, and every byte row is on the last page.
/// <see cref="Pages"/> and the stamp in <see cref="Rows"/> are the same on every page, and the stamp
/// is the CRC-32 of what one unbounded reply would hold after it: all the word rows, then
/// <c>u16 nb, u16 pad</c> and all the byte rows. A mod that fits in one page is exactly the reply of
/// before, with 1 where the pad was.
/// </summary>
public sealed record PatchPage(ushort Pages, PatchReply Rows)
{
    /// <summary>
    /// The most rows, word and byte rows together, one page carries: what fits in a frame after
    /// the header and the byte list's header. 2046.
    /// </summary>
    public const int MaxRows = (Frame.MaxPayload - PatchReply.HeaderSize - PatchReply.ByteHeaderSize) / PatchReply.WordSize;

    /// <summary>
    /// One page off the wire. Throws <see cref="ProtocolException"/> as
    /// <see cref="PatchReply.Parse(ReadOnlySpan{byte}, string)"/> does. A page count of 0 is read as
    /// 1: a qwark-rpcs3 from before build 52 answers the whole mod in one reply with 0 there.
    /// </summary>
    public static PatchPage Parse(ReadOnlySpan<byte> payload, string op = "MOD_PATCH")
    {
        var rows = PatchReply.Parse(payload, op, out ushort pages);
        return new PatchPage(Math.Max((ushort)1, pages), rows);
    }

    /// <summary>The other direction, for the fake console the tests drive.</summary>
    public byte[] ToBytes() => Rows.ToBytes(Pages);

    /// <summary>
    /// A whole reply cut into pages the way qwark cuts it, for the fake console: the word rows in
    /// order, as many per page as fit in <paramref name="rowsPerPage"/>, and every byte row on the
    /// last page, which carries fewer word rows when it must. Every page carries the whole reply's
    /// stamp and the page count. Null when the byte rows alone do not fit on one page or the mod
    /// would take more than 65535 pages, which qwark answers FULL.
    /// </summary>
    public static PatchPage[]? Split(PatchReply whole, int rowsPerPage = MaxRows)
    {
        if (rowsPerPage is < 1 or > MaxRows)
        {
            throw new ArgumentOutOfRangeException(nameof(rowsPerPage), $"a page carries 1 to {MaxRows} rows");
        }

        int words = whole.Words.Length;
        int bytes = whole.Bytes.Length;
        if (bytes > rowsPerPage) return null;

        int count = Math.Max(1, (words + bytes + rowsPerPage - 1) / rowsPerPage);
        if (count > ushort.MaxValue) return null;

        var pages = new PatchPage[count];
        for (int i = 0; i < count; i++)
        {
            bool last = i == count - 1;
            int from = Math.Min(words, i * rowsPerPage);
            int to = last ? words : Math.Min(words, from + rowsPerPage);
            pages[i] = new PatchPage((ushort)count,
                new PatchReply(whole.Stamp, whole.Words[from..to], last ? whole.Bytes : Array.Empty<PatchByte>()));
        }

        return pages;
    }

    /// <summary>
    /// The one reply <paramref name="pages"/> make, pages 0 to pages-1 of one mod in order: every
    /// page's word rows one after another, the byte rows, and the stamp they share. The caller has
    /// checked that every page names the same page count and stamp. Throws
    /// <see cref="ProtocolException"/> when the stamp is not the CRC-32 of what the pages carry,
    /// since a patch built from rows that are not the ones qwark stamped would put the wrong words
    /// into the game.
    /// </summary>
    public static PatchReply Join(IReadOnlyList<PatchPage> pages, string op = "MOD_PATCH")
    {
        if (pages.Count == 0) throw new ArgumentException("a reply has at least one page", nameof(pages));

        uint stamp = pages[0].Rows.Stamp;
        var words = pages.SelectMany(page => page.Rows.Words).ToArray();
        var bytes = pages.SelectMany(page => page.Rows.Bytes).ToArray();
        uint carried = PatchReply.StampFor(words, bytes);
        if (carried != stamp)
        {
            throw new ProtocolException(
                $"{op} is stamped 0x{stamp:X8}, but its {words.Length} words and {bytes.Length} bytes over {pages.Count} "
                + $"{(pages.Count == 1 ? "page" : "pages")} are 0x{carried:X8}");
        }

        return new PatchReply(stamp, words, bytes);
    }
}

/// <summary>
/// MOD_PATCH's pages did not agree on their page count or their stamp, twice running: the mod
/// qwark-rpcs3 hands out changed while the client was reading it (an upload or a rescan between two
/// pages), and did so again when it started over. Nothing of either read is used.
/// </summary>
public sealed class ModPatchChangedException : Exception
{
    public ModPatchChangedException(string message) : base(message) { }
}

/// <summary>
/// One row of SAVEFILE_LIST, section 5.13: a save on the console, its size and the CRC32 the
/// console keeps beside it. <see cref="Name"/> is the file name, <c>.sav</c> and all.
/// </summary>
public readonly record struct ConsoleSaveFile(string Name, uint Size, uint Crc)
{
    public const int WireSize = 40;

    public const int NameLength = 32;

    public static ConsoleSaveFile[] ParseList(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1) return Array.Empty<ConsoleSaveFile>();

        int count = payload[0];
        var rows = new List<ConsoleSaveFile>(count);
        var r = new SpanReader(payload[1..]);

        for (int i = 0; i < count && payload.Length >= 1 + (i + 1) * WireSize; i++)
        {
            string name = r.ReadFixedString(NameLength);
            uint size = r.ReadU32();
            uint crc = r.ReadU32();
            rows.Add(new ConsoleSaveFile(name, size, crc));
        }

        return rows.ToArray();
    }

    /// <summary>The other direction, for the fake console the tests drive.</summary>
    public static byte[] EncodeList(IReadOnlyList<ConsoleSaveFile> files)
    {
        var bytes = new byte[1 + files.Count * WireSize];
        var w = new SpanWriter(bytes);
        w.WriteU8((byte)files.Count);
        foreach (var file in files)
        {
            w.WriteFixedString(file.Name, NameLength);
            w.WriteU32(file.Size);
            w.WriteU32(file.Crc);
        }

        return bytes;
    }
}

/// <summary>
/// One category type of MANIP_LIST, section 5.14 (revision 1.21): its id, its flags, its name and
/// the leaderboard categories it applies to, one per entry. What it writes is qwark's alone.
/// </summary>
public sealed record ManipGroup(byte Id, ManipGroupFlags Flags, string Name, string[] Categories)
{
    /// <summary>A challenge-mode group. False for a new-game, any%-style one.</summary>
    public bool IsNgPlus => (Flags & ManipGroupFlags.NgPlus) != 0;

    /// <summary>A category extension, which the dropdown draws with less emphasis.</summary>
    public bool IsExtension => (Flags & ManipGroupFlags.Extension) != 0;

    /// <summary>The group has writes qwark makes again on every file load while auto-reset is on.</summary>
    public bool HasPerRun => (Flags & ManipGroupFlags.PerRun) != 0;

    /// <summary>The group skips the challenge-mode check.</summary>
    public bool SkipsChallengeCheck => (Flags & ManipGroupFlags.NoChallengeCheck) != 0;
}

/// <summary>
/// One heading of the manips area, from MANIP_LIST (revision 1.21): its name and the DESCRIBE
/// features drawn under it, whatever their kind, in this order. Deadlocked's "Fixes" and UYA's
/// "Trophies" are the two there are.
/// </summary>
public sealed record ManipHeader(string Name, ushort[] Features)
{
    /// <summary>The ids that can name a DESCRIBE feature, whose ids are a byte, in the header's order.</summary>
    public IReadOnlyList<byte> FeatureIds =>
        Features.Where(id => id <= byte.MaxValue).Select(id => (byte)id).Distinct().ToArray();
}

/// <summary>
/// The MANIP_LIST reply, section 5.14 (revision 1.21, build 53):
/// <code>
/// u8 selected, u8 auto_reset, u8 remember, u8 ngroups,
/// u16 event_seq, u8 event_kind, u8 event_group,
/// group[ngroups]: u8 id, u8 flags, u8 name_len, char name[name_len], u8 cats_len, char cats[cats_len]
/// u8 nheaders
/// header[nheaders]: u8 name_len, char name[name_len], u8 nfeatures, u16 feature_id[nfeatures]
/// </code>
/// <c>cats</c> is the category names joined with a line feed. The headers are the headings the
/// manips area draws, each with the features listed under it (Deadlocked's "Fixes", UYA's
/// "Trophies", none elsewhere). The selection, both options and the last event are the console's:
/// the client draws them from here and keeps none of them.
/// </summary>
public sealed record ManipList(
    byte Selected,
    bool AutoReset,
    bool Remember,
    ushort EventSeq,
    ManipEventKind EventKind,
    byte EventGroup,
    ManipGroup[] Groups,
    ManipHeader[] Headers)
{
    /// <summary>The eight fixed bytes in front of the groups.</summary>
    public const int HeaderSize = 8;

    /// <summary>Group 0, which writes nothing and is what the console starts at.</summary>
    public const byte None = 0;

    /// <summary>What the dropdown calls group 0.</summary>
    public const string NoneName = "None";

    /// <summary>The selected group, or null for None (or an id the list does not carry).</summary>
    public ManipGroup? SelectedGroup => Group(Selected);

    public ManipGroup? Group(byte id) => id == None ? null : Array.Find(Groups, g => g.Id == id);

    /// <summary>A group's name for a sentence: "None" for group 0, a stand-in for one the list lacks.</summary>
    public string GroupName(byte id) => id == None ? NoneName : Group(id)?.Name ?? $"Group {id}";

    /// <summary>
    /// Every feature id some header lists, which the Game page draws in the manips area and not in
    /// its own group. A feature two headers list is drawn under the first of them.
    /// </summary>
    public IReadOnlyList<byte> HeaderFeatureIds => Headers.SelectMany(h => h.FeatureIds).Distinct().ToArray();

    /// <summary>
    /// A reply that stops anywhere short of its own counts is a truncated reply and throws, rather
    /// than hand the panel half a group list or a header that is missing a feature. Bytes after the
    /// last header are left for a later revision.
    /// </summary>
    public static ManipList Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderSize)
        {
            throw new ProtocolException($"MANIP_LIST needs {HeaderSize} bytes of header, got {payload.Length}");
        }

        var r = new SpanReader(payload);
        byte selected = r.ReadU8();
        bool autoReset = r.ReadU8() != 0;
        bool remember = r.ReadU8() != 0;
        int count = r.ReadU8();
        ushort seq = r.ReadU16();
        var kind = (ManipEventKind)r.ReadU8();
        byte eventGroup = r.ReadU8();

        var groups = new ManipGroup[count];
        for (int i = 0; i < count; i++)
        {
            if (r.Remaining < 2)
            {
                throw new ProtocolException($"MANIP_LIST stops inside group {i} of {count}, before its name");
            }

            byte id = r.ReadU8();
            var flags = (ManipGroupFlags)r.ReadU8();
            string name = ReadText(ref r, $"group {i}'s name");
            string cats = ReadText(ref r, $"group {i}'s categories");
            groups[i] = new ManipGroup(id, flags, name, SplitCategories(cats));
        }

        if (r.Remaining < 1)
        {
            throw new ProtocolException($"MANIP_LIST stops after its {count} groups, before the header count");
        }

        int headerCount = r.ReadU8();
        var headers = new ManipHeader[headerCount];
        for (int i = 0; i < headerCount; i++)
        {
            string name = ReadText(ref r, $"header {i}'s name");

            if (r.Remaining < 1)
            {
                throw new ProtocolException($"MANIP_LIST stops inside header {i} of {headerCount}, before its feature count");
            }

            int featureCount = r.ReadU8();
            if (r.Remaining < featureCount * 2)
            {
                throw new ProtocolException(
                    $"MANIP_LIST header {i} names {featureCount} features but carries {r.Remaining} bytes, {featureCount * 2} were needed");
            }

            var features = new ushort[featureCount];
            for (int f = 0; f < featureCount; f++) features[f] = r.ReadU16();
            headers[i] = new ManipHeader(name, features);
        }

        return new ManipList(selected, autoReset, remember, seq, kind, eventGroup, groups, headers);
    }

    /// <summary>The other direction, for the fake console the tests drive.</summary>
    public byte[] ToBytes()
    {
        if (Groups.Length > byte.MaxValue) throw new ArgumentException("MANIP_LIST carries at most 255 groups");
        if (Headers.Length > byte.MaxValue) throw new ArgumentException("MANIP_LIST carries at most 255 headers");
        if (Headers.Any(h => h.Features.Length > byte.MaxValue))
        {
            throw new ArgumentException("a header lists at most 255 features");
        }

        var groups = Groups
            .Select(g => (Group: g, Name: Field(g.Name, "name"), Cats: Field(string.Join("\n", g.Categories), "categories")))
            .ToArray();
        var headers = Headers.Select(h => (Header: h, Name: Field(h.Name, "header name"))).ToArray();

        int size = HeaderSize
                   + groups.Sum(g => 2 + 1 + g.Name.Length + 1 + g.Cats.Length)
                   + 1 + headers.Sum(h => 1 + h.Name.Length + 1 + h.Header.Features.Length * 2);

        var bytes = new byte[size];
        var w = new SpanWriter(bytes);
        w.WriteU8(Selected);
        w.WriteU8((byte)(AutoReset ? 1 : 0));
        w.WriteU8((byte)(Remember ? 1 : 0));
        w.WriteU8((byte)Groups.Length);
        w.WriteU16(EventSeq);
        w.WriteU8((byte)EventKind);
        w.WriteU8(EventGroup);

        foreach (var (group, name, cats) in groups)
        {
            w.WriteU8(group.Id);
            w.WriteU8((byte)group.Flags);
            w.WriteU8((byte)name.Length);
            w.WriteBytes(name);
            w.WriteU8((byte)cats.Length);
            w.WriteBytes(cats);
        }

        w.WriteU8((byte)Headers.Length);
        foreach (var (header, name) in headers)
        {
            w.WriteU8((byte)name.Length);
            w.WriteBytes(name);
            w.WriteU8((byte)header.Features.Length);
            foreach (var id in header.Features) w.WriteU16(id);
        }

        return bytes;
    }

    /// <summary>A <c>u8</c> length and that many bytes of UTF-8, or a truncation named after <paramref name="what"/>.</summary>
    private static string ReadText(ref SpanReader r, string what)
    {
        if (r.Remaining < 1) throw new ProtocolException($"MANIP_LIST stops before {what}");

        int length = r.ReadU8();
        if (r.Remaining < length)
        {
            throw new ProtocolException($"MANIP_LIST names {length} bytes of {what} but carries {r.Remaining}");
        }

        return Encoding.UTF8.GetString(r.ReadSpan(length)).TrimEnd('\0');
    }

    private static string[] SplitCategories(string cats) =>
        cats.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static byte[] Field(string text, string what)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > byte.MaxValue) throw new ArgumentException($"a {what} is at most 255 bytes");
        return bytes;
    }
}
