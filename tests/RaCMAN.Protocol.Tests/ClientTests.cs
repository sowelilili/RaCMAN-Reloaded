using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

using RaCMAN.App;
using RaCMAN.App.Panels;
using RaCMAN.Protocol.Testing;

namespace RaCMAN.Protocol.Tests;

public class ClientTests
{
    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }

        return condition();
    }

    private static async Task<(FakeQwarkServer Server, QwarkClient Client)> ConnectAsync(bool autoReconnect = false)
    {
        var server = new FakeQwarkServer();
        server.Start();

        var client = new QwarkClient { AutoReconnect = autoReconnect };
        await client.ConnectAsync("127.0.0.1", server.Port);
        return (server, client);
    }

    [Fact]
    public async Task ConnectSendsHelloAndSubscribe()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.True(client.IsConnected);
            Assert.Equal(1, server.HelloCount);
            Assert.Equal(1, server.SubscribeCount);
            Assert.NotNull(client.LatestSession);
            Assert.Equal("NPEA00385", client.LatestSession!.TitleId);
            Assert.True(client.TelemetryPort > 0);
        }
    }

    [Fact]
    public async Task TelemetryArrivesOverUdp()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            int received = 0;
            client.TelemetryReceived += _ => Interlocked.Increment(ref received);

            Assert.True(await WaitFor(() => client.LatestTelemetry is not null));
            Assert.True(await WaitFor(() => Volatile.Read(ref received) >= 2));
            Assert.Equal(GameId.Rac1, client.LatestTelemetry!.Session.Game);
        }
    }

    [Fact]
    public async Task GetStateReturnsTheTelemetryPacketOverTcp()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var packet = await client.GetStateAsync();
            Assert.Equal("NPEA00385", packet.Session.TitleId);
            Assert.Equal(SessionState.Ingame, packet.Session.State);
        }
    }

    [Fact]
    public async Task DescribeReturnsTheFeatureTable()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var describe = await client.DescribeAsync();
            Assert.Equal(GameId.Rac1, describe.Game);
            Assert.Equal(new[] { "Cheats", "Movement" }, describe.Groups);
            Assert.Equal(11, describe.Features.Length);
            Assert.Equal("Infinite ammo", describe.Features[0].Label);
            Assert.Equal(FeatureKind.Color, describe.Features[5].Kind);

            // Revision 1.2: the two flagged savefile ACTIONs at the end of the table.
            Assert.True(describe.Features[6].SavesAside);
            Assert.True(describe.Features[7].LoadsAside);

            // Revision 1.3: the live toggle, whose state the console reads out of the game.
            Assert.True(describe.Features[8].IsLive);

            // qwark has nothing to apply on boot for it, so the auto op is refused.
            var refused = await Assert.ThrowsAsync<QwarkStatusException>(
                () => client.FeatureSetAutoAsync(describe.Features[8].Id, true));
            Assert.Equal(Status.Unsupported, refused.Status);

            // The toggle that patches instructions, which a platform without code patches refuses.
            Assert.True(describe.Features[9].WritesCode);

            // Revision 1.7: the signed VALUE, and the width the row carries in its `bits` byte.
            var signed = describe.Features[10];
            Assert.True(signed.IsSigned);
            Assert.Equal(16, signed.FieldBits);
            Assert.Equal(0u, signed.Min);
            Assert.Equal(0u, signed.Max);
        }
    }

    /// <summary>
    /// Revision 1.7, end to end: the console reports the raw field, the client reads it as the
    /// number the game means, and what it sends back is the low bits of that field again.
    /// </summary>
    [Fact]
    public async Task SignedValueRoundTripsThroughDescribeAndFeatureSet()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var describe = await client.DescribeAsync();
            var qe = Assert.Single(Array.FindAll(describe.Features, f => f.IsSigned));
            Assert.Equal("QE offset", qe.Label);
            Assert.Equal(16, qe.FieldBits);
            Assert.Equal((byte?)4, qe.MirrorReadout);
            const byte mirror = 4;

            // The console holds 0xFFFF in the halfword, which is the -1 the old dialog offered.
            var state = await client.GetStateAsync();
            Assert.Equal(0xFFFFu, state.Session.ReadoutAt(mirror));
            Assert.Equal(-1L, qe.SignExtend(state.Session.ReadoutAt(mirror)!.Value));

            await client.FeatureSetAsync(qe.Id, qe.Encode(-42));

            state = await client.GetStateAsync();
            Assert.Equal(0xFFD6u, state.Session.ReadoutAt(mirror));
            Assert.Equal(-42L, qe.SignExtend(state.Session.ReadoutAt(mirror)!.Value));

            // A value past the end of the field is clamped on the way out, never wrapped.
            await client.FeatureSetAsync(qe.Id, qe.Encode(-70000));

            state = await client.GetStateAsync();
            Assert.Equal(0x8000u, state.Session.ReadoutAt(mirror));
            Assert.Equal(-32768L, qe.SignExtend(state.Session.ReadoutAt(mirror)!.Value));
        }
    }

    [Fact]
    public async Task FeatureOptionsReturnsTheEnumChoices()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var options = await client.FeatureOptionsAsync(4);
            Assert.Equal(new[] { "Off", "Ghost", "Ghost and no clip" }, options);

            var missing = await Assert.ThrowsAsync<QwarkStatusException>(() => client.FeatureOptionsAsync(9));
            Assert.Equal(Status.Unsupported, missing.Status);
        }
    }

    [Fact]
    public async Task FeatureSetAutoUpdatesTheAutoMask()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            await client.FeatureSetAutoAsync(3, true);
            var state = await client.GetStateAsync();
            Assert.Equal(0b1000ul, state.Session.ToggleAuto);
        }
    }

    [Fact]
    public async Task TelemetryTickAdvances()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.True(await WaitFor(() => client.LatestTelemetry is not null));
            uint first = client.LatestTelemetry!.Session.Tick;
            Assert.True(await WaitFor(() => client.LatestTelemetry!.Session.Tick > first));
        }
    }

    [Fact]
    public async Task FeatureSetUpdatesTheToggleMask()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            await client.FeatureSetAsync(1, 1);
            var state = await client.GetStateAsync();
            Assert.Equal(0b10ul, state.Session.ToggleState);

            await client.FeatureSetAsync(1, 0);
            state = await client.GetStateAsync();
            Assert.Equal(0ul, state.Session.ToggleState);
        }
    }

    [Fact]
    public async Task WatchesAppearInTheListAndInTelemetry()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            byte id = await client.WatchAddAsync(server.MemoryBase + 4, 4);
            Assert.Equal(0, id);

            // The same address and size returns the existing id.
            Assert.Equal(id, await client.WatchAddAsync(server.MemoryBase + 4, 4));

            var list = await client.WatchListAsync();
            Assert.Equal(new WatchEntry(0, 4, server.MemoryBase + 4), Assert.Single(list));

            Assert.True(await WaitFor(() => client.LatestTelemetry?.Watches.Length == 1));
            var watch = client.LatestTelemetry!.Watches[0];
            Assert.True(watch.Valid);
            Assert.Equal(0x04050607ul, watch.Value);

            await client.WatchRemoveAsync(id);
            Assert.Empty(await client.WatchListAsync());
        }
    }

    [Fact]
    public async Task MemoryReadAndWriteHitTheFakeProcess()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var read = await client.MemReadAsync(server.MemoryBase, 8);
            Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, read);

            await client.MemWriteAsync(server.MemoryBase + 2, new byte[] { 0xDE, 0xAD });
            read = await client.MemReadAsync(server.MemoryBase, 4);
            Assert.Equal(new byte[] { 0, 1, 0xDE, 0xAD }, read);
        }
    }

    [Fact]
    public async Task ListOpcodesRoundTrip()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var positions = await client.PosListAsync();
            Assert.Equal(8, positions.Slots.Length);
            Assert.True(positions.Slots[0].Filled);
            Assert.False(positions.Slots[7].Filled);

            var planets = await client.PlanetListAsync();
            Assert.Equal(new[] { "Veldin", "Novalis", "Aridia", "Kerwan" }, planets.Names);
            Assert.Equal(new[] { 0, 1, 2, 3 }, planets.Order);

            var mods = await client.ModListAsync();
            Assert.Equal(2, mods.Length);
            Assert.Equal("crash-patch", mods[0].DirName);
            Assert.True(mods[1].NeedsLua);

            await client.ComboSetAsync(ComboAction.SavePosition, 0x0B);
            var combos = await client.ComboListAsync();
            // One row per action, in action order, as the module lists them: unset ones carry 0.
            // Revision 1.34: the Trainer's seven page combos after the seven of before.
            Assert.Equal(Enumerable.Range(0, 14).Select(i => (ComboAction)i), combos.Select(c => c.Action));
            Assert.Contains(new ComboEntry(ComboAction.Die, 0), combos);
            Assert.Contains(new ComboEntry(ComboAction.SavePosition, 0x0B), combos);
            // Revision 1.22: the console menu's combo is there before anybody sets it.
            Assert.Contains(new ComboEntry(ComboAction.OpenConsoleMenu, 0x060F), combos);
        }
    }

    /// <summary>
    /// COMBO_SUSPEND, revision 1.8. The fake server takes `u8 suspend` and nothing else, so a
    /// request encoded any other way comes back BAD_ARG rather than being recorded.
    /// </summary>
    [Fact]
    public async Task ComboSuspendRoundTrips()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.Equal(0x0082, (int)Opcode.ComboSuspend);
            Assert.Null(server.CombosSuspended);

            await client.ComboSuspendAsync(true);
            Assert.True(server.CombosSuspended);

            await client.ComboSuspendAsync(false);
            Assert.False(server.CombosSuspended);
        }
    }

    /// <summary>
    /// COMBO_ENABLE, revision 1.12: the console's own switch over every combo it holds. It is `u8
    /// on` at 0x0083 and nothing comes back, so the answer is flags bit3 — on the GET_STATE
    /// snapshot and on the telemetry packets the panels actually read.
    /// </summary>
    [Fact]
    public async Task ComboEnableTurnsTheConsolesComboSwitchOffAndOnAgain()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.Equal(0x0083, (int)Opcode.ComboEnable);
            Assert.True(server.CombosEnabled);
            Assert.False((await client.GetStateAsync()).Session.CombosOff);

            await client.ComboEnableAsync(false);
            Assert.False(server.CombosEnabled);
            Assert.True((await client.GetStateAsync()).Session.CombosOff);

            // And the next UDP packet, which is where the flag has to be for a panel to draw it:
            // TelemetryViaTcp is what says the snapshot came off the wire rather than out of the
            // GET_STATE above.
            Assert.True(await WaitFor(() =>
                client.LatestTelemetry is { Session.CombosOff: true } && !client.TelemetryViaTcp));

            await client.ComboEnableAsync(true);
            Assert.True(server.CombosEnabled);
            Assert.True(await WaitFor(() =>
                client.LatestTelemetry is { Session.CombosOff: false } && !client.TelemetryViaTcp));
        }
    }

    /// <summary>
    /// The switch is a switch: the console takes 0 and 1 and refuses everything else rather than
    /// reading some third value as one of them.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(255)]
    public async Task ComboEnableRefusesAByteThatIsNeitherOffNorOn(byte value)
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var refused = await Assert.ThrowsAsync<QwarkStatusException>(
                () => client.RequestAsync(Opcode.ComboEnable, new[] { value }));

            Assert.Equal(Status.BadArg, refused.Status);
            Assert.True(server.CombosEnabled);
        }
    }

    [Fact]
    public async Task UnlockListAndSetRoundTrip()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            const byte owned = UnlockList.PrimarySlot;
            const byte xp = 2;
            const byte ammo = 3;

            var list = await client.UnlockListAsync();
            Assert.Equal(new[] { "Weapons", "Gadgets" }, list.Categories);
            Assert.Equal(5, list.Unlocks.Length);

            // The console says what its four value slots mean; the panel draws them from this.
            Assert.Equal(4, list.Fields.Length);
            Assert.Equal(new UnlockField("Owned", UnlockFieldKind.Flag, 0), list.FieldAt(owned));
            Assert.Equal(new UnlockField("Level", UnlockFieldKind.Number, 8), list.FieldAt(1));
            Assert.Equal("XP", list.FieldAt(xp).Name);
            Assert.Equal(UnlockFieldKind.Number, list.FieldAt(ammo).Kind);

            var ryno = list.Unlocks.Single(u => u.Name == "RYNO");
            Assert.Equal(0u, ryno.Values[owned]);
            Assert.True(ryno.HasField(ammo));
            Assert.False(ryno.HasField(xp));

            await client.UnlockSetAsync(ryno.Id, owned, 1);
            await client.UnlockSetAsync(ryno.Id, ammo, 50);

            var again = (await client.UnlockListAsync()).Unlocks.Single(u => u.Id == ryno.Id);
            Assert.Equal(1u, again.Values[owned]);
            Assert.Equal(50u, again.Values[ammo]);

            // A field the entry does not carry is refused rather than silently written.
            var refused = await Assert.ThrowsAsync<QwarkStatusException>(
                () => client.UnlockSetAsync(ryno.Id, xp, 3));
            Assert.Equal(Status.BadArg, refused.Status);
        }
    }

    [Fact]
    public async Task LevelFlagsGetSetAndResetRoundTrip()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var flags = await client.LevelFlagsGetAsync(2);
            Assert.Equal(64, flags.Length);
            Assert.Equal(server.LevelFlags[2], flags);

            await client.LevelFlagsSetAsync(2, offset: 5, value: 0xA7);
            flags = await client.LevelFlagsGetAsync(2);
            Assert.Equal(0xA7, flags[5]);

            var outOfRange = await Assert.ThrowsAsync<QwarkStatusException>(
                () => client.LevelFlagsSetAsync(2, offset: 64, value: 1));
            Assert.Equal(Status.BadArg, outOfRange.Status);

            await client.LevelFlagsResetAsync(2);
            Assert.Equal(1, server.LevelFlagsResetCount);
            Assert.All(await client.LevelFlagsGetAsync(2), b => Assert.Equal(0, b));

            var missing = await Assert.ThrowsAsync<QwarkStatusException>(() => client.LevelFlagsGetAsync(200));
            Assert.Equal(Status.Unsupported, missing.Status);
        }
    }

    [Fact]
    public async Task MobyTablePointsAtRowsTheClientCanRead()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var info = await client.MobyTableAsync();
            Assert.Equal(FakeQwarkServer.MobyStride, info.Stride);

            uint start = BitConverter.ToUInt32(
                (await client.MemReadAsync(info.TablePointerAddress, 4)).Reverse().ToArray(), 0);
            uint end = BitConverter.ToUInt32(
                (await client.MemReadAsync(info.TableEndPointerAddress, 4)).Reverse().ToArray(), 0);

            Assert.Equal(server.MemoryBase + FakeQwarkServer.MobyTableOffset, start);
            Assert.Equal(FakeQwarkServer.MobyCount, (int)((end - start) / info.Stride));

            var rows = await client.MemReadAsync(start, end - start);
            Assert.Equal(FakeQwarkServer.MobyCount * FakeQwarkServer.MobyStride, rows.Length);
        }
    }

    /// <summary>
    /// Revision 1.11: MEM_READ takes 16384 bytes at the most, and a client that asks for more is
    /// stopped while the frame is being built rather than by a console that closes the connection.
    /// </summary>
    [Fact]
    public async Task AReadLongerThanTheCapIsRefusedBeforeItIsSent()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.Equal(16384, QwarkClient.MaxReadLength);
            Assert.Equal(16380, QwarkClient.MaxWriteLength);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => client.MemReadAsync(server.MemoryBase, QwarkClient.MaxReadLength + 1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => client.MemWriteAsync(server.MemoryBase, new byte[QwarkClient.MaxWriteLength + 1]));

            // Nothing went out, so the connection is still there and still answering.
            server.ClearRequestLog();
            await client.HeartbeatAsync();
            Assert.Equal(new[] { Opcode.Heartbeat }, server.RequestLog());
        }
    }

    /// <summary>
    /// The console's side of the same rule: a request frame announcing more than QWARK_MAX_PAYLOAD
    /// cannot be drained into a buffer the module never allocates, so it closes the connection
    /// rather than answering. This is what a client still asking for 64 KB would meet.
    /// </summary>
    [Fact]
    public async Task AnOversizeRequestFrameClosesTheConnection()
    {
        using var server = new FakeQwarkServer();
        server.Start();

        using var raw = new TcpClient();
        await raw.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = raw.GetStream();

        // A MEM_READ whose header claims 65600 payload bytes: the cap as it was, and now too long.
        var header = new byte[Frame.HeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), Frame.MaxReceivePayload);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6, 2), (ushort)Opcode.MemRead);
        await stream.WriteAsync(header);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await stream.ReadAsync(new byte[Frame.HeaderSize], timeout.Token));
    }

    /// <summary>
    /// The Viewer tab still lets anyone ask for 64 KB; it is now four MEM_READs rather than one,
    /// and what the box shows is all of it, in order.
    /// </summary>
    [Fact]
    public async Task TheViewerReadsSixtyFourKilobytesInFourPieces()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            server.SetMemorySize(96 * 1024);
            server.ClearRequestLog();

            byte[]? dump = null;
            await MemoryPanel.ReadRangeAsync(client, server.MemoryBase, 65536, bytes => dump = bytes);

            Assert.NotNull(dump);
            Assert.Equal(server.Memory.AsSpan(0, 65536).ToArray(), dump);
            Assert.Equal(4, server.RequestLog().Count(op => op == Opcode.MemRead));
        }
    }

    /// <summary>
    /// A piece the console refuses ends the read, and what had already arrived is kept: a short
    /// dump of the address someone asked about is worth more than none. The status is not
    /// swallowed, so the panel's runner still has one failure to report.
    /// </summary>
    [Fact]
    public async Task AViewerReadThatFailsPartWayKeepsWhatArrived()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            // Two pieces fit in the fake process; the third runs off the end of it.
            server.SetMemorySize(QwarkClient.MaxReadLength * 2);

            byte[]? dump = null;
            var failed = await Assert.ThrowsAsync<QwarkStatusException>(
                () => MemoryPanel.ReadRangeAsync(client, server.MemoryBase, 65536, bytes => dump = bytes));

            Assert.Equal(Status.BadArg, failed.Status);
            Assert.NotNull(dump);
            Assert.Equal(QwarkClient.MaxReadLength * 2, dump!.Length);
            Assert.Equal(server.Memory, dump);
        }
    }

    /// <summary>
    /// The row cap is what it was, so a capped read is the same 2048 rows it used to be; only the
    /// number of requests it takes to fetch them changed.
    /// </summary>
    [Fact]
    public async Task MobyTableReaderWalksACappedTableInPieces()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            server.SetMobyRows(MobyTableReader.DefaultRowCap);
            server.ClearRequestLog();

            var layout = MobyLayouts.Load(Path.Combine(AppContext.BaseDirectory, "data", "moby"))[GameId.Rac1];
            var snapshot = await MobyTableReader.ReadAsync(client, layout);

            Assert.Equal(MobyTableReader.DefaultRowCap, snapshot.TotalRows);
            Assert.Equal(MobyTableReader.DefaultRowCap, snapshot.Rows.Length);
            Assert.False(snapshot.Capped);

            // The same rows the fake console laid down, decoded exactly as the eight-row table is.
            for (int i = 0; i < snapshot.Rows.Length; i++)
            {
                var row = snapshot.Rows[i];
                Assert.Equal(snapshot.Start + (uint)(i * FakeQwarkServer.MobyStride), row.Address);
                Assert.Equal(100f + i, row.X);
                Assert.Equal(5000 + (i * 7), row.OClass);
                Assert.Equal(1 + i, row.Uid);
            }

            // 64 rows of 0x100 bytes fit one 16 KB read, plus the two pointer words in front.
            int rowsPerRead = QwarkClient.MaxReadLength / FakeQwarkServer.MobyStride;
            Assert.Equal(2 + (MobyTableReader.DefaultRowCap / rowsPerRead),
                server.RequestLog().Count(op => op == Opcode.MemRead));
        }
    }

    [Fact]
    public async Task MobyTableReaderWalksTheTableAndDecodesTheRac1Layout()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var layout = MobyLayouts.Load(Path.Combine(AppContext.BaseDirectory, "data", "moby"))[GameId.Rac1];
            var snapshot = await MobyTableReader.ReadAsync(client, layout);

            Assert.Equal(FakeQwarkServer.MobyCount, snapshot.TotalRows);
            Assert.Equal(FakeQwarkServer.MobyCount, snapshot.Rows.Length);
            Assert.False(snapshot.Capped);
            Assert.Equal(server.MemoryBase + FakeQwarkServer.MobyTableOffset, snapshot.Start);

            // The fake console lays down x = 100 + i, oClass = 5000 + 7i, UID = 1 + i, state = i % 5.
            for (int i = 0; i < snapshot.Rows.Length; i++)
            {
                var row = snapshot.Rows[i];
                Assert.Equal(i, row.Index);
                Assert.Equal(snapshot.Start + (uint)(i * FakeQwarkServer.MobyStride), row.Address);
                Assert.Equal(100f + i, row.X);
                Assert.Equal(200f + i, row.Y);
                Assert.Equal(300f + i, row.Z);
                Assert.Equal(5000 + i * 7, row.OClass);
                Assert.Equal(1 + i, row.Uid);
                Assert.Equal(i % 5, row.State);
            }
        }
    }

    /// <summary>
    /// What the moby inspector does, without the window: one MEM_READ of a row, every field of the
    /// layout's struct decoded out of it, and one field written back and read again. The window
    /// only owns the boxes those strings go in.
    /// </summary>
    [Fact]
    public async Task TheMobyInspectorReadsARowDecodesEveryFieldAndWritesOneBack()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var layout = MobyLayouts.Load(Path.Combine(AppContext.BaseDirectory, "data", "moby"))[GameId.Rac1];
            uint address = server.MemoryBase + FakeQwarkServer.MobyTableOffset;

            var row = await client.MemReadAsync(address, (uint)layout.Stride);
            Assert.Equal(layout.Stride, row.Length);

            foreach (var field in layout.Struct)
            {
                string shown = MobyFieldCodec.Format(field, row);
                Assert.False(shown.Length == 0, $"{field.Name} ({field.Type}) showed nothing");
                if (!MobyFieldCodec.IsEditable(field.Type)) continue;

                // Every editable field takes back exactly what it shows. The floats in this row are
                // whole numbers, so they survive being shown to four decimals as well.
                Assert.True(MobyFieldCodec.TryEncode(field, shown, out var bytes), $"{field.Name} refused '{shown}'");
                Assert.Equal(row.AsSpan(field.Offset, field.Length).ToArray(), bytes);
            }

            // The fake console's first row: x = 100, y = 200, z = 300, and a w nobody set.
            var position = layout.Struct.Single(f => f.Name == "position");
            Assert.Equal("100, 200, 300, 0", MobyFieldCodec.Format(position, row));

            // A field written the way the inspector writes one, and the row again to prove it.
            var oClass = layout.Struct.Single(f => f.Name == "oClass");
            Assert.True(MobyFieldCodec.TryEncode(oClass, "1234", out var written));
            await client.MemWriteAsync(address + (uint)oClass.Offset, written);

            Assert.True(MobyFieldCodec.TryEncode(position, "1.5, -2.5, 3, 4", out var moved));
            await client.MemWriteAsync(address + (uint)position.Offset, moved);

            var again = await client.MemReadAsync(address, (uint)layout.Stride);
            Assert.Equal("1234", MobyFieldCodec.Format(oClass, again));
            Assert.Equal("1.5, -2.5, 3, 4", MobyFieldCodec.Format(position, again));

            // And the table's own columns read the row the same way the inspector just did.
            var decoded = MobyTableReader.Decode(layout, 0, address, again);
            Assert.Equal(1234, decoded.OClass);
            Assert.Equal(1.5f, decoded.X);
        }
    }

    /// <summary>
    /// Revision 1.34: Tools of Destruction's moby pool from the fake console. The table ends at the
    /// last index in use, so the two live-looking slots past it are never read, and the free slots
    /// below it are left out of the list while every live row keeps its pool index; the ToD layout
    /// decodes the position at 0x30, the class at 0x50 and the handle at 0x64.
    /// </summary>
    [Fact]
    public async Task MobyTableReaderListsToDsLiveMobysFromItsPool()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            server.UseTod();
            var layout = MobyLayouts.Load(Path.Combine(AppContext.BaseDirectory, "data", "moby"))[GameId.Tod];

            var snapshot = await MobyTableReader.ReadAsync(client, layout);

            Assert.True(snapshot.Info.EndIsLastIndex && snapshot.Info.HasLiveTest);
            Assert.Equal(FakeQwarkServer.TodMobyStride, snapshot.Info.Stride);
            Assert.Equal(FakeQwarkServer.TodMobyLastIndex + 1, snapshot.TotalRows);
            Assert.Equal(new[] { 0, 2, 4 }, snapshot.Rows.Select(r => r.Index).ToArray());
            Assert.Equal(FakeQwarkServer.TodMobyFreeSlots.Length, snapshot.FreeRows);
            Assert.False(snapshot.Capped);
            Assert.Contains("3 live and 2 free", snapshot.Describe());

            foreach (var row in snapshot.Rows)
            {
                int i = row.Index;
                Assert.Equal(snapshot.Start + (uint)(i * FakeQwarkServer.TodMobyStride), row.Address);
                Assert.Equal(10f * i, row.X);
                Assert.Equal(-5f * i, row.Y);
                Assert.Equal(1.5f + i, row.Z);
                Assert.Equal(0x100 + i, row.OClass);
                Assert.Equal(((long)(2 + i) << 16) | (long)i, row.Uid);
                Assert.Null(row.State);
            }

            // The inspector reads one row and shows every field of the layout's struct, the
            // handle as the table does; the class written back reads back.
            var first = snapshot.Rows[1];
            var bytes = await client.MemReadAsync(first.Address, (uint)layout.Stride);
            var handle = layout.Struct.Single(f => f.Name == "handle");
            Assert.Equal(((2u + 2u) << 16 | 2u).ToString(), MobyFieldCodec.Format(handle, bytes));
            var oClass = layout.Struct.Single(f => f.Name == "oClass");
            Assert.True(MobyFieldCodec.TryEncode(oClass, "777", out var written));
            await client.MemWriteAsync(first.Address + (uint)oClass.Offset, written);
            var again = await MobyTableReader.ReadAsync(client, layout);
            Assert.Equal(777, again.Rows[1].OClass);
        }
    }

    [Fact]
    public async Task MobyTableReaderCapsTheRowCountAndSaysSo()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var snapshot = await MobyTableReader.ReadAsync(client, layout: null, rowCap: 3);

            Assert.Equal(FakeQwarkServer.MobyCount, snapshot.TotalRows);
            Assert.Equal(3, snapshot.Rows.Length);
            Assert.True(snapshot.Capped);
            Assert.Contains("capped", snapshot.Describe());

            // With no layout file only the position, which is at 0x10 in all four games, is read.
            Assert.Equal(100f, snapshot.Rows[0].X);
            Assert.Null(snapshot.Rows[0].OClass);
            Assert.Null(snapshot.Rows[0].Uid);
        }
    }

    [Fact]
    public async Task FeatureSetMovesTheReadoutItMirrors()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            // Feature 3 is the VALUE that mirrors readout 0; feature 4 is the ENUM on readout 2.
            await client.FeatureSetAsync(3, 4242);
            await client.FeatureSetAsync(4, 2);

            var state = await client.GetStateAsync();
            Assert.Equal(4242u, state.Session.Readout[0]);
            Assert.Equal(2u, state.Session.Readout[2]);

            // A mirrored feature must not also flip a toggle bit.
            Assert.Equal(0ul, state.Session.ToggleState);
        }
    }

    [Fact]
    public async Task UnknownOpcodeSurfacesAsAStatusException()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var error = await Assert.ThrowsAsync<QwarkStatusException>(() => client.DieAsync());
            Assert.Equal(Status.UnknownOp, error.Status);
            Assert.Equal(Opcode.Die, error.Opcode);

            // The connection stays open after an unknown opcode.
            Assert.True(client.IsConnected);
            await client.HeartbeatAsync();
        }
    }

    [Fact]
    public async Task RequestsArePipelinedAndMatchedBySeq()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var tasks = new List<Task>();
            for (int i = 0; i < 16; i++)
            {
                uint address = server.MemoryBase + (uint)(i * 4);
                tasks.Add(Task.Run(async () =>
                {
                    var bytes = await client.MemReadAsync(address, 4);
                    Assert.Equal((byte)(address - server.MemoryBase), bytes[0]);
                }));
            }

            await Task.WhenAll(tasks);
        }
    }

    [Fact]
    public async Task HeartbeatKeepsAnIdleConnectionAlive()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.True(await WaitFor(() => server.HeartbeatCount >= 1, 6000));
        }
    }

    /// <summary>
    /// Telemetry going missing in the XMB is packets going missing, the same as in a game: once UDP
    /// has been gone for the fallback wait the client asks for the snapshot over TCP, ten times a
    /// second, which also keeps the console counting it as a subscriber, and goes back to UDP as
    /// soon as packets arrive again. A build that read this silence as a game starting asked for
    /// nothing for twenty seconds, the console stopped sending to it, and the client polled over
    /// TCP for the rest of the connection.
    /// </summary>
    [Fact]
    public async Task TelemetryLostInTheXmbFallsBackAndRecovers()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            server.Session = server.Session with { State = SessionState.Xmb };
            Assert.True(await WaitFor(() => client.LatestSession?.State == SessionState.Xmb));

            server.TelemetryMuted = true;
            Assert.True(await WaitFor(() => client.TelemetryViaTcp, 4000));

            // Ten a second once it has fallen back, not one per fallback wait.
            int polls = server.GetStateCount;
            await Task.Delay(1000);
            Assert.True(server.GetStateCount - polls >= 7, $"{server.GetStateCount - polls} polls in a second");

            server.TelemetryMuted = false;
            Assert.True(await WaitFor(() => !client.TelemetryViaTcp, 3000));
        }
    }

    /// <summary>
    /// A console on WiFi loses packets in bursts. A gap well under the fallback wait asks for
    /// nothing over TCP and never shows the fallback, which at 400 ms it did, as a flash.
    /// </summary>
    [Fact]
    public async Task ABriefTelemetryGapDoesNotFallBack()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.True(await WaitFor(() => client.LatestTelemetry is not null));

            int polls = server.GetStateCount;
            bool sawTcp = false;

            server.TelemetryMuted = true;
            var gap = Stopwatch.StartNew();
            while (gap.ElapsedMilliseconds < 800)
            {
                sawTcp |= client.TelemetryViaTcp;
                await Task.Delay(20);
            }
            server.TelemetryMuted = false;

            Assert.True(await WaitFor(() => client.TelemetryAgeMs is >= 0 and < 200));
            sawTcp |= client.TelemetryViaTcp;

            Assert.False(sawTcp);
            Assert.Equal(polls, server.GetStateCount);
        }
    }

    [Fact]
    public async Task DroppedConnectionFailsPendingRequestsAndRaisesDisconnected()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Exception? seen = null;
            bool fired = false;
            client.Disconnected += ex => { seen = ex; fired = true; };

            server.DropClients();

            Assert.True(await WaitFor(() => fired));
            Assert.False(client.IsConnected);
            await Assert.ThrowsAnyAsync<Exception>(() => client.HeartbeatAsync());
        }
    }

    [Fact]
    public async Task AutoReconnectReestablishesTheSession()
    {
        var (server, client) = await ConnectAsync(autoReconnect: true);
        using (server)
        using (client)
        {
            int established = 1;
            client.SessionEstablished += _ => Interlocked.Increment(ref established);

            server.DropClients();
            Assert.True(await WaitFor(() => !client.IsConnected));

            Assert.True(await WaitFor(() => client.IsConnected, 15000));
            Assert.True(await WaitFor(() => Volatile.Read(ref established) >= 2));
            Assert.Equal(2, server.HelloCount);
            Assert.Equal(2, server.SubscribeCount);

            // Telemetry resumes on the new subscription.
            Assert.True(await WaitFor(() => client.LatestTelemetry is not null));
        }
    }

    [Fact]
    public async Task ReconnectBacksOffWhileTheServerIsGone()
    {
        var server = new FakeQwarkServer();
        server.Start();
        using var client = new QwarkClient { AutoReconnect = true };
        await client.ConnectAsync("127.0.0.1", server.Port);

        server.Dispose();
        Assert.True(await WaitFor(() => !client.IsConnected));
        Assert.True(await WaitFor(() => client.ReconnectAttempt >= 2, 10000));
        Assert.True(client.WantsConnection);
        Assert.True(client.ReconnectRemaining > TimeSpan.Zero);

        await client.DisconnectAsync();
        Assert.False(client.WantsConnection);
    }

    [Fact]
    public async Task TheHookRunsBeforeEveryReconnectAttemptAndAFailingOneChangesNothing()
    {
        using var server = new FakeQwarkServer();
        server.Start();

        using var client = new QwarkClient { AutoReconnect = true };
        int hooks = 0;

        // The client knows nothing about what the hook does, so one that throws must leave the
        // attempt it precedes exactly as it would have been: this is where the app asks webMAN
        // whether the module is still loaded, and a console that is away refuses that too.
        client.BeforeReconnect = (_, _) =>
        {
            Interlocked.Increment(ref hooks);
            throw new IOException("webMAN did not answer");
        };

        await client.ConnectAsync("127.0.0.1", server.Port);
        int established = 1;
        client.SessionEstablished += _ => Interlocked.Increment(ref established);

        // The console drops the link but is still there. The hook runs, throws, and the attempt
        // behind it lands anyway: a hook that failed says nothing about whether qwark is up. The
        // attempt has landed when its session is established: the transport is up a HELLO before
        // that, and waiting on it alone counted the server's HELLOs a moment too soon.
        server.DropClients();
        Assert.True(await WaitFor(() => !client.IsConnected));
        Assert.True(await WaitFor(() => Volatile.Read(ref established) >= 2, 15000));
        Assert.True(client.IsConnected);
        Assert.True(Volatile.Read(ref hooks) >= 1);
        Assert.Equal(2, server.HelloCount);

        // Now the console goes away for good, and every attempt the loop makes is preceded by one
        // hook of its own rather than by the first one only.
        int before = Volatile.Read(ref hooks);
        server.StopListening();
        server.DropClients();

        Assert.True(await WaitFor(() => !client.IsConnected));
        Assert.True(await WaitFor(() => Volatile.Read(ref hooks) >= before + 3, 20000));
        Assert.True(client.ReconnectAttempt >= 3);

        await client.DisconnectAsync();
    }

    [Fact]
    public async Task ALinkLostDuringAReconnectsAutosplitPrimeIsTriedAgain()
    {
        var (server, client) = await ConnectAsync(autoReconnect: true);
        using (server)
        using (client)
        {
            int established = 1;
            client.SessionEstablished += _ => Interlocked.Increment(ref established);

            // From here on the first AUTOSPLIT_EVENTS is the prime of the reconnect below, the
            // last request of its handshake, and the console drops the link on it, once.
            int primes = 0;
            server.Fault = op => op == Opcode.AutosplitEvents && Interlocked.Increment(ref primes) == 1
                ? RequestFault.CloseConnection
                : RequestFault.None;

            server.DropClients();

            // HELLO 1 was the first connection, HELLO 2 the attempt that lost its link, and
            // HELLO 3 is the attempt after it, which only exists if the loop kept going.
            Assert.True(await WaitFor(() => server.HelloCount >= 3, 20000));
            Assert.True(await WaitFor(() => client.IsConnected && Volatile.Read(ref established) >= 2));

            // The attempt that lost its link never said it was established.
            Assert.Equal(2, Volatile.Read(ref established));
            Assert.True(Volatile.Read(ref primes) >= 2);
        }
    }

    [Fact]
    public async Task AHeartbeatThatIsNotAnsweredIsNotTheLastOne()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            client.RequestTimeout = TimeSpan.FromSeconds(1);

            // The console reads the first heartbeat and says nothing; every later one it answers.
            int heartbeats = 0;
            server.Fault = op => op == Opcode.Heartbeat && Interlocked.Increment(ref heartbeats) == 1
                ? RequestFault.NoReply
                : RequestFault.None;

            // Idle for 2 s, a heartbeat that times out after 1 s, and then one every 2 s.
            Assert.True(await WaitFor(() => Volatile.Read(ref heartbeats) >= 3, 12000));
            Assert.True(client.IsConnected);
            Assert.True(server.HeartbeatCount >= 2);
        }
    }

    /// <summary>
    /// A loss reported for a connection that has already been replaced. Every request a teardown
    /// fails, and the receive loop of a connection that Disconnect or a change of target closed,
    /// reports its loss from a pool thread a moment later. Under load that was after the next
    /// connection had come up, and it took that one down — in a test, as "not connected to qwark"
    /// out of the next HELLO, or as a session that never answered again. The report is called
    /// directly here because when a pool thread gets round to it cannot be arranged from outside.
    /// </summary>
    [Fact]
    public async Task ALossReportedForAConnectionAlreadyReplacedLeavesTheNewOneUp()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var client = new QwarkClient { AutoReconnect = false };
        int lost = 0;
        client.Disconnected += _ => Interlocked.Increment(ref lost);

        await client.ConnectAsync("127.0.0.1", server.Port);
        var first = client.CurrentStream!;

        // The Disconnect button, or a change of target: no event, and the next connection at once.
        await client.DisconnectAsync();
        await client.ConnectAsync("127.0.0.1", server.Port);
        var second = client.CurrentStream!;
        Assert.NotSame(first, second);

        client.HandleConnectionLost(new IOException("connection closed"), first);
        Assert.True(client.IsConnected);
        Assert.Same(second, client.CurrentStream);
        Assert.Equal(0, Volatile.Read(ref lost));
        Assert.Equal(server.Session.TitleId, (await client.GetStateAsync()).Session.TitleId);

        // The same report for the connection that is up is a real loss, and raised once.
        client.HandleConnectionLost(new IOException("connection closed"), second);
        Assert.False(client.IsConnected);
        Assert.Equal(1, Volatile.Read(ref lost));
        client.HandleConnectionLost(new IOException("connection closed"), second);
        Assert.Equal(1, Volatile.Read(ref lost));
    }

    /// <summary>
    /// A telemetry snapshot that was on its way when its connection went — a packet the UDP loop
    /// was holding, a GET_STATE reply not yet taken in — is not the latest of anything. Taken in
    /// after the teardown, it put the old console's title back on a client with no connection,
    /// which a test of the dropped link caught as a title that would not clear.
    /// </summary>
    [Fact]
    public async Task ASnapshotFromAConnectionThatHasGoneIsNotTakenIn()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var client = new QwarkClient { AutoReconnect = false };

        await client.ConnectAsync("127.0.0.1", server.Port);
        var first = client.CurrentStream!;
        var packet = await client.GetStateAsync();
        Assert.Equal(server.Session.TitleId, client.LatestSession!.TitleId);

        await client.DisconnectAsync();
        Assert.False(client.Adopt(packet, first));
        Assert.Null(client.LatestTelemetry);
        Assert.Null(client.LatestSession);

        // Nor once the next connection is up: the next one has its own.
        await client.ConnectAsync("127.0.0.1", server.Port);
        Assert.False(client.Adopt(packet, first));
        Assert.NotSame(packet, client.LatestTelemetry);

        // The connection that is up takes its snapshots in as before.
        Assert.True(client.Adopt(packet, client.CurrentStream!));
        Assert.Same(packet, client.LatestTelemetry);
    }

    [Fact]
    public async Task ModLibraryUploadsAModAndWritesQwarkSum()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            var root = Path.Combine(Path.GetTempPath(), "racman-reloaded-tests", Guid.NewGuid().ToString("N"));
            var modDir = Path.Combine(root, "NPEA00385", "test-mod");
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, "patch.txt"),
                "#- name: Test mod\n#- version: 1.0.0\n#- author: nobody\n0x1B0000: 0x60000000\n0x1C0000: cave.bin\n");
            File.WriteAllBytes(Path.Combine(modDir, "cave.bin"), new byte[] { 1, 2, 3, 4 });

            try
            {
                var library = new ModLibrary(root);
                var mod = Assert.Single(library.Scan("NPEA00385"));
                Assert.Equal("Test mod", mod.Name);
                Assert.Equal("1.0.0", mod.Version);
                Assert.Equal("nobody", mod.Author);
                Assert.Equal(new[] { "cave.bin" }, mod.BinFiles);
                Assert.False(mod.NeedsLua);

                bool uploaded = await library.EnsureUploadedAsync(client, "NPEA00385", mod, consoleHash: 0);
                Assert.True(uploaded);

                Assert.Contains("/dev_hdd0/qwark/mods/NPEA00385/test-mod", server.Directories);
                Assert.True(server.Files.ContainsKey("/dev_hdd0/qwark/mods/NPEA00385/test-mod/patch.txt"));
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, server.Files["/dev_hdd0/qwark/mods/NPEA00385/test-mod/cave.bin"]);

                var sum = Encoding.ASCII.GetString(server.Files["/dev_hdd0/qwark/mods/NPEA00385/test-mod/qwark.sum"]);
                Assert.Equal(8, sum.Length);
                Assert.Equal(ModLibrary.ComputeHash(mod), Convert.ToUInt32(sum, 16));
                Assert.Equal(1, server.ModRescanCount);

                // A matching console hash skips the upload.
                Assert.False(await library.EnsureUploadedAsync(client, "NPEA00385", mod, mod.Hash));
                Assert.Equal(1, server.ModRescanCount);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RequestOnADeadClientThrowsRatherThanHanging()
    {
        using var client = new QwarkClient { AutoReconnect = false };
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.HeartbeatAsync());
    }

    // ---------------------------------------------------------------- session-change hygiene
    //
    // "Side panels never outlive the game" (DESIGN.md section 4). AppState.Tick is the whole of
    // that rule and touches no ImGui, so it can be driven here with a hand-rolled frame loop.

    private static async Task<AppState> ConnectedStateAsync(FakeQwarkServer server)
    {
        var state = new AppState(new Settings { Ps3 = { AutoReconnect = false } });
        state.Client.AutoReconnect = false;
        await state.Client.ConnectAsync("127.0.0.1", server.Port);
        return state;
    }

    /// <summary>Runs frames until the condition holds, the way the render loop would.</summary>
    private static async Task<bool> PumpAsync(AppState state, Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            state.Tick(1f / 60f);
            if (condition()) return true;
            await Task.Delay(16);
        }

        state.Tick(1f / 60f);
        return condition();
    }

    [Fact]
    public async Task LeavingIngameDropsEverythingReadOutOfGameMemory()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length > 0));
        state.RefreshUnlocks();
        Assert.True(await PumpAsync(state, () => state.Unlocks.Unlocks.Length > 0));

        server.Session = server.Session with { State = SessionState.Quitting };

        Assert.True(await PumpAsync(state, () => state.Session.State == SessionState.Quitting));
        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length == 0));
        Assert.Empty(state.Unlocks.Unlocks);
        Assert.False(state.Ingame);

        // The descriptors describe the game, not the process, so they stay for the panels to grey out.
        Assert.NotEmpty(state.Describe.Features);
    }

    [Fact]
    public async Task ComingBackIntoTheGameRefetchesTheLists()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length > 0));

        server.Session = server.Session with { State = SessionState.Quitting };
        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length == 0));

        server.Session = server.Session with { State = SessionState.Ingame };
        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length > 0));
    }

    [Fact]
    public async Task ASameGameRebootClearsTheStaleViewsAndRereads()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length > 0));
        state.RefreshUnlocks();
        Assert.True(await PumpAsync(state, () => state.Unlocks.Unlocks.Length > 0));

        // A new generation with the same title is the reboot signal, section 4.1.
        server.Session = server.Session with { Generation = server.Session.Generation + 1 };

        Assert.True(await PumpAsync(state, () => state.Unlocks.Unlocks.Length == 0));
        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length > 0));
    }

    [Fact]
    public async Task ADifferentGameDropsEveryListAndRereadsThem()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Describe.Game == GameId.Rac1));

        server.Describe = server.Describe with
        {
            Game = GameId.Rac2,
            Features = new[] { new Feature(0, FeatureKind.Toggle, 0, 0, FeatureFlags.None, 0xFF, 0, 0, "Only one") },
        };

        server.Planets = new[] { "Oozla", "Maktar" };
        server.Session = server.Session with { Game = GameId.Rac2, TitleId = "NPEA00386", Generation = 9 };

        Assert.True(await PumpAsync(state, () => state.Describe.Game == GameId.Rac2));
        Assert.Single(state.Describe.Features);
        Assert.True(await PumpAsync(state, () => state.Planets.Length == 2));
    }

    /// <summary>
    /// qwark build 53 keeps the planet and the two reset boxes per game and reports the running
    /// game's, the last game's outside one (PROTOCOL.md 5.5), so the boxes follow a game switch with
    /// nothing kept on this side. On every frame the planet controls draw, through the XMB and
    /// across the switch both ways, the boxes are the described game's own and never the game
    /// before's. UYA, with no selection of its own yet, shows the console-wide pair a module before
    /// build 53 kept, and a load of the selection (0xFF) is the running game's in both games.
    /// </summary>
    [Fact]
    public async Task TheResetBoxesFollowAGameSwitch()
    {
        const PlanetFlags both = PlanetFlags.ResetLevelFlags | PlanetFlags.ResetSpecialBolts;
        var rac1Planets = new[] { "Veldin", "Novalis", "Aridia", "Kerwan" };
        var uyaPlanets = new[] { "(none)", "Veldin", "Florana" };

        using var server = new FakeQwarkServer();
        server.Session = server.Session with { QwarkVersion = FakeQwarkServer.PerGamePlanetSelectionBuild };
        server.Planets = rac1Planets;
        server.LegacyPlanetSelection = (1, PlanetFlags.ResetLevelFlags);
        server.Start();
        using var state = await ConnectedStateAsync(server);

        // What the boxes of each game's planet controls have to show, and the first frame that
        // drew one game's controls with anything else.
        var showing = new Dictionary<GameId, PlanetFlags>();
        int drawn = 0;
        string? stale = null;

        string Boxes() => PositionsPanel.ResetBoxSummary(
            PlanetResetOptions.For(state.Describe.Extension, state.DescribedGame).Boxes(), state.Session.PlanetFlags);

        // Frames as the render loop runs them, each checked the way PlanetLoadControls draws it:
        // nothing while the planet list is empty, else the described game's planets and the
        // session's flags.
        async Task<bool> Frames(Func<bool> until, int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                state.Tick(1f / 60f);
                if (state.Planets.Length > 0 && showing.TryGetValue(state.DescribedGame, out var want))
                {
                    drawn++;
                    if (state.Session.PlanetFlags != want)
                    {
                        stale ??= $"{state.DescribedGame} drawn with {state.Session.PlanetFlags}, want {want}";
                    }
                }

                if (until()) return true;
                await Task.Delay(16);
            }

            return until();
        }

        // RaC1 has no selection of its own yet either, so it shows the old pair.
        Assert.True(await PumpAsync(state, () =>
            state.DescribedGame == GameId.Rac1 && state.Planets.Length == 4
            && state.Session.PlanetFlags == PlanetFlags.ResetLevelFlags));
        Assert.Equal(1, state.Session.SelectedPlanet);
        Assert.Equal("Reset_level_flags:on Reset_special_bolts:off", Boxes());

        await state.Client.PlanetSelectAsync(2, both);
        Assert.True(await PumpAsync(state, () => state.Session.PlanetFlags == both));
        Assert.Equal((byte)2, server.PlanetSelectionOf(GameId.Rac1)?.Planet);
        Assert.Equal(((byte)1, PlanetFlags.ResetLevelFlags), server.LegacyPlanetSelection);
        showing[GameId.Rac1] = both;

        // The XMB: the page goes on drawing RaC1, greyed, and the boxes stay RaC1's.
        server.Session = server.Session with { State = SessionState.Xmb, Game = GameId.None, TitleId = string.Empty };
        Assert.True(await Frames(() => state.Session.State == SessionState.Xmb));
        await Frames(() => false, 300);
        Assert.Equal(4, state.Planets.Length);
        Assert.Equal("Reset_level_flags:on Reset_special_bolts:on", Boxes());

        // UYA, which reads the old pair: RaC1's ticks are not carried over for a single frame.
        showing[GameId.Rac3] = PlanetFlags.ResetLevelFlags;
        server.Describe = server.Describe with { Game = GameId.Rac3 };
        server.Planets = uyaPlanets;
        server.Session = server.Session with
        {
            State = SessionState.Ingame, Game = GameId.Rac3, TitleId = "NPEA00387",
            Generation = server.Session.Generation + 1,
        };
        Assert.True(await Frames(() => state.DescribedGame == GameId.Rac3 && state.Planets.Length == 3));
        await Frames(() => false, 200);
        Assert.Equal("Reset_level_flags:on Reset_special_bolts:off", Boxes());

        await state.Client.PlanetSelectAsync(1, PlanetFlags.ResetSpecialBolts);
        Assert.True(await PumpAsync(state, () => state.Session.PlanetFlags == PlanetFlags.ResetSpecialBolts));
        showing[GameId.Rac3] = PlanetFlags.ResetSpecialBolts;
        Assert.Equal("Reset_level_flags:off Reset_special_bolts:on", Boxes());

        await state.Client.PlanetLoadAsync();
        Assert.Equal(((byte)1, PlanetFlags.ResetSpecialBolts), server.LastPlanetLoad);

        // And back: RaC1's own selection, not UYA's.
        server.Describe = server.Describe with { Game = GameId.Rac1 };
        server.Planets = rac1Planets;
        server.Session = server.Session with
        {
            Game = GameId.Rac1, TitleId = "NPEA00385", Generation = server.Session.Generation + 1,
        };
        Assert.True(await Frames(() => state.DescribedGame == GameId.Rac1 && state.Planets.Length == 4));
        await Frames(() => false, 200);
        Assert.Equal("Reset_level_flags:on Reset_special_bolts:on", Boxes());
        Assert.Equal(2, state.Session.SelectedPlanet);

        await state.Client.PlanetLoadAsync();
        Assert.Equal(((byte)2, both), server.LastPlanetLoad);

        Assert.True(drawn > 0);
        Assert.Null(stale);
    }

    /// <summary>
    /// Against a module before build 53 the planet selection is one for the console, and the fake
    /// keeps it that way: the selection per game, and the switch above, are build 53's.
    /// </summary>
    [Fact]
    public async Task AModuleBeforeBuild53KeepsOnePlanetSelectionForTheConsole()
    {
        using var server = new FakeQwarkServer();
        server.Session = server.Session with { QwarkVersion = 52 };
        server.Start();
        using var client = new QwarkClient { AutoReconnect = false };
        await client.ConnectAsync("127.0.0.1", server.Port);

        await client.PlanetSelectAsync(3, PlanetFlags.ResetLevelFlags);
        server.Session = server.Session with { Game = GameId.Rac3, TitleId = "NPEA00387" };

        var packet = await client.GetStateAsync();
        Assert.Equal(3, packet.Session.SelectedPlanet);
        Assert.Equal(PlanetFlags.ResetLevelFlags, packet.Session.PlanetFlags);
        Assert.Null(server.PlanetSelectionOf(GameId.Rac1));
    }

    /// <summary>
    /// PLANET_LIST since build 53: the names at their ids, then the order a menu lists them in.
    /// The state keeps both, the names still indexed by id for everything that looks one up.
    /// </summary>
    [Fact]
    public async Task ThePlanetOrderTheConsoleSendsIsKeptBesideTheNames()
    {
        using var server = new FakeQwarkServer();
        server.Planets = new[] { "(none)", "Veldin", "Florana", "Phoenix Rescue", "Daxx" };
        server.PlanetOrder = new byte[] { 1, 2, 4, 3, 0 };
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.PlanetOrder.Length == 5));
        Assert.Equal(new[] { 1, 2, 4, 3, 0 }, state.PlanetOrder);
        Assert.Equal("Daxx", state.Planets[4]);
        Assert.Equal(new[] { "Veldin", "Florana", "Daxx", "Phoenix Rescue" },
            PlanetChoices.For(state.Planets, state.PlanetOrder).Labels);
    }

    /// <summary>
    /// A qwark that closes a new connection as it arrives, as one does through a game's boot: the
    /// connect fails with what happened, the connection closing, and not with the
    /// ObjectDisposedException the client's own clean-up used to throw over it, which was the
    /// toast a switch to RPCS3 showed. The reconnect loop then takes over as before.
    /// </summary>
    [Fact]
    public async Task AConnectionClosedDuringHelloFailsWithTheClosingNotTheCleanUp()
    {
        using var server = new FakeQwarkServer { ClosesNewConnections = true };
        server.Start();

        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var client = new QwarkClient { AutoReconnect = false };
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync("127.0.0.1", server.Port));

            Assert.False(ex is ObjectDisposedException, ex.ToString());
            // The closing as the receive loop saw it, or the HELLO finding the link already gone.
            Assert.True(ex is IOException or SocketException
                        || (ex is InvalidOperationException && ex.Message.Contains("not connected", StringComparison.Ordinal)),
                $"{ex.GetType().Name}: {ex.Message}");
            Assert.False(client.IsConnected);
        }

        Assert.Equal(5, server.ConnectionsClosedOnArrival);

        // Once the console keeps clients again, a client connects.
        server.ClosesNewConnections = false;
        using var later = new QwarkClient { AutoReconnect = false };
        await later.ConnectAsync("127.0.0.1", server.Port);
        Assert.True(later.IsConnected);
    }

    [Fact]
    public async Task PlanetListReadsTheOrderAndStandsInForOneThatIsMissingOrBroken()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            server.Planets = new[] { "Aranos", "Oozla", "Maktar" };
            server.PlanetOrder = new byte[] { 2, 0, 1 };
            var list = await client.PlanetListAsync();
            Assert.Equal(new[] { "Aranos", "Oozla", "Maktar" }, list.Names);
            Assert.Equal(new[] { 2, 0, 1 }, list.Order);
            Assert.True(list.OrderSent);

            // A module before build 53: the names and nothing after them, so id order.
            server.SendsPlanetOrder = false;
            list = await client.PlanetListAsync();
            Assert.Equal(new[] { "Aranos", "Oozla", "Maktar" }, list.Names);
            Assert.Equal(new[] { 0, 1, 2 }, list.Order);
            Assert.False(list.OrderSent);

            // Bytes after the names that are not every index once are no order either.
            server.SendsPlanetOrder = true;
            foreach (var broken in new[] { new byte[] { 2, 2, 1 }, new byte[] { 0, 1, 3 }, new byte[] { 1, 0 } })
            {
                server.PlanetOrder = broken;
                list = await client.PlanetListAsync();
                Assert.Equal(new[] { 0, 1, 2 }, list.Order);
                Assert.False(list.OrderSent);
            }
        }
    }

    [Fact]
    public async Task LosingTheConnectionKeepsWhatTheConsoleDescribed()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Describe.Features.Length > 0));
        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length > 0));

        server.DropClients();

        Assert.True(await PumpAsync(state, () => !state.Connected));
        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length == 0));
        Assert.Empty(state.Session.TitleId);
        Assert.Null(state.Hello);

        // The console still holds all of it and this client will be back, so the panels keep the
        // layout they had rather than emptying every time the link hiccups.
        Assert.NotEmpty(state.Describe.Features);
        Assert.NotEmpty(state.Planets);
        Assert.Equal(GameId.Rac1, state.DescribedGame);
        Assert.Equal("NPEA00385", state.DescribedTitle);
    }

    /// <summary>
    /// The user's Deadlocked session: quit, XMB, and the same game booted again. What the console
    /// described is the panels' whole layout, and it is the same game's, so nothing is thrown away
    /// and nothing is described a second time.
    /// </summary>
    [Fact]
    public async Task AQuitAndARebootReuseTheDescriptionInsteadOfReadingItAgain()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Describe.Features.Length > 0));
        Assert.True(await PumpAsync(state, () => state.AutosplitEvents.Length > 0));
        int described = server.DescribeCount;
        int features = state.Describe.Features.Length;

        // QUITTING, then the XMB with no game at all: the session change every panel follows.
        server.Session = server.Session with { State = SessionState.Quitting };
        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length == 0));

        server.Session = server.Session with
        {
            State = SessionState.Xmb,
            Game = GameId.None,
            TitleId = string.Empty,
        };

        Assert.True(await PumpAsync(state, () => state.Session.State == SessionState.Xmb));
        Assert.False(state.Ingame);

        // Everything described is still here, and still says which game it belongs to.
        Assert.Equal(features, state.Describe.Features.Length);
        Assert.NotEmpty(state.AutosplitEvents);
        Assert.NotEmpty(state.Planets);
        Assert.Equal(GameId.Rac1, state.DescribedGame);
        Assert.Equal(GameId.Rac1, state.Autosplitter.Game);
        Assert.NotEmpty(state.Autosplitter.Descriptors);
        Assert.Equal(described, server.DescribeCount);

        // The same game boots again, one generation on.
        server.Session = server.Session with
        {
            State = SessionState.Ingame,
            Game = GameId.Rac1,
            TitleId = "NPEA00385",
            Generation = server.Session.Generation + 1,
        };

        Assert.True(await PumpAsync(state, () => state.Positions.Slots.Length > 0));
        Assert.Equal(features, state.Describe.Features.Length);
        Assert.Equal(described, server.DescribeCount);

        // And none of it was said out loud. The reads that land mid-transition are nobody's doing,
        // so a NOT_INGAME or an UNSUPPORTED from one of them is not a toast, and the reboot itself
        // is debug-only now: the console handles it and the user has a game to play.
        Assert.DoesNotContain(state.Toasts, toast => toast.Kind == ToastKind.Error);
        Assert.DoesNotContain(state.Toasts, toast => toast.Text.Contains("rebooted", StringComparison.Ordinal));
    }

    /// <summary>The user asked, so this one does read all of it back.</summary>
    [Fact]
    public async Task ReReadEverythingDescribesTheGameAgain()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Describe.Features.Length > 0));
        int described = server.DescribeCount;

        state.ForceRefresh();
        Assert.True(await PumpAsync(state, () => server.DescribeCount > described));
        Assert.True(await PumpAsync(state, () => state.Describe.Features.Length > 0));
    }

    [Fact]
    public async Task HelloCarriesTheProtocolAndBuildVersions()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Hello is not null));
        Assert.Equal(QwarkClient.ClientProtocolVersion, state.Hello!.ProtocolVersion);
        Assert.Equal(12, state.Hello.QwarkVersion);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(57, true)]
    [InlineData(58, true)]
    [InlineData(59, true)]
    [InlineData(60, true)]
    [InlineData(61, true)]     // the build before the one this client ships with: client 1.6.3's
    [InlineData(62, false)]    // exactly the expected build
    [InlineData(63, false)]    // a console ahead of the client is not the client's problem
    public void IsStaleBuildOnlyFlagsOlderModules(byte reported, bool stale)
    {
        Assert.Equal(62, QwarkClient.ExpectedQwarkBuild);
        Assert.Equal(stale, QwarkClient.IsStaleBuild(reported));
    }

    // ------------------------------------------------------------------ the combo capture hold
    //
    // The Combos panel keeps the ImGui out of the sequence: Capture, Cancel and the session reset
    // are three calls that only move the state's capture (AppState.ComboCapture) and send one
    // request, so the whole of the hold can be driven here with the same frame loop. The capture is
    // the state's and not a static, so another test's session change cannot drop one in flight.

    private const uint CaptureMask = (uint)PadButton.Cross | (uint)PadButton.Square;

    /// <summary>Runs frames with the pad at <paramref name="mask"/> until the panel has seen it.</summary>
    private static async Task PressAsync(AppState state, FakeQwarkServer server, uint mask)
    {
        server.Session = server.Session with { PadMask = mask };
        Assert.True(await PumpAsync(state, () => state.Session.PadMask == mask));
        CombosPanel.Update(state);
    }

    [Fact]
    public async Task CapturingHoldsTheCombosOffAndCommitCommitsAndResumes()
    {
        using var server = new FakeQwarkServer();
        // The pad has to sit still to be captured; the fake console walks it through the buttons.
        server.AnimateInput = false;
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Hello is not null));
        Assert.Null(server.CombosSuspended);

        CombosPanel.BeginCapture(state, ComboAction.Die);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == true));

        // The press, then the release that commits it: the same run of masks telemetry delivers.
        await PressAsync(state, server, CaptureMask);
        Assert.False(server.Combos.ContainsKey(ComboAction.Die));

        await PressAsync(state, server, 0);

        Assert.True(await PumpAsync(state, () => server.Combos.ContainsKey(ComboAction.Die)));
        Assert.Equal(CaptureMask, server.Combos[ComboAction.Die]);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == false));
    }

    [Fact]
    public async Task CancellingACaptureHandsTheCombosBackAndStoresNothing()
    {
        using var server = new FakeQwarkServer();
        server.AnimateInput = false;
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Hello is not null));

        CombosPanel.BeginCapture(state, ComboAction.LoadPlanet);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == true));

        await PressAsync(state, server, CaptureMask);

        CombosPanel.EndCapture(state);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == false));

        // And the buttons that were down when Cancel was pressed store nothing on the way up.
        await PressAsync(state, server, 0);
        AssertOnlyTheMenuDefault(server);
    }

    /// <summary>
    /// Revision 1.23: the fast-loads combo is captured and stored like any other row. Here rather
    /// than with the rest of revision 1.23's tests because it is driven with this class's capture
    /// helpers.
    /// </summary>
    [Fact]
    public async Task CapturingTheFastLoadsComboStoresIt()
    {
        using var server = new FakeQwarkServer();
        server.AnimateInput = false;
        server.Start();
        server.Session = server.Session with { QwarkVersion = CombosPanel.FastLoadsComboBuild };
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Hello is not null));
        Assert.True(CombosPanel.ShowsRow(ComboAction.ToggleFastLoads, state.Session.QwarkVersion));

        CombosPanel.BeginCapture(state, ComboAction.ToggleFastLoads);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == true));

        await PressAsync(state, server, CaptureMask);
        await PressAsync(state, server, 0);

        Assert.True(await PumpAsync(state, () => server.Combos.ContainsKey(ComboAction.ToggleFastLoads)));
        Assert.Equal(CaptureMask, server.Combos[ComboAction.ToggleFastLoads]);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == false));
        Assert.True(await PumpAsync(state, () => state.Combos.Any(c => c.Action == ComboAction.ToggleFastLoads)));
    }

    /// <summary>
    /// Revision 1.34: Capture on a Trainer page's row, shown by "More...", stores the combo on that
    /// page and no other, the toast names the page the module gave it, and the row then shows with
    /// the unbound pages hidden again.
    /// </summary>
    [Fact]
    public async Task CapturingAPageRowStoresItOnThatPage()
    {
        using var server = new FakeQwarkServer();
        server.AnimateInput = false;
        server.Start();
        using var state = await ConnectedStateAsync(server);

        state.RefreshCombos();
        Assert.True(await PumpAsync(state, () => TrainerPageTable.Pages(state.Combos).Count == 7));
        var table = new TrainerPageTable();
        Assert.Empty(table.Rows(TrainerPageTable.Pages(state.Combos)));
        table.Toggle();
        var unlocks = table.Rows(TrainerPageTable.Pages(state.Combos)).Single(p => p.Page == "Unlocks");

        CombosPanel.BeginCapture(state, unlocks.Action, CombosPanel.CaptureIsOverride(state.Session, unlocks));
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == true));
        await PressAsync(state, server, CaptureMask);
        await PressAsync(state, server, 0);

        Assert.True(await PumpAsync(state, () => server.Combos.ContainsKey(unlocks.Action)));
        Assert.Equal(CaptureMask, server.Combos[unlocks.Action]);
        Assert.Equal(2, server.Combos.Count);   // the menu's default and this one: no other page
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == false));
        Assert.True(await PumpAsync(state, () => TrainerPageTable.Pages(state.Combos).Single(p => p.Page == "Unlocks").Mask == CaptureMask));
        Assert.Contains(state.Toasts, t => t.Text.StartsWith("Open Unlocks page = ", StringComparison.Ordinal));

        table.Observe(PanelNav.Game);
        var row = Assert.Single(table.Rows(TrainerPageTable.Pages(state.Combos)));
        Assert.Equal("Unlocks", row.Page);
        Assert.Equal(CaptureMask, row.Mask);
    }

    /// <summary>
    /// The same row's Override, with a user's profile active: the capture is that user's own combo
    /// for that page, the shared combos untouched, and the row is flagged as the user's own.
    /// </summary>
    [Fact]
    public async Task OverridingAPageRowStoresItForTheUserOnThatPage()
    {
        using var server = new FakeQwarkServer { ProfilesSupported = true };
        server.AnimateInput = false;
        server.Start();
        using var state = await ConnectedStateAsync(server);

        await state.Client.ProfileEnableAsync(true, ProfileSetup.Fresh);
        state.RefreshCombos();
        Assert.True(await PumpAsync(state, () => CombosPanel.ShowsOverride(state.Session) && TrainerPageTable.Pages(state.Combos).Count == 7));
        var table = new TrainerPageTable();
        table.Toggle();
        var mods = table.Rows(TrainerPageTable.Pages(state.Combos)).Single(p => p.Page == "Mods");
        Assert.True(CombosPanel.ShowsOverrideButton(state.Session, mods));

        // What the row's Override button does.
        CombosPanel.BeginCapture(state, mods.Action, asOverride: true);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == true));
        await PressAsync(state, server, CaptureMask);
        await PressAsync(state, server, 0);

        Assert.True(await PumpAsync(state, () => server.ComboOverridesFor(server.SignedInUser).ContainsKey(mods.Action)));
        Assert.Equal(CaptureMask, Assert.Single(server.ComboOverridesFor(server.SignedInUser)).Value);
        AssertOnlyTheMenuDefault(server);
        Assert.True(await PumpAsync(state, () => TrainerPageTable.Pages(state.Combos).Single(p => p.Page == "Mods").Overridden));

        table.Toggle();
        var row = Assert.Single(table.Rows(TrainerPageTable.Pages(state.Combos)));
        Assert.Equal("Mods", row.Page);
        Assert.True(CombosPanel.CaptureIsOverride(state.Session, row));
    }

    /// <summary>
    /// Nothing stored but what a fresh console has: since revision 1.22 the console menu's combo
    /// has its mask before anybody sets one.
    /// </summary>
    private static void AssertOnlyTheMenuDefault(FakeQwarkServer server)
    {
        var only = Assert.Single(server.Combos);
        Assert.Equal(ComboAction.OpenConsoleMenu, only.Key);
        Assert.Equal(ComboDefaults.OpenConsoleMenu, only.Value);
    }

    [Fact]
    public async Task AGameChangeDropsTheCaptureAndTheHoldWithIt()
    {
        using var server = new FakeQwarkServer();
        server.AnimateInput = false;
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Hello is not null));

        CombosPanel.BeginCapture(state, ComboAction.SavePosition);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == true));

        server.Session = server.Session with { Game = GameId.Rac2, TitleId = "NPEA00386" };

        Assert.True(await PumpAsync(state, () => server.CombosSuspended == false));
        AssertOnlyTheMenuDefault(server);
    }

    /// <summary>
    /// The capture is the state's: another client's session change, here a dropped connection
    /// (<see cref="PanelState.DropCapture"/>, what a game change's reset goes through as well), leaves
    /// this one's capture running and it still commits. A capture in a static was dropped by any
    /// state's reset, which made these tests fail now and then beside the others in parallel.
    /// </summary>
    [Fact]
    public async Task AnotherStatesSessionChangeLeavesThisCaptureRunning()
    {
        using var server = new FakeQwarkServer();
        server.AnimateInput = false;
        server.Start();
        using var state = await ConnectedStateAsync(server);
        using var other = new AppState(new Settings { Ps3 = { AutoReconnect = false } });

        Assert.True(await PumpAsync(state, () => state.Hello is not null));

        CombosPanel.BeginCapture(state, ComboAction.Die);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == true));

        PanelState.DropCapture(other);

        await PressAsync(state, server, CaptureMask);
        await PressAsync(state, server, 0);

        Assert.True(await PumpAsync(state, () => server.Combos.ContainsKey(ComboAction.Die)));
        Assert.Equal(CaptureMask, server.Combos[ComboAction.Die]);
        Assert.True(await PumpAsync(state, () => server.CombosSuspended == false));
    }

    /// <summary>
    /// The combo switch is the console's and is worth knowing about from any panel, so the header
    /// says so for as long as it is off and says nothing about it otherwise.
    /// </summary>
    [Fact]
    public async Task TheStatusLineSaysWhenTheConsoleIsHoldingTheCombosOff()
    {
        using var server = new FakeQwarkServer();
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Telemetry is not null));
        Assert.DoesNotContain("combos disabled", state.StatusLine());

        server.CombosEnabled = false;
        Assert.True(await PumpAsync(state, () => state.Session.CombosOff));
        Assert.Contains("combos disabled", state.StatusLine());

        server.CombosEnabled = true;
        Assert.True(await PumpAsync(state, () => !state.Session.CombosOff));
        Assert.DoesNotContain("combos disabled", state.StatusLine());
    }

    // ------------------------------------------------------------------ RPCS3 (the session flags)

    [Fact]
    public async Task TheEmulatorAndCodePatchFlagsReachTheSession()
    {
        using var server = new FakeQwarkServer();
        server.Emulator = true;
        server.NoCodePatches = true;
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Hello is not null));
        Assert.True(state.Hello!.IsEmulator);
        Assert.True(state.Hello.CodePatchesUnsupported);

        // And through telemetry, which is what the panels actually read.
        Assert.True(await PumpAsync(state, () => state.Telemetry is not null));
        Assert.True(state.IsEmulator);
        Assert.True(state.CodePatchesUnsupported);
    }

    [Fact]
    public async Task WithoutTheFlagsNothingIsGatedAndPreviousPendingStillWorks()
    {
        using var server = new FakeQwarkServer();
        server.Session = server.Session with { Flags = SessionFlags.PreviousPending };
        server.Start();
        using var state = await ConnectedStateAsync(server);

        Assert.True(await PumpAsync(state, () => state.Telemetry is not null));
        Assert.True(state.Session.PreviousPending);
        Assert.False(state.IsEmulator);
        Assert.False(state.CodePatchesUnsupported);
    }

    [Fact]
    public async Task CodePatchOpsAreRefusedWhenTheConsoleSaysItCannotPatchCode()
    {
        var server = new FakeQwarkServer();
        server.NoCodePatches = true;
        server.Start();

        var client = new QwarkClient { AutoReconnect = false };
        using (server)
        using (client)
        {
            await client.ConnectAsync("127.0.0.1", server.Port);
            var describe = await client.DescribeAsync();
            var patcher = Array.Find(describe.Features, f => f.WritesCode)!;

            var setting = await Assert.ThrowsAsync<QwarkStatusException>(
                () => client.FeatureSetAsync(patcher.Id, 1));
            Assert.Equal(Status.Unsupported, setting.Status);

            var loading = await Assert.ThrowsAsync<QwarkStatusException>(() => client.ModLoadAsync("crash-patch"));
            Assert.Equal(Status.Unsupported, loading.Status);

            var patching = await Assert.ThrowsAsync<QwarkStatusException>(
                () => client.PatchApplyAsync(new[] { new PatchWord(0x300100, 0x60000000) }));
            Assert.Equal(Status.Unsupported, patching.Status);

            // A cheat that only writes data is untouched: the flag is about instructions.
            await client.FeatureSetAsync(0, 1);
            Assert.True((server.Session.ToggleState & 1ul) != 0);
        }
    }

    [Fact]
    public async Task TheSameOpsWorkWithTheFlagOff()
    {
        var (server, client) = await ConnectAsync();
        using (server)
        using (client)
        {
            Assert.False(server.NoCodePatches);

            var describe = await client.DescribeAsync();
            var patcher = Array.Find(describe.Features, f => f.WritesCode)!;

            await client.FeatureSetAsync(patcher.Id, 1);
            Assert.True((server.Session.ToggleState & (1ul << patcher.Id)) != 0);
        }
    }
}
