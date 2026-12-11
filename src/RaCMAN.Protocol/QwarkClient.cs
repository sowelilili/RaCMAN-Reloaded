using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RaCMAN.Protocol;

/// <summary>
/// The whole client side of PROTOCOL.md: one TCP connection with pipelined requests matched by
/// seq, a UDP telemetry receiver, an idle heartbeat and an auto-reconnect loop.
/// Nothing about the game is cached beyond the latest telemetry packet.
/// </summary>
public sealed class QwarkClient : IDisposable
{
    public const int DefaultPort = 9673;
    public const byte ClientProtocolVersion = 1;

    /// <summary>
    /// The qwark build this client was released beside. Unlike the protocol version it is not a
    /// wire contract: qwark bumps it whenever its feature tables change, so a console still running
    /// an older SPRX answers DESCRIBE with the old tables and the client quietly shows less than it
    /// should. Comparing it against HELLO is the only way to catch that.
    /// </summary>
    public const byte ExpectedQwarkBuild = 62;

    /// <summary>
    /// True when the console's module is older than the one shipped with this client. A newer
    /// build than expected is fine: the client is the side that is behind, and nothing breaks.
    /// The build number alone; <see cref="IsStaleModule"/> is the whole rule.
    /// </summary>
    public static bool IsStaleBuild(byte reported) => reported < ExpectedQwarkBuild;

    /// <summary>
    /// Whether the module HELLO described is not the one this client ships, so the client replaces
    /// it (PROTOCOL.md 3.1.1). An older build is stale and a newer one is not, as
    /// <see cref="IsStaleBuild"/> has it. Within the expected build, which every test build before
    /// a release reports, the build ID decides when either side is a test build: a console's test
    /// module whose ID is not the shipped module's is stale, and so is a console's release module
    /// when the client ships a test build of its number (a test build is the newer). The same ID is
    /// current, so a module once replaced is never sent again; two release modules of one build are
    /// current, as before.
    /// <para>
    /// The build number alone decides when <paramref name="shipped"/> is null (no qwark.build beside
    /// the client's module, or one for another build: nothing to compare with) and under an
    /// emulator: qwark-rpcs3.exe is started by the client from beside itself, so it is never a
    /// module left behind, and it carries no ID.
    /// </para>
    /// </summary>
    public static bool IsStaleModule(SessionInfo hello, QwarkBuildInfo? shipped)
    {
        if (hello.QwarkVersion != ExpectedQwarkBuild) return IsStaleBuild(hello.QwarkVersion);
        if (hello.IsEmulator || shipped is not { } ours || ours.Build != ExpectedQwarkBuild) return false;
        if (!hello.DevBuild && !ours.Dev) return false;
        return hello.BuildId != ours.Id;
    }

    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<ushort, TaskCompletionSource<Frame>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>
    /// Serialises autosplit delivery: the UDP push, the gap fetch it may trigger and the safety
    /// poll all raise events through here, so <see cref="AutosplitEventReceived"/> only ever sees
    /// each sequence number once and always in order.
    /// </summary>
    private readonly SemaphoreSlim _autosplitGate = new(1, 1);

    private readonly object _gate = new();

    private Socket? _socket;
    private NetworkStream? _stream;
    private UdpClient? _udp;
    private CancellationTokenSource? _connectionCts;
    private Task? _reconnectTask;
    private CancellationTokenSource? _reconnectCts;

    private int _seq;
    private long _lastSendTicks;
    private volatile bool _transportUp;
    private volatile bool _wantConnection;
    private volatile TelemetryPacket? _latestTelemetry;
    private volatile SessionInfo? _latestSession;
    private long _lastUdpTicks;
    private volatile bool _telemetryViaTcp;
    private long _reconnectAtTicks;
    private int _reconnectAttempt;
    private bool _disposed;

    private uint _lastAutosplitSeq;
    private volatile bool _autosplitPrimed;
    private volatile bool _autosplitAvailable = true;

    /// <summary>Fires after HELLO and SUBSCRIBE have succeeded, on connect and on every reconnect.</summary>
    public event Action<SessionInfo>? SessionEstablished;

    /// <summary>Fires once per lost connection, with the error that killed it when there was one.</summary>
    public event Action<Exception?>? Disconnected;

    public event Action<TelemetryPacket>? TelemetryReceived;

    /// <summary>
    /// One run event from the console, deduped by sequence number and raised in sequence order,
    /// however it arrived: the UDP push, the fetch that fills a gap the push exposed, or the
    /// safety poll. Events already in the ring when the connection opened are recorded, not
    /// raised, so a client never acts on a run that happened before it was watching.
    /// </summary>
    public event Action<AutosplitEvent>? AutosplitEventReceived;

    /// <summary>Attempt number and the delay before it, for the reconnect countdown.</summary>
    public event Action<int, TimeSpan>? Reconnecting;

    public string? Host { get; private set; }

    public int Port { get; private set; } = DefaultPort;

    public bool IsConnected => _transportUp;

    /// <summary>True while the client wants a connection: connected, or waiting to retry.</summary>
    public bool WantsConnection => _wantConnection;

    public bool AutoReconnect { get; set; } = true;

    /// <summary>
    /// Awaited once before each automatic reconnect attempt, with the attempt number. This library
    /// has no idea what it does: whatever it throws is ignored and the attempt is made anyway, so a
    /// caller can put a step of its own in front of a retry (asking the console's plugin manager
    /// whether the module is still there, say) without this client knowing anything about it.
    /// Nothing calls it for the first connect, which is the caller's own to sequence.
    /// </summary>
    public Func<int, CancellationToken, Task>? BeforeReconnect { get; set; }

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public TelemetryPacket? LatestTelemetry => _latestTelemetry;

    /// <summary>The newest SessionInfo seen, from telemetry, GET_STATE or HELLO.</summary>
    public SessionInfo? LatestSession => _latestSession;

    public int TelemetryPort { get; private set; }

    /// <summary>
    /// Milliseconds since the last UDP telemetry packet, or -1 when not connected. The same clock
    /// the TCP fallback is decided on, so this and <see cref="TelemetryViaTcp"/> never disagree:
    /// a GET_STATE reply refreshes the snapshot but is not telemetry arriving.
    /// </summary>
    public long TelemetryAgeMs =>
        _transportUp ? Math.Max(0, Environment.TickCount64 - Interlocked.Read(ref _lastUdpTicks)) : -1;

    /// <summary>True when the latest snapshot came from the TCP GET_STATE fallback, i.e. UDP telemetry isn't arriving.</summary>
    public bool TelemetryViaTcp => _telemetryViaTcp;

    public int ReconnectAttempt => Volatile.Read(ref _reconnectAttempt);

    /// <summary>The newest autosplit sequence number this client has seen. 0 before the first one.</summary>
    public uint LastAutosplitSeq => Volatile.Read(ref _lastAutosplitSeq);

    /// <summary>
    /// False once the console has answered UNKNOWN_OP for AUTOSPLIT_EVENTS, i.e. it runs a module
    /// from before revision 1.4. The poll then stops rather than asking again every second.
    /// </summary>
    public bool AutosplitAvailable => _autosplitAvailable;

    /// <summary>
    /// The backstop for a lost UDP push: AUTOSPLIT_EVENTS at 1 Hz while a game is running, or at
    /// 10 Hz when telemetry is already coming over TCP, because that says UDP is being eaten. It
    /// only runs while something is subscribed to <see cref="AutosplitEventReceived"/>; a client
    /// with the autosplitter switched off turns it back off here and stops asking.
    /// </summary>
    public bool AutosplitSafetyPoll { get; set; } = true;

    /// <summary>How long until the next reconnect attempt; zero when not waiting.</summary>
    public TimeSpan ReconnectRemaining
    {
        get
        {
            long at = Interlocked.Read(ref _reconnectAtTicks);
            if (at == 0) return TimeSpan.Zero;
            long left = at - Environment.TickCount64;
            return left <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(left);
        }
    }

    // ---------------------------------------------------------------- lifecycle

    public async Task ConnectAsync(string host, int port = DefaultPort, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        StopReconnectLoop();
        await TeardownAsync(null, raiseEvent: false).ConfigureAwait(false);

        Host = host;
        Port = port;
        _wantConnection = true;

        try
        {
            await EstablishAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A failed first connect still arms the reconnect loop when the caller asked for it.
            if (_wantConnection && AutoReconnect) StartReconnectLoop();
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        _wantConnection = false;
        StopReconnectLoop();
        await TeardownAsync(null, raiseEvent: false).ConfigureAwait(false);
    }

    private async Task EstablishAsync(CancellationToken cancellationToken)
    {
        string host = Host ?? throw new InvalidOperationException("no host to connect to");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var cts = new CancellationTokenSource();

        try
        {
            await socket.ConnectAsync(host, Port, cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: false);

            lock (_gate)
            {
                _socket = socket;
                _stream = stream;
                _udp = udp;
                _connectionCts = cts;
                _transportUp = true;
            }

            TelemetryPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;

            // Until the ring has been read once, a push carries a sequence number this client has
            // no baseline for; dropping those is what stops a reconnect replaying an old run.
            _autosplitPrimed = false;
            _autosplitAvailable = true;
            Volatile.Write(ref _lastAutosplitSeq, 0);

            Interlocked.Exchange(ref _lastSendTicks, Environment.TickCount64);
            // Start the UDP clock now; the poll loop waits UdpFallbackMs out before falling back to TCP.
            Interlocked.Exchange(ref _lastUdpTicks, Environment.TickCount64);
            _telemetryViaTcp = false;

            _ = Task.Run(() => ReceiveLoopAsync(stream, cts.Token));
            _ = Task.Run(() => TelemetryLoopAsync(udp, stream, cts.Token));
            _ = Task.Run(() => HeartbeatLoopAsync(cts.Token));
            _ = Task.Run(() => StatePollLoopAsync(cts.Token));

            var info = await HelloAsync(cancellationToken).ConfigureAwait(false);
            await SubscribeAsync((ushort)TelemetryPort, cancellationToken).ConfigureAwait(false);
            await PrimeAutosplitAsync(cancellationToken).ConfigureAwait(false);

            // The prime keeps a lost link to itself, for the poll loop's sake. Here it is the
            // last step of a handshake, and a handshake that ends without its connection has
            // failed: said so, the reconnect loop that may be running this attempt keeps going,
            // where returning let it leave with nothing connected and nothing trying.
            lock (_gate)
            {
                if (!ReferenceEquals(_stream, stream)) throw new IOException("connection closed during the handshake");
            }

            _ = Task.Run(() => AutosplitPollLoopAsync(cts.Token));

            Interlocked.Exchange(ref _reconnectAtTicks, 0);
            Volatile.Write(ref _reconnectAttempt, 0);
            SessionEstablished?.Invoke(info);
        }
        catch
        {
            // A console that closes the connection during HELLO (qwark through a game's boot, and
            // a qwark-rpcs3 booting into a game RPCS3 already runs) is seen by the receive loop
            // first, and its teardown has already cancelled and disposed this source. Cancelling it
            // again threw ObjectDisposedException out of here in place of the real failure, which
            // is what the user was shown.
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* torn down already */ }
            socket.Dispose();
            udp.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_socket, socket))
                {
                    _socket = null;
                    _stream = null;
                    _udp = null;
                    _connectionCts = null;
                    _transportUp = false;
                }
            }

            throw;
        }
    }

    private Task TeardownAsync(Exception? error, bool raiseEvent)
    {
        TearDown(error, raiseEvent, only: null);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Takes the connection down. With <paramref name="only"/> it is that connection or nothing:
    /// false, and nothing touched, when the current one is another (or there is none).
    /// </summary>
    private bool TearDown(Exception? error, bool raiseEvent, NetworkStream? only)
    {
        Socket? socket;
        NetworkStream? stream;
        UdpClient? udp;
        CancellationTokenSource? cts;
        bool wasUp;

        lock (_gate)
        {
            if (only is not null && !ReferenceEquals(_stream, only)) return false;

            socket = _socket;
            stream = _stream;
            udp = _udp;
            cts = _connectionCts;
            wasUp = _transportUp;

            _socket = null;
            _stream = null;
            _udp = null;
            _connectionCts = null;
            _transportUp = false;

            // Nothing about the console survives the connection: the client re-reads everything
            // on the next HELLO, so a stale session block must not keep colouring the UI meanwhile.
            // Cleared under the lock that Adopt takes, so a packet this connection's telemetry
            // loop is still holding cannot be put back after it.
            _latestTelemetry = null;
            _latestSession = null;
        }

        try { cts?.Cancel(); } catch { /* already gone */ }
        try { stream?.Dispose(); } catch { /* already gone */ }
        try { socket?.Dispose(); } catch { /* already gone */ }
        try { udp?.Dispose(); } catch { /* already gone */ }
        cts?.Dispose();

        var failure = error ?? new IOException("connection closed");
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var tcs)) tcs.TrySetException(failure);
        }

        if (wasUp && raiseEvent) Disconnected?.Invoke(error);
        return wasUp;
    }

    /// <summary>
    /// The connection <paramref name="stream"/> carried has failed, and it alone is taken down. A
    /// failure is reported from a pool thread some time after it happened: every request a teardown
    /// fails comes back through here, and so does the receive loop of a connection that Disconnect,
    /// a change of target or a reconnect has already replaced. Taken as "the link", any of those
    /// took the new connection down a moment after it came up — under load, often enough to see.
    /// </summary>
    internal void HandleConnectionLost(Exception? error, NetworkStream stream)
    {
        if (!TearDown(error, raiseEvent: true, only: stream)) return;

        if (_wantConnection && AutoReconnect) StartReconnectLoop();
    }

    /// <summary>The current connection, as <see cref="HandleConnectionLost"/> and <see cref="Adopt"/> know it. Tests only.</summary>
    internal NetworkStream? CurrentStream
    {
        get { lock (_gate) return _stream; }
    }

    /// <summary>
    /// Takes a telemetry snapshot as the latest, if the connection it came over is still the
    /// current one. A packet the UDP loop or a GET_STATE reply was holding when its connection went
    /// would otherwise put the old console's session back on a client that has none.
    /// </summary>
    internal bool Adopt(TelemetryPacket packet, NetworkStream connection)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_stream, connection)) return false;

            _latestTelemetry = packet;
            _latestSession = packet.Session;
            return true;
        }
    }

    private void StartReconnectLoop()
    {
        lock (_gate)
        {
            if (_reconnectTask is { IsCompleted: false }) return;
            _reconnectCts?.Dispose();
            _reconnectCts = new CancellationTokenSource();
            var token = _reconnectCts.Token;
            _reconnectTask = Task.Run(() => ReconnectLoopAsync(token), token);
        }
    }

    private void StopReconnectLoop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _reconnectCts;
            _reconnectCts = null;
            _reconnectTask = null;
        }

        try { cts?.Cancel(); } catch { /* nothing to do */ }
        cts?.Dispose();
        Interlocked.Exchange(ref _reconnectAtTicks, 0);
    }

    private async Task ReconnectLoopAsync(CancellationToken token)
    {
        int attempt = 0;
        while (!token.IsCancellationRequested && _wantConnection && AutoReconnect && !_transportUp)
        {
            attempt++;
            Volatile.Write(ref _reconnectAttempt, attempt);

            // 1 s, 2 s, 4 s, 8 s, then capped at 10 s.
            int seconds = attempt >= 5 ? 10 : 1 << (attempt - 1);
            var delay = TimeSpan.FromSeconds(Math.Min(seconds, 10));
            Interlocked.Exchange(ref _reconnectAtTicks, Environment.TickCount64 + (long)delay.TotalMilliseconds);
            Reconnecting?.Invoke(attempt, delay);

            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested || !_wantConnection) return;

            if (BeforeReconnect is { } before)
            {
                try
                {
                    await before(attempt, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    // A hook that failed has nothing to say about whether the console is there;
                    // the attempt below is what decides, exactly as it would without one.
                }

                if (token.IsCancellationRequested || !_wantConnection) return;
            }

            try
            {
                await EstablishAsync(token).ConfigureAwait(false);
                Interlocked.Exchange(ref _reconnectAtTicks, 0);

                // Back to the loop's own question rather than straight out: a link lost again
                // already finds this task still running, which is what keeps a second one from
                // starting, so this one has to be the one that tries again.
                attempt = 0;
                continue;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Keep trying; the countdown restarts with a longer delay.
            }
        }
    }

    // ---------------------------------------------------------------- loops

    private async Task ReceiveLoopAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[Frame.HeaderSize];
        try
        {
            while (!token.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                var (length, seq, code) = Frame.DecodeHeader(header);

                var payload = length == 0 ? Array.Empty<byte>() : new byte[length];
                if (length > 0) await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);

                var frame = new Frame(seq, code, payload);
                if (_pending.TryRemove(seq, out var tcs)) tcs.TrySetResult(frame);
            }
        }
        catch (OperationCanceledException)
        {
            // Torn down deliberately.
        }
        catch (ObjectDisposedException)
        {
            // Torn down deliberately.
        }
        catch (Exception ex)
        {
            HandleConnectionLost(ex, stream);
        }
    }

    // Diagnostic: RACMAN_DROP_UDP=1 receives UDP telemetry but discards it, simulating a firewall
    // that eats the console's packets, so the TCP GET_STATE fallback can be exercised on localhost.
    private static readonly bool DropUdp =
        Environment.GetEnvironmentVariable("RACMAN_DROP_UDP") == "1";

    private async Task TelemetryLoopAsync(UdpClient udp, NetworkStream connection, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(token).ConfigureAwait(false);
                if (DropUdp) continue;

                // The autosplit push shares this socket with telemetry, so it is picked off by its
                // magic and its length before the telemetry parser ever sees the bytes.
                if (AutosplitDatagram.Matches(result.Buffer))
                {
                    if (AutosplitDatagram.TryParse(result.Buffer, out var pushed))
                    {
                        await DeliverAutosplitAsync(pushed, token).ConfigureAwait(false);
                    }

                    continue;
                }

                TelemetryPacket packet;
                try
                {
                    packet = TelemetryPacket.Parse(result.Buffer);
                }
                catch (ProtocolException)
                {
                    continue;
                }

                if (!Adopt(packet, connection)) continue;

                Interlocked.Exchange(ref _lastUdpTicks, Environment.TickCount64);
                _telemetryViaTcp = false;
                TelemetryReceived?.Invoke(packet);
            }
        }
        catch (OperationCanceledException)
        {
            // Torn down deliberately.
        }
        catch (ObjectDisposedException)
        {
            // Torn down deliberately.
        }
        catch (SocketException)
        {
            // A UDP failure is not fatal to the command connection.
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                long idle = Environment.TickCount64 - Interlocked.Read(ref _lastSendTicks);
                if (idle < HeartbeatInterval.TotalMilliseconds) continue;

                try
                {
                    await HeartbeatAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is TimeoutException or QwarkStatusException)
                {
                    // Not answered in time, or refused: the link is still up as far as anyone
                    // knows, and the console stops sending telemetry to a client that has gone
                    // quiet, so this must not be the last heartbeat. The next one is due an
                    // interval after this one was sent.
                    continue;
                }
                catch
                {
                    // The receive loop reports the disconnect; nothing to do here.
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Torn down deliberately.
        }
    }

    // ---------------------------------------------------------------- request plumbing

    private ushort NextSeq()
    {
        int next = Interlocked.Increment(ref _seq);
        return (ushort)(next & 0xFFFF);
    }

    private async Task<Frame> ExchangeAsync(Opcode opcode, byte[]? payload, CancellationToken cancellationToken)
    {
        var stream = _stream;
        if (stream is null || !_transportUp) throw new InvalidOperationException("not connected to qwark");

        ushort seq = NextSeq();
        var tcs = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(seq, tcs)) throw new InvalidOperationException($"sequence number {seq} is still in flight");

        try
        {
            var bytes = Frame.Request(opcode, seq, payload).Encode();

            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastSendTicks, Environment.TickCount64);
            }
            finally
            {
                _sendLock.Release();
            }

            return await tcs.Task.WaitAsync(RequestTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (!ReferenceEquals(Volatile.Read(ref _stream), stream))
        {
            // The connection went while this was being written, and the teardown disposed the
            // stream under it: the request failed because the link closed, so say that, as the
            // teardown says it to every request it was still waiting on.
            _pending.TryRemove(seq, out _);
            throw new IOException("connection closed");
        }
        catch (Exception ex)
        {
            _pending.TryRemove(seq, out _);
            if (ex is IOException or SocketException) HandleConnectionLost(ex, stream);
            throw;
        }
    }

    /// <summary>Sends one request and throws <see cref="QwarkStatusException"/> on any non-OK status.</summary>
    public async Task<byte[]> RequestAsync(Opcode opcode, byte[]? payload = null, CancellationToken cancellationToken = default)
    {
        var reply = await ExchangeAsync(opcode, payload, cancellationToken).ConfigureAwait(false);
        if (reply.Status != Status.Ok) throw new QwarkStatusException(opcode, reply.Status);
        return reply.Payload;
    }

    private delegate void PayloadFill(scoped ref SpanWriter writer);

    private static byte[] Bytes(int size, PayloadFill fill)
    {
        var buffer = new byte[size];
        var writer = new SpanWriter(buffer);
        fill(ref writer);
        return buffer;
    }

    private static byte[] Path(string path, byte? mode = null)
    {
        var encoded = Encoding.UTF8.GetBytes(path);
        if (encoded.Length > 511) throw new ArgumentException("paths are at most 511 bytes", nameof(path));
        if (mode is null) return encoded;

        var buffer = new byte[1 + encoded.Length];
        buffer[0] = mode.Value;
        encoded.CopyTo(buffer, 1);
        return buffer;
    }

    private static string[] ParseNameList(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int count = r.ReadU8();
        var names = new string[count];
        for (int i = 0; i < count; i++) names[i] = r.ReadFixedString(24);
        return names;
    }

    private static byte[] ParseLengthPrefixed(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int length = r.ReadU16();
        return r.ReadBytes(length);
    }

    private static uint ParseU32(ReadOnlySpan<byte> payload) => new SpanReader(payload).ReadU32();

    private static byte[] DirName(string dirname)
    {
        return Bytes(32, (scoped ref SpanWriter w) => w.WriteFixedString(dirname, 32));
    }

    // ---------------------------------------------------------------- 5.1 session

    public async Task<SessionInfo> HelloAsync(CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.Hello, new[] { ClientProtocolVersion }, cancellationToken).ConfigureAwait(false);
        var info = SessionInfo.ParseHello(payload);
        _latestSession = info;
        return info;
    }

    public Task HeartbeatAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.Heartbeat, null, cancellationToken);

    public Task NotifyAsync(string text, CancellationToken cancellationToken = default)
    {
        var encoded = Encoding.UTF8.GetBytes(text);
        if (encoded.Length > 255) encoded = encoded[..255];
        return RequestAsync(Opcode.Notify, encoded, cancellationToken);
    }

    public async Task<PreviousSession> PreviousListAsync(CancellationToken cancellationToken = default) =>
        PreviousSession.Parse(await RequestAsync(Opcode.PreviousList, null, cancellationToken).ConfigureAwait(false));

    public Task PreviousReapplyAsync(PreviousCategories categories, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PreviousReapply, new[] { (byte)categories }, cancellationToken);

    public Task PreviousDismissAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PreviousDismiss, null, cancellationToken);

    /// <summary>
    /// VSH_MEMORY (revision 1.22): the VSH's free memory at qwark's latest reading and the lowest
    /// since the module started. Answered in every session state. A platform that cannot read it
    /// answers UNSUPPORTED and a module from before the op UNKNOWN_OP, both thrown as any other
    /// status is; a caller that asks only while <see cref="SessionInfo.VshMemory"/> is set meets
    /// neither. A reply shorter than 28 bytes throws <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<VshMemoryInfo> VshMemoryAsync(CancellationToken cancellationToken = default) =>
        VshMemoryInfo.Parse(await RequestAsync(Opcode.VshMemory, null, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// GAME_MODULE (revision 1.26): the running game's module and the memory gate in front of it.
    /// Answered in every session state. A module from before the op answers UNKNOWN_OP, thrown as
    /// any other status is; a caller that asks only while <see cref="SessionInfo.GameModulePending"/>
    /// holds never meets it. A reply shorter than 40 bytes throws <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<GameModuleInfo> GameModuleAsync(CancellationToken cancellationToken = default) =>
        GameModuleInfo.Parse(await RequestAsync(Opcode.GameModule, null, cancellationToken).ConfigureAwait(false));

    // ---------------------------------------------------------------- 5.2 telemetry

    public Task SubscribeAsync(ushort udpPort, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.Subscribe, Bytes(2, (scoped ref SpanWriter w) => w.WriteU16(udpPort)), cancellationToken);

    public Task UnsubscribeAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.Unsubscribe, null, cancellationToken);

    public async Task<TelemetryPacket> GetStateAsync(CancellationToken cancellationToken = default)
    {
        // The connection the request goes out on. A reply that comes back after it has gone is
        // still returned to the caller, who asked for it, but it is not the latest of anything.
        var connection = CurrentStream;
        var payload = await RequestAsync(Opcode.GetState, null, cancellationToken).ConfigureAwait(false);
        var packet = TelemetryPacket.Parse(payload);
        if (connection is not null && Adopt(packet, connection))
        {
            _telemetryViaTcp = true;
            TelemetryReceived?.Invoke(packet);
        }

        return packet;
    }

    /// <summary>
    /// How long UDP telemetry may be missing before the client asks for the snapshot over TCP.
    /// Long enough to ride out a burst of packets lost on WiFi, which at 400 ms flashed the
    /// fallback warning on and off; short enough that a PC behind a firewall has live state within
    /// two seconds of connecting.
    /// </summary>
    private const long UdpFallbackMs = 1500;

    /// <summary>
    /// Keeps the UI live when UDP telemetry isn't arriving. While the console's UDP packets are
    /// flowing this stays idle; once none has arrived for <see cref="UdpFallbackMs"/> (a firewall or
    /// NAT eating them) it pulls the same snapshot over TCP with GET_STATE at 10 Hz, so readouts,
    /// toggle state, the selected slot and the pad mask still update. GET_STATE returns the
    /// identical bytes as the UDP packet.
    /// <para>
    /// The wait is measured from the last UDP packet, not the last snapshot. Measured from the
    /// snapshot, every poll reset it, and a client that had fallen back polled once per wait
    /// rather than ten times a second.
    /// </para>
    /// </summary>
    private async Task StatePollLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                long udpAge = Environment.TickCount64 - Interlocked.Read(ref _lastUdpTicks);
                if (_transportUp && udpAge > UdpFallbackMs)
                {
                    try
                    {
                        await GetStateAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // A transport failure is handled by the receive loop; just back off here.
                    }

                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Torn down deliberately.
        }
    }

    // ---------------------------------------------------------------- 5.3 features

    public async Task<DescribeResult> DescribeAsync(CancellationToken cancellationToken = default) =>
        DescribeResult.Parse(await RequestAsync(Opcode.Describe, null, cancellationToken).ConfigureAwait(false));

    public Task FeatureSetAsync(byte id, uint value, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FeatureSet, Bytes(5, (scoped ref SpanWriter w) => { w.WriteU8(id); w.WriteU32(value); }), cancellationToken);

    public Task FeatureTriggerAsync(byte id, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FeatureTrigger, new[] { id }, cancellationToken);

    public Task FeatureSetAutoAsync(byte id, bool auto, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FeatureSetAuto, new[] { id, auto ? (byte)1 : (byte)0 }, cancellationToken);

    /// <summary>
    /// Revision 1.24, FEATURE_SET_AUTO on a COLOR: the console keeps <paramref name="value"/>, a
    /// FEATURE_SET value with its AUTO bit, and sets it again at every boot (PROTOCOL.md 5.3.5).
    /// </summary>
    public Task FeatureSetAutoAsync(byte id, bool auto, uint value, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FeatureSetAuto,
            Bytes(6, (scoped ref SpanWriter w) => { w.WriteU8(id); w.WriteU8(auto ? (byte)1 : (byte)0); w.WriteU32(value); }),
            cancellationToken);

    public async Task<string[]> FeatureOptionsAsync(byte id, CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.FeatureOptions, new[] { id }, cancellationToken).ConfigureAwait(false);
        return ParseNameList(payload);
    }

    /// <summary>
    /// SWITCH_PATCH, revision 1.17: the running game's code switches as words and single bytes for
    /// an RPCS3 patch, laid out as SAVEFILE_PATCH's reply. NOT_INGAME outside a game; UNSUPPORTED
    /// for a game that has none. A reply that stops short of either list throws
    /// <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<PatchReply> SwitchPatchAsync(CancellationToken cancellationToken = default) =>
        PatchReply.Parse(await RequestAsync(Opcode.SwitchPatch, null, cancellationToken).ConfigureAwait(false), "SWITCH_PATCH");

    // ---------------------------------------------------------------- 5.4 memory

    /// <summary>
    /// The most one read op may ask for: a reply is one frame, and revision 1.11 caps a frame at
    /// QWARK_MAX_PAYLOAD. Anything longer is several reads, which is the caller's business.
    /// </summary>
    public const int MaxReadLength = Frame.MaxPayload;

    /// <summary>The most one write op may carry: the same frame, less the four bytes of address or handle in front of the data.</summary>
    public const int MaxWriteLength = Frame.MaxPayload - 4;

    public Task<byte[]> MemReadAsync(uint address, uint length, CancellationToken cancellationToken = default)
    {
        if (length > MaxReadLength) throw new ArgumentOutOfRangeException(nameof(length), $"MEM_READ is capped at {MaxReadLength} bytes");
        return RequestAsync(Opcode.MemRead, Bytes(8, (scoped ref SpanWriter w) => { w.WriteU32(address); w.WriteU32(length); }), cancellationToken);
    }

    public Task MemWriteAsync(uint address, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length > MaxWriteLength) throw new ArgumentOutOfRangeException(nameof(data), $"MEM_WRITE is capped at {MaxWriteLength} bytes");
        var payload = new byte[4 + data.Length];
        var w = new SpanWriter(payload);
        w.WriteU32(address);
        w.WriteBytes(data.Span);
        return RequestAsync(Opcode.MemWrite, payload, cancellationToken);
    }

    public async Task<byte> WatchAddAsync(uint address, byte size, CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.WatchAdd, Bytes(5, (scoped ref SpanWriter w) => { w.WriteU32(address); w.WriteU8(size); }), cancellationToken).ConfigureAwait(false);
        return payload.Length > 0 ? payload[0] : throw new ProtocolException("WATCH_ADD returned no id");
    }

    public Task WatchRemoveAsync(byte id, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.WatchRemove, new[] { id }, cancellationToken);

    public async Task<WatchEntry[]> WatchListAsync(CancellationToken cancellationToken = default) =>
        WatchEntry.ParseList(await RequestAsync(Opcode.WatchList, null, cancellationToken).ConfigureAwait(false));

    public async Task<byte> FreezeAddAsync(uint address, byte size, ulong value, CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.FreezeAdd, Bytes(16, (scoped ref SpanWriter w) =>
        {
            w.WriteU32(address);
            w.WriteU8(size);
            w.WriteZeros(3);
            w.WriteU64(value);
        }), cancellationToken).ConfigureAwait(false);
        return payload.Length > 0 ? payload[0] : throw new ProtocolException("FREEZE_ADD returned no id");
    }

    public Task FreezeRemoveAsync(byte id, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FreezeRemove, new[] { id }, cancellationToken);

    public async Task<FreezeEntry[]> FreezeListAsync(CancellationToken cancellationToken = default) =>
        FreezeEntry.ParseList(await RequestAsync(Opcode.FreezeList, null, cancellationToken).ConfigureAwait(false));

    public Task PatchApplyAsync(IReadOnlyList<PatchWord> words, CancellationToken cancellationToken = default)
    {
        if (words.Count is 0 or > 64) throw new ArgumentOutOfRangeException(nameof(words), "a client patch is 1 to 64 words");
        return RequestAsync(Opcode.PatchApply, Bytes(4 + words.Count * 8, (scoped ref SpanWriter w) =>
        {
            w.WriteU16((ushort)words.Count);
            w.WriteU16(0);
            foreach (var word in words)
            {
                w.WriteU32(word.Address);
                w.WriteU32(word.Word);
            }
        }), cancellationToken);
    }

    public Task PatchRevertAsync(uint firstAddress, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PatchRevert, Bytes(4, (scoped ref SpanWriter w) => w.WriteU32(firstAddress)), cancellationToken);

    public async Task<PatchEntry[]> PatchListAsync(CancellationToken cancellationToken = default) =>
        PatchEntry.ParseList(await RequestAsync(Opcode.PatchList, null, cancellationToken).ConfigureAwait(false));

    public Task ClearClientAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ClearClient, null, cancellationToken);

    // ---------------------------------------------------------------- 5.5 positions and planets

    public const byte Selected = 0xFF;

    public Task PosSelectAsync(byte slot, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PosSelect, new[] { slot }, cancellationToken);

    public Task PosSaveAsync(byte slot = Selected, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PosSave, new[] { slot }, cancellationToken);

    public Task PosLoadAsync(byte slot = Selected, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PosLoad, new[] { slot }, cancellationToken);

    public async Task<PositionList> PosListAsync(CancellationToken cancellationToken = default) =>
        PositionList.Parse(await RequestAsync(Opcode.PosList, null, cancellationToken).ConfigureAwait(false));

    public Task PosClearAsync(byte slot, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PosClear, new[] { slot }, cancellationToken);

    /// <summary>The most a slot's blob may be, section 5.5: the contents are opaque and capped here.</summary>
    public const int MaxPositionBlob = 64;

    /// <summary>
    /// POS_EDIT, revision 1.13: the three coordinates of a slot that already holds a position, on
    /// the current planet, with the rest of its blob left exactly as it is. An empty slot is
    /// NOT_FOUND and a slot past the eighth is BAD_ARG; like POS_LIST it needs INGAME.
    /// </summary>
    public Task PosEditAsync(byte slot, float x, float y, float z, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PosEdit, Bytes(16, (scoped ref SpanWriter w) =>
        {
            w.WriteU8(slot);
            w.WriteZeros(3);
            w.WriteF32(x);
            w.WriteF32(y);
            w.WriteF32(z);
        }), cancellationToken);

    /// <summary>
    /// POS_STORE, revision 1.13: a whole blob into a slot, which is then filled. The console knows
    /// how long the running game's blob is and refuses any other length with BAD_ARG, so a caller
    /// sends what it has and reads the status rather than guessing at the game.
    /// </summary>
    public Task PosStoreAsync(byte slot, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default)
    {
        if (blob.Length is 0 or > MaxPositionBlob)
        {
            throw new ArgumentOutOfRangeException(nameof(blob), $"a position blob is 1 to {MaxPositionBlob} bytes");
        }

        var payload = new byte[4 + blob.Length];
        var w = new SpanWriter(payload);
        w.WriteU8(slot);
        w.WriteU8((byte)blob.Length);
        w.WriteZeros(2);
        w.WriteBytes(blob.Span);
        return RequestAsync(Opcode.PosStore, payload, cancellationToken);
    }

    /// <summary>
    /// PLANET_LIST: the names at their ids, and since build 53 the order a menu lists them in. An
    /// older module's reply, names alone, comes back in id order.
    /// </summary>
    /// <summary>
    /// ACTION_STATUS (qwark revision 1.34): the line to draw under <paramref name="id"/>'s button for
    /// <paramref name="word"/>, the word its status readout carried, worded by the module.
    /// </summary>
    public async Task<ActionStatusLine> ActionStatusAsync(byte id, uint word, CancellationToken cancellationToken = default)
    {
        var request = new byte[5];
        request[0] = id;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(1), word);
        return ActionStatusLine.Parse(await RequestAsync(Opcode.ActionStatus, request, cancellationToken).ConfigureAwait(false));
    }
    public async Task<PlanetList> PlanetListAsync(CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.PlanetList, null, cancellationToken).ConfigureAwait(false);
        return PlanetList.Parse(payload);
    }

    /// <summary>
    /// PLANET_SELECT: the planet and the reset flags the load-planet combo and a 0xFF load use.
    /// From qwark build 53 they are the running game's, and outside a game the last game's; the
    /// session reports them back the same way (PROTOCOL.md 5.5).
    /// </summary>
    public Task PlanetSelectAsync(byte planet, PlanetFlags flags, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PlanetSelect, new[] { planet, (byte)flags }, cancellationToken);

    /// <summary>PLANET_LOAD. <see cref="Selected"/> for either byte is the running game's selection.</summary>
    public Task PlanetLoadAsync(byte planet = Selected, byte flags = Selected, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.PlanetLoad, new[] { planet, flags }, cancellationToken);

    public Task DieAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.Die, null, cancellationToken);

    public async Task<MobyTableInfo> MobyTableAsync(CancellationToken cancellationToken = default) =>
        MobyTableInfo.Parse(await RequestAsync(Opcode.MobyTable, null, cancellationToken).ConfigureAwait(false));

    // ---------------------------------------------------------------- 5.6 unlocks and level flags

    public async Task<UnlockList> UnlockListAsync(CancellationToken cancellationToken = default) =>
        UnlockList.Parse(await RequestAsync(Opcode.UnlockList, null, cancellationToken).ConfigureAwait(false));

    public Task UnlockSetAsync(byte id, byte field, uint value, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.UnlockSet, Bytes(8, (scoped ref SpanWriter w) =>
        {
            w.WriteU8(id);
            w.WriteU8(field);
            w.WriteU16(0);
            w.WriteU32(value);
        }), cancellationToken);

    public async Task<byte[]> LevelFlagsGetAsync(byte planet, CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.LevelFlagsGet, new[] { planet }, cancellationToken).ConfigureAwait(false);
        return ParseLengthPrefixed(payload);
    }

    public Task LevelFlagsResetAsync(byte planet, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.LevelFlagsReset, new[] { planet }, cancellationToken);

    /// <summary>
    /// Writes one byte at <paramref name="offset"/> into the concatenated region LEVELFLAGS_GET
    /// returns for that planet. Payload is `u8 planet, u8 value, u16 offset`, section 5.6.
    /// </summary>
    public Task LevelFlagsSetAsync(byte planet, ushort offset, byte value, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.LevelFlagsSet, Bytes(4, (scoped ref SpanWriter w) =>
        {
            w.WriteU8(planet);
            w.WriteU8(value);
            w.WriteU16(offset);
        }), cancellationToken);

    /// <summary>
    /// LEVELFLAGS_BIT (revision 1.28): sets or clears one bit of the region LEVELFLAGS_GET
    /// returns, the console reading and writing its byte, so a bit the game set in the same byte
    /// since the last read is kept. Payload is `u8 planet, u8 on, u16 bit`.
    /// </summary>
    public Task LevelFlagsBitAsync(byte planet, ushort bit, bool on, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.LevelFlagsBit, Bytes(4, (scoped ref SpanWriter w) =>
        {
            w.WriteU8(planet);
            w.WriteU8(on ? (byte)1 : (byte)0);
            w.WriteU16(bit);
        }), cancellationToken);

    // ---------------------------------------------------------------- 5.7 mods

    public async Task<ModEntry[]> ModListAsync(CancellationToken cancellationToken = default) =>
        ModEntry.ParseList(await RequestAsync(Opcode.ModList, null, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// MOD_USB_LIST (revision 1.24): the mods on the console's USB drives. Ask it only while
    /// <see cref="SessionInfo.UsbMods"/> is set; an older module answers UNKNOWN_OP, and
    /// qwark-rpcs3 UNSUPPORTED.
    /// </summary>
    public async Task<UsbModEntry[]> ModUsbListAsync(CancellationToken cancellationToken = default) =>
        UsbModEntry.ParseList(await RequestAsync(Opcode.ModUsbList, null, cancellationToken).ConfigureAwait(false));

    public Task ModLoadAsync(string dirname, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ModLoad, DirName(dirname), cancellationToken);

    public Task ModUnloadAsync(string dirname, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ModUnload, DirName(dirname), cancellationToken);

    public Task ModSetAutoAsync(string dirname, bool auto, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ModSetAuto, Bytes(33, (scoped ref SpanWriter w) =>
        {
            w.WriteFixedString(dirname, 32);
            w.WriteU8(auto ? (byte)1 : (byte)0);
        }), cancellationToken);

    public Task ModRescanAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ModRescan, null, cancellationToken);

    public async Task<string> ModInfoAsync(string dirname, CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.ModInfo, DirName(dirname), cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(payload).TrimEnd('\0');
    }

    /// <summary>
    /// MOD_PATCH, revision 1.16: the mod at <paramref name="index"/> in MOD_LIST, parsed out of the
    /// console's copy, as words and single bytes for an RPCS3 patch. Its dependencies are not in
    /// it. Since build 52 (revision 1.19) the reply comes in pages (<see cref="PatchPage"/>): this
    /// reads page 0 and then every other page of the same mod, and hands back the one reply they
    /// make. NOT_FOUND for an index MOD_LIST does not have, IO_ERROR for a mod that does not parse
    /// or misses a .bin, UNSUPPORTED for a Lua mod, and FULL for one whose single bytes alone do
    /// not fit in one page (before build 52, for one too large for one reply).
    /// <para>
    /// A page whose page count or stamp is not page 0's means the mod changed on qwark-rpcs3 while
    /// the pages were being read, and so does BAD_ARG for a later page (the mod has fewer pages
    /// now): the read starts over once, and a second such read throws
    /// <see cref="ModPatchChangedException"/>. A reply that stops short of either list, or whose
    /// rows are not the ones its stamp is the CRC of, throws <see cref="ProtocolException"/>.
    /// </para>
    /// </summary>
    public async Task<PatchReply> ModPatchAsync(byte index, CancellationToken cancellationToken = default)
    {
        const int reads = 2;
        for (int read = 1; ; read++)
        {
            var pages = await ReadModPagesAsync(index, cancellationToken).ConfigureAwait(false);
            if (pages is not null) return PatchPage.Join(pages);

            if (read == reads)
            {
                throw new ModPatchChangedException(
                    $"MOD_PATCH changed between its pages on {reads} reads running: the mod changed on qwark while it was being read");
            }
        }
    }

    /// <summary>
    /// Page <paramref name="page"/> of MOD_PATCH for the mod at <paramref name="index"/>: one
    /// request, <c>u8 index, u8 pad, u16 page</c>. BAD_ARG for a page at or past the mod's page
    /// count. <see cref="ModPatchAsync"/> is what reads a whole mod.
    /// </summary>
    public async Task<PatchPage> ModPatchPageAsync(byte index, ushort page, CancellationToken cancellationToken = default)
    {
        var request = Bytes(4, (scoped ref SpanWriter w) =>
        {
            w.WriteU8(index);
            w.WriteZeros(1);
            w.WriteU16(page);
        });

        var payload = await RequestAsync(Opcode.ModPatch, request, cancellationToken).ConfigureAwait(false);
        return PatchPage.Parse(payload);
    }

    /// <summary>
    /// Every page of one read of a mod, or null when the pages do not agree: a page count or stamp
    /// that is not page 0's, or BAD_ARG for a page page 0 said the mod has.
    /// </summary>
    private async Task<List<PatchPage>?> ReadModPagesAsync(byte index, CancellationToken cancellationToken)
    {
        var first = await ModPatchPageAsync(index, 0, cancellationToken).ConfigureAwait(false);
        var pages = new List<PatchPage>(first.Pages) { first };

        for (int number = 1; number < first.Pages; number++)
        {
            PatchPage next;
            try
            {
                next = await ModPatchPageAsync(index, (ushort)number, cancellationToken).ConfigureAwait(false);
            }
            catch (QwarkStatusException ex) when (ex.Status == Status.BadArg)
            {
                return null;
            }

            if (next.Pages != first.Pages || next.Rows.Stamp != first.Rows.Stamp) return null;
            pages.Add(next);
        }

        return pages;
    }

    // ---------------------------------------------------------------- 5.8 files

    public async Task<uint> FileOpenAsync(string path, FileMode mode, CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.FileOpen, Path(path, (byte)mode), cancellationToken).ConfigureAwait(false);
        return ParseU32(payload);
    }

    public Task FileWriteAsync(uint handle, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length > MaxWriteLength) throw new ArgumentOutOfRangeException(nameof(data), $"FILE_WRITE is capped at {MaxWriteLength} bytes");
        var payload = new byte[4 + data.Length];
        var w = new SpanWriter(payload);
        w.WriteU32(handle);
        w.WriteBytes(data.Span);
        return RequestAsync(Opcode.FileWrite, payload, cancellationToken);
    }

    public Task<byte[]> FileReadAsync(uint handle, uint length, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FileRead, Bytes(8, (scoped ref SpanWriter w) => { w.WriteU32(handle); w.WriteU32(length); }), cancellationToken);

    public Task FileCloseAsync(uint handle, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FileClose, Bytes(4, (scoped ref SpanWriter w) => w.WriteU32(handle)), cancellationToken);

    public Task FileDeleteAsync(string path, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.FileDelete, Path(path), cancellationToken);

    public async Task<DirEntry[]> DirListAsync(string path, CancellationToken cancellationToken = default) =>
        DirEntry.ParseList(await RequestAsync(Opcode.DirList, Path(path), cancellationToken).ConfigureAwait(false));

    public Task DirCreateAsync(string path, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.DirCreate, Path(path), cancellationToken);

    public Task DirDeleteAsync(string path, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.DirDelete, Path(path), cancellationToken);

    /// <summary>
    /// FILE_RENAME, revision 1.10: <c>u16 from_len</c>, the old path, then the new one as the rest
    /// of the payload. The console refuses a destination that already exists, so a caller that
    /// means to replace a file deletes it first.
    /// </summary>
    public Task FileRenameAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        var fromBytes = Encoding.UTF8.GetBytes(from);
        var toBytes = Encoding.UTF8.GetBytes(to);
        if (fromBytes.Length == 0 || fromBytes.Length > 511) throw new ArgumentOutOfRangeException(nameof(from));
        if (toBytes.Length == 0 || toBytes.Length > 511) throw new ArgumentOutOfRangeException(nameof(to));

        var payload = new byte[2 + fromBytes.Length + toBytes.Length];
        var w = new SpanWriter(payload);
        w.WriteU16((ushort)fromBytes.Length);
        w.WriteBytes(fromBytes);
        w.WriteBytes(toBytes);
        return RequestAsync(Opcode.FileRename, payload, cancellationToken);
    }

    public async Task<uint> UserIdAsync(CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(Opcode.UserId, null, cancellationToken).ConfigureAwait(false);
        return ParseU32(payload);
    }

    /// <summary>
    /// The chunk both file helpers use. Revision 1.11 caps FILE_READ and FILE_WRITE at one frame,
    /// so this is a round number comfortably inside <see cref="MaxWriteLength"/>: a transfer is
    /// more round trips than it was, and nothing else about it changes.
    /// </summary>
    public const int FileChunkSize = 16000;

    /// <summary>
    /// FILE_OPEN read, FILE_READ in <see cref="FileChunkSize"/> chunks until a short read says end
    /// of file, FILE_CLOSE. <paramref name="progress"/> is told the running byte count after every
    /// chunk.
    /// </summary>
    public async Task<byte[]> ReadFileAsync(
        string path,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        uint handle = await FileOpenAsync(path, FileMode.Read, cancellationToken).ConfigureAwait(false);
        try
        {
            using var buffer = new MemoryStream();
            while (true)
            {
                var chunk = await FileReadAsync(handle, FileChunkSize, cancellationToken).ConfigureAwait(false);
                if (chunk.Length > 0) buffer.Write(chunk, 0, chunk.Length);
                progress?.Report(buffer.Length);

                // A read shorter than what was asked for is end of file, section 5.8.
                if (chunk.Length < FileChunkSize) break;
            }

            return buffer.ToArray();
        }
        finally
        {
            // The handle must go back even when the read failed, so this one never carries the
            // caller's token: a cancelled read would otherwise leak the console-side handle.
            await FileCloseAsync(handle, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>FILE_OPEN write-truncate, FILE_WRITE in <see cref="FileChunkSize"/> chunks, FILE_CLOSE.</summary>
    public async Task WriteFileAsync(
        string path,
        ReadOnlyMemory<byte> data,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        uint handle = await FileOpenAsync(path, FileMode.WriteTruncate, cancellationToken).ConfigureAwait(false);
        try
        {
            for (int offset = 0; offset < data.Length; offset += FileChunkSize)
            {
                int length = Math.Min(FileChunkSize, data.Length - offset);
                await FileWriteAsync(handle, data.Slice(offset, length), cancellationToken).ConfigureAwait(false);
                progress?.Report(offset + length);
            }

            if (data.Length == 0) progress?.Report(0);
        }
        finally
        {
            await FileCloseAsync(handle, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- 5.12 save files

    /// <summary>
    /// The chunk the savefile helpers move. SAVEFILE_READ and SAVEFILE_WRITE are capped by the
    /// same frame the file ops are, so this is the same round number <see cref="FileChunkSize"/>
    /// is: a megabyte of save is a few dozen more round trips and nothing else.
    /// </summary>
    public const int SaveFileChunkSize = 16000;

    /// <summary>
    /// SAVEFILE_INFO, revision 1.9. Answers NOT_INGAME outside a game; a game qwark simply has no
    /// helper for is an OK answer with <see cref="SaveFileInfo.Supported"/> false.
    /// <para>
    /// Where code cannot be patched (RPCS3) a module before revision 1.15 answered UNSUPPORTED.
    /// Since then it answers OK there too, and <see cref="SaveFileInfo.Installed"/> says whether the
    /// RPCS3 patch put qwark's own helper into the game at this boot, byte for byte: with it every
    /// savefile op works as on a console, and without it the ones that need the helper answer
    /// UNSUPPORTED.
    /// </para>
    /// </summary>
    public async Task<SaveFileInfo> SaveFileInfoAsync(CancellationToken cancellationToken = default) =>
        SaveFileInfo.Parse(await RequestAsync(Opcode.SaveFileInfo, null, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// SAVEFILE_PATCH, revision 1.15: the running game's savefile helper as words and single bytes
    /// for an RPCS3 patch. NOT_INGAME outside a game; UNSUPPORTED when the game has no helper or it
    /// is switched off. A reply that stops short of either list throws <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<PatchReply> SaveFilePatchAsync(CancellationToken cancellationToken = default) =>
        PatchReply.Parse(await RequestAsync(Opcode.SaveFilePatch, null, cancellationToken).ConfigureAwait(false));

    public Task<byte[]> SaveFileReadAsync(uint offset, uint length, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.SaveFileRead,
            Bytes(8, (scoped ref SpanWriter w) => { w.WriteU32(offset); w.WriteU32(length); }),
            cancellationToken);

    public Task SaveFileWriteAsync(uint offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length == 0 || data.Length > SaveFileChunkSize)
        {
            throw new ArgumentOutOfRangeException(nameof(data),
                $"SAVEFILE_WRITE takes 1 to {SaveFileChunkSize} bytes");
        }

        var payload = new byte[4 + data.Length];
        var w = new SpanWriter(payload);
        w.WriteU32(offset);
        w.WriteBytes(data.Span);
        return RequestAsync(Opcode.SaveFileWrite, payload, cancellationToken);
    }

    /// <summary>
    /// Reads the whole aside buffer in <see cref="SaveFileChunkSize"/> chunks. <paramref name="size"/> comes from
    /// SAVEFILE_INFO; the console trims the last chunk itself, so the loop asks for a round
    /// chunk every time and stops when it has the lot.
    /// <para>
    /// Every chunk is awaited before the next is asked for, and a reply that is empty or longer
    /// than what was asked for throws rather than being pieced into the buffer: the caller gets
    /// all of the save or an exception, never a partly filled array.
    /// </para>
    /// </summary>
    public async Task<byte[]> SaveFileDownloadAsync(
        uint size,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var buffer = new byte[size];
        uint offset = 0;

        while (offset < size)
        {
            uint want = Math.Min((uint)SaveFileChunkSize, size - offset);
            var chunk = await SaveFileReadAsync(offset, want, cancellationToken).ConfigureAwait(false);
            if (chunk.Length == 0)
            {
                throw new ProtocolException($"SAVEFILE_READ returned nothing at offset {offset}");
            }

            if (chunk.Length > want)
            {
                throw new ProtocolException(
                    $"SAVEFILE_READ returned {chunk.Length} bytes at offset {offset}, {want} were asked for");
            }

            chunk.CopyTo(buffer, (int)offset);
            offset += (uint)chunk.Length;
            progress?.Report(offset);
        }

        return buffer;
    }

    /// <summary>
    /// Writes a whole save into the aside buffer in <see cref="SaveFileChunkSize"/> chunks, from offset 0, strictly in
    /// order: each write is answered before the next one is sent, so the console's buffer is
    /// filled front to back and the caller knows the whole of it is there when this returns.
    /// </summary>
    public async Task SaveFileUploadAsync(
        ReadOnlyMemory<byte> data,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        for (int offset = 0; offset < data.Length; offset += SaveFileChunkSize)
        {
            int length = Math.Min(SaveFileChunkSize, data.Length - offset);
            await SaveFileWriteAsync((uint)offset, data.Slice(offset, length), cancellationToken)
                .ConfigureAwait(false);
            progress?.Report(offset + length);
        }
    }

    // ------------------------------------------- 5.13 the library on the console

    /// <summary>
    /// Where the console keeps its savefile library. The client builds these paths itself for
    /// FILE_OPEN, FILE_DELETE and FILE_RENAME; the layout is section 5.13's, not a guess.
    /// </summary>
    public const string SaveFileConsoleRoot = "/dev_hdd0/qwark/savefiles";

    /// <summary>The suffix the console keeps a file's CRC32 in, beside the file.</summary>
    public const string SaveFileSumExtension = ".sum";

    public static string SaveFileConsoleFolder(string titleId, string category) =>
        $"{SaveFileConsoleRoot}/{titleId}/{category}";

    public static string SaveFileConsolePath(string titleId, string category, string name) =>
        $"{SaveFileConsoleFolder(titleId, category)}/{name}";

    /// <summary>SAVEFILE_CATEGORIES: the folders under the running game's title.</summary>
    public async Task<string[]> SaveFileCategoriesAsync(CancellationToken cancellationToken = default) =>
        ParseFixedStringList(
            await RequestAsync(Opcode.SaveFileCategories, null, cancellationToken).ConfigureAwait(false),
            ConsoleSaveFile.NameLength);

    /// <summary>SAVEFILE_LIST: every <c>.sav</c> in a category, with its size and its CRC32.</summary>
    public async Task<ConsoleSaveFile[]> SaveFileListAsync(string category, CancellationToken cancellationToken = default) =>
        ConsoleSaveFile.ParseList(
            await RequestAsync(Opcode.SaveFileList, FixedName(category), cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// SAVEFILE_STORE: the console raises the set-aside itself, waits for the helper and copies
    /// the aside buffer into its own file. Poll SAVEFILE_INFO for the progress and the outcome.
    /// </summary>
    public Task SaveFileStoreAsync(string category, string name, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.SaveFileStore, FixedPair(category, name), cancellationToken);

    /// <summary>
    /// SAVEFILE_RESTORE: the console copies its own file into the aside buffer and only then asks
    /// the game to take it. Poll SAVEFILE_INFO the same way.
    /// </summary>
    public Task SaveFileRestoreAsync(string category, string name, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.SaveFileRestore, FixedPair(category, name), cancellationToken);

    public Task SaveFileCategoryAsync(SaveFileCategoryOp op, string name, CancellationToken cancellationToken = default)
    {
        var payload = new byte[1 + ConsoleSaveFile.NameLength];
        var w = new SpanWriter(payload);
        w.WriteU8((byte)op);
        w.WriteFixedString(name, ConsoleSaveFile.NameLength);
        return RequestAsync(Opcode.SaveFileCategory, payload, cancellationToken);
    }

    private static byte[] FixedName(string name) =>
        Bytes(ConsoleSaveFile.NameLength,
            (scoped ref SpanWriter w) => w.WriteFixedString(name, ConsoleSaveFile.NameLength));

    private static byte[] FixedPair(string first, string second) =>
        Bytes(2 * ConsoleSaveFile.NameLength, (scoped ref SpanWriter w) =>
        {
            w.WriteFixedString(first, ConsoleSaveFile.NameLength);
            w.WriteFixedString(second, ConsoleSaveFile.NameLength);
        });

    /// <summary>A <c>u8 n</c> followed by n fixed-width names, the shape half of section 5 uses.</summary>
    private static string[] ParseFixedStringList(ReadOnlySpan<byte> payload, int width)
    {
        if (payload.Length < 1) return Array.Empty<string>();

        int count = payload[0];
        var names = new List<string>(count);
        var r = new SpanReader(payload[1..]);
        for (int i = 0; i < count && payload.Length >= 1 + (i + 1) * width; i++)
        {
            names.Add(r.ReadFixedString(width));
        }

        return names.ToArray();
    }

    // ---------------------------------------------------------------- 5.9 combos

    public Task ComboSetAsync(ComboAction action, uint mask, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ComboSet, Bytes(8, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)action);
            w.WriteZeros(3);
            w.WriteU32(mask);
        }), cancellationToken);

    public async Task<ComboEntry[]> ComboListAsync(CancellationToken cancellationToken = default) =>
        ComboEntry.ParseList(await RequestAsync(Opcode.ComboList, null, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// COMBO_SUSPEND, revision 1.8: holds every combo the console has off, or hands them back.
    /// Capture reads the pad out of telemetry, and the console is watching that same pad, so
    /// without the hold the buttons being recorded also fire whatever is already stored there.
    /// <para>
    /// The console expires a hold on its own two minutes after it was set, so a client that dies
    /// mid-capture cannot leave the combos off; the panel still sends the 0 when it is done.
    /// </para>
    /// </summary>
    public Task ComboSuspendAsync(bool suspend, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ComboSuspend, Bytes(1, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)(suspend ? 1 : 0));
        }), cancellationToken);

    /// <summary>
    /// COMBO_ENABLE, revision 1.12: the console's own switch over every combo it holds. Off keeps
    /// them all from firing until a later on, and it is kept in the console's config, so it
    /// outlives this client and the console's next boot. <see cref="SessionInfo.CombosOff"/> is
    /// where its state comes back, on HELLO, on GET_STATE and on every telemetry packet.
    /// <para>
    /// Nothing to do with <see cref="ComboSuspendAsync"/>, which is the capture's own hold: that
    /// one expires by itself and the switch does not.
    /// </para>
    /// </summary>
    public Task ComboEnableAsync(bool on, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ComboEnable, Bytes(1, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)(on ? 1 : 0));
        }), cancellationToken);

    // ---------------------------------------------------------------- 5.10 config

    /// <summary>
    /// MENU_HELP, revision 1.23: whether the console menu's Trainer row replaces the game's Help
    /// row in its pause menu. Kept in the console's config like the combo switch, and read back
    /// from <see cref="SessionInfo.MenuHelpOff"/>. The console swaps the row at once in ordinary
    /// play, or once the pause menu has closed.
    /// </summary>
    public Task MenuHelpAsync(bool on, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.MenuHelp, Bytes(1, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)(on ? 1 : 0));
        }), cancellationToken);

    /// <summary>
    /// RUN_WARN, qwark revision 1.30: whether the console warns as a run starts with cheats on or
    /// mods that are not run-legal. Kept in the console's config (<c>run.warnings</c>, per user like
    /// MENU_HELP's) and read back from <see cref="SessionInfo.RunWarningsOff"/>. Send it only while
    /// <see cref="SessionInfo.HasRunWarnings"/> is set: an older module answers UNKNOWN_OP.
    /// </summary>
    public Task RunWarnAsync(bool on, CancellationToken cancellationToken = default) =>
        RunWarnAsync(on ? RunWarningMode.ModsAndCheats : RunWarningMode.Off, cancellationToken);

    /// <summary>
    /// RUN_WARN with one of its three values (qwark revision 1.33): off, mods and cheats, or cheats
    /// only. Cheats only only while <see cref="SessionInfo.HasSettings133"/> is set: an older module
    /// answers it BAD_ARG.
    /// </summary>
    public Task RunWarnAsync(RunWarningMode mode, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.RunWarn, Bytes(1, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)mode);
        }), cancellationToken);

    /// <summary>
    /// REBOOT_APPLY, qwark revision 1.33: writes the console's Apply toggles on game reboot
    /// (<c>reboot.apply</c>, per user). Send it only while <see cref="SessionInfo.HasSettings133"/> is set.
    /// </summary>
    public Task RebootApplyAsync(RebootApplyMode mode, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.RebootApply, Bytes(1, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)mode);
        }), cancellationToken);

    /// <summary>
    /// REBOOT_APPLY with no byte: the console's <c>reboot.apply</c> as it reads it, which no
    /// SessionInfo bit carries; a number qwark does not know reads as Ask, as the console reads it.
    /// A reply with no byte throws <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<RebootApplyMode> RebootApplyReadAsync(CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(Opcode.RebootApply, null, cancellationToken).ConfigureAwait(false);
        if (reply.Length < 1) throw new ProtocolException("REBOOT_APPLY's read answered no byte");
        return reply[0] switch
        {
            0 => RebootApplyMode.Always,
            2 => RebootApplyMode.Never,
            _ => RebootApplyMode.Ask,
        };
    }

    /// <summary>
    /// VSH_PAD, qwark revision 1.37: writes the console's Show XMB inputs (<c>vshpad.enabled</c>,
    /// console-wide). Send it only while <see cref="SessionInfo.HasVshPad"/> is set.
    /// </summary>
    public Task VshPadAsync(bool on, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.VshPad, Bytes(1, (scoped ref SpanWriter w) =>
        {
            w.WriteU8(on ? (byte)1 : (byte)0);
        }), cancellationToken);

    /// <summary>
    /// VSH_PAD with no byte: the console's Show XMB inputs as it reads it, which no SessionInfo bit
    /// carries. A reply with no byte throws <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<bool> VshPadReadAsync(CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(Opcode.VshPad, null, cancellationToken).ConfigureAwait(false);
        if (reply.Length < 1) throw new ProtocolException("VSH_PAD's read answered no byte");
        return reply[0] != 0;
    }

    /// <summary>
    /// TELEMETRY_RATE, qwark revision 1.32: how often the console sends telemetry, 30, 60 or 120 Hz,
    /// or 15 Hz from build 62 (<see cref="SessionInfo.ModuleTakesTelemetryRate"/>).
    /// Console-wide (<c>telemetry.hz</c>), so every client connected gets the new rate, and read back
    /// from <see cref="SessionInfo.TelemetryHz"/>. Send it only while
    /// <see cref="SessionInfo.HasTelemetryRate"/> is set: an older module answers UNKNOWN_OP. Any
    /// other rate is the console's to refuse (BAD_ARG), so it is sent as it is.
    /// </summary>
    public Task TelemetryRateAsync(int hz, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.TelemetryRate, Bytes(1, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)Math.Clamp(hz, 0, 255));
        }), cancellationToken);

    /// <summary>
    /// PROFILE_INFO, revision 1.24 (build 56): who is signed in on the console and whose per-user
    /// settings are in use. Answered in every session state. Send it only while
    /// <see cref="SessionInfo.ProfilesSupported"/> is set: a module before the revision answers
    /// UNKNOWN_OP. A reply shorter than 64 bytes throws <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<ProfileInfo> ProfileInfoAsync(CancellationToken cancellationToken = default) =>
        ProfileInfo.Parse(await RequestAsync(Opcode.ProfileInfo, null, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// PROFILE_ENABLE, revision 1.24: turns the console-wide per-user settings switch on or off,
    /// and with <paramref name="setup"/> sets up the signed-in user's profile if it has never been
    /// set up (a profile that exists is never overwritten). Takes effect at once; the answer comes
    /// back in SessionInfo byte 29 and a move of <see cref="SessionInfo.ProfileSeq"/>.
    /// </summary>
    public Task ProfileEnableAsync(bool on, ProfileSetup setup, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ProfileEnable, Bytes(2, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)(on ? 1 : 0));
            w.WriteU8((byte)setup);
        }), cancellationToken);

    /// <summary>
    /// COMBO_OVERRIDE with <c>set</c> 1, revision 1.24: <paramref name="mask"/> (0 allowed, the
    /// combo off for this user) becomes the active profile's override of <paramref name="action"/>,
    /// which wins over the shared mask for that combo alone. NOT_FOUND when no profile is active.
    /// COMBO_SET goes on writing the shared mask.
    /// </summary>
    public Task ComboOverrideAsync(ComboAction action, uint mask, CancellationToken cancellationToken = default) =>
        ComboOverrideRequestAsync(action, set: true, mask, cancellationToken);

    /// <summary>
    /// COMBO_OVERRIDE with <c>set</c> 0: the active profile's override of <paramref name="action"/>
    /// goes, and the shared mask is in force again. Removing one that is not there is OK.
    /// </summary>
    public Task ComboOverrideClearAsync(ComboAction action, CancellationToken cancellationToken = default) =>
        ComboOverrideRequestAsync(action, set: false, 0, cancellationToken);

    private Task ComboOverrideRequestAsync(ComboAction action, bool set, uint mask, CancellationToken cancellationToken) =>
        RequestAsync(Opcode.ComboOverride, Bytes(8, (scoped ref SpanWriter w) =>
        {
            w.WriteU8((byte)action);
            w.WriteU8((byte)(set ? 1 : 0));
            w.WriteZeros(2);
            w.WriteU32(mask);
        }), cancellationToken);

    public Task ConfigReloadAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ConfigReload, null, cancellationToken);

    public Task ConfigSaveAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ConfigSave, null, cancellationToken);

    // ---------------------------------------------------------------- 5.14 manip categories

    /// <summary>
    /// MANIP_LIST, revision 1.21: the running game's category types, the selection, the two options
    /// and the last event. UNSUPPORTED for a game with no groups and outside a game. A reply that
    /// stops short of its own counts throws <see cref="ProtocolException"/>.
    /// </summary>
    public async Task<ManipList> ManipListAsync(CancellationToken cancellationToken = default) =>
        ManipList.Parse(await RequestAsync(Opcode.ManipList, null, cancellationToken).ConfigureAwait(false));

    /// <summary>MANIP_SELECT: <paramref name="group"/> is a MANIP_LIST id, or <see cref="ManipList.None"/>.</summary>
    public Task ManipSelectAsync(byte group, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ManipSelect, new[] { group }, cancellationToken);

    /// <summary>MANIP_OPTIONS: both options every time, as the console keeps them.</summary>
    public Task ManipOptionsAsync(bool autoReset, bool remember, CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ManipOptions, new[] { autoReset ? (byte)1 : (byte)0, remember ? (byte)1 : (byte)0 },
            cancellationToken);

    /// <summary>
    /// MANIP_APPLY: the selected group's setup and per-run writes, now. A refusal of the
    /// challenge-mode check is BUSY, and the event MANIP_LIST reports next says which one it was.
    /// </summary>
    public Task ManipApplyAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(Opcode.ManipApply, null, cancellationToken);

    // ---------------------------------------------------------------- 5.15 Lua

    /// <summary>
    /// LUA_EXEC, revision 1.27: runs <paramref name="source"/> (Lua 5.0, 1..8192 bytes) in the game's
    /// lua_State between two gameplay frames, and answers when the game has, at most about 1.6 s
    /// later. A frame status other than OK (NOT_INGAME, UNSUPPORTED, NOT_FOUND, BUSY, BAD_ARG,
    /// IO_ERROR) is thrown as <see cref="QwarkStatusException"/>; a chunk that failed or never ran
    /// comes back OK with its <see cref="LuaExecResult.Status"/>. On a console the first one of a
    /// boot writes the helper into the game, so only a user's action may send it.
    /// </summary>
    public async Task<LuaExecResult> LuaExecAsync(string source, CancellationToken cancellationToken = default) =>
        LuaExecResult.Parse(await RequestAsync(Opcode.LuaExec, LuaExecRequest.Encode(source), cancellationToken)
            .ConfigureAwait(false));

    /// <summary>
    /// LUA_STATUS, revision 1.27: where the Lua helper stands and the game's last script error.
    /// NOT_INGAME outside a game and UNSUPPORTED for a game with no Lua, both thrown.
    /// </summary>
    public async Task<LuaStatusInfo> LuaStatusAsync(CancellationToken cancellationToken = default) =>
        LuaStatusInfo.Parse(await RequestAsync(Opcode.LuaStatus, null, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// LUA_PATCH, revision 1.27: the Lua helper as words for an RPCS3 patch, laid out as
    /// SAVEFILE_PATCH's reply. Emulator builds only; the PS3 module answers UNSUPPORTED.
    /// <para>
    /// Since qwark revision 1.36 (module build 61) the reply comes in pages, as MOD_PATCH's
    /// (<see cref="PatchPage"/>), because the helper grew past one frame's 2,046 rows: this reads page
    /// 0 and then every other page, and hands back the one reply they make, its stamp checked. A
    /// qwark-rpcs3 from before the pages ignores the page asked for and answers the whole helper with
    /// 0 pages, read as 1. Pages that disagree on their count or stamp (the module was replaced
    /// between two reads) throw <see cref="ProtocolException"/>.
    /// </para>
    /// </summary>
    public async Task<PatchReply> LuaPatchAsync(CancellationToken cancellationToken = default)
    {
        var first = await LuaPatchPageAsync(0, cancellationToken).ConfigureAwait(false);
        var pages = new List<PatchPage>(first.Pages) { first };

        for (int number = 1; number < first.Pages; number++)
        {
            var next = await LuaPatchPageAsync((ushort)number, cancellationToken).ConfigureAwait(false);
            if (next.Pages != first.Pages || next.Rows.Stamp != first.Rows.Stamp)
            {
                throw new ProtocolException(
                    $"LUA_PATCH page {number} names {next.Pages} pages and stamp 0x{next.Rows.Stamp:X8}, page 0 {first.Pages} and 0x{first.Rows.Stamp:X8}");
            }

            pages.Add(next);
        }

        return PatchPage.Join(pages, "LUA_PATCH");
    }

    /// <summary>
    /// Page <paramref name="page"/> of LUA_PATCH (qwark revision 1.36): one request, <c>u16 page</c>.
    /// BAD_ARG for a page at or past the count. <see cref="LuaPatchAsync"/> is what reads the whole helper.
    /// </summary>
    public async Task<PatchPage> LuaPatchPageAsync(ushort page, CancellationToken cancellationToken = default)
    {
        var request = Bytes(2, (scoped ref SpanWriter w) => w.WriteU16(page));
        var payload = await RequestAsync(Opcode.LuaPatch, request, cancellationToken).ConfigureAwait(false);
        return PatchPage.Parse(payload, "LUA_PATCH");
    }

    // ---------------------------------------------------------------- 5.11 autosplitting

    /// <summary>
    /// AUTOSPLIT_EVENTS: every event the console has emitted with a sequence number above
    /// <paramref name="sinceSeq"/>, oldest first, at most 64. Zero asks for whatever the ring holds.
    /// </summary>
    public async Task<AutosplitEventsReply> AutosplitEventsAsync(
        uint sinceSeq,
        CancellationToken cancellationToken = default)
    {
        var payload = await RequestAsync(
            Opcode.AutosplitEvents,
            Bytes(4, (scoped ref SpanWriter w) => w.WriteU32(sinceSeq)),
            cancellationToken).ConfigureAwait(false);
        return AutosplitEventsReply.Parse(payload);
    }

    /// <summary>
    /// AUTOSPLIT_DESCRIBE: what the running game's reason codes mean and which of them are on by
    /// default. UNSUPPORTED when the game has no watcher, which the caller reads as "no rows".
    /// </summary>
    public async Task<AutosplitEventDesc[]> AutosplitDescribeAsync(CancellationToken cancellationToken = default) =>
        AutosplitEventDesc.ParseList(
            await RequestAsync(Opcode.AutosplitDescribe, null, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// AUTOSPLIT_EVENTS is a bulk op, and section 1.1 has qwark answer BUSY to every one of those
    /// while a game is starting or ending. Nothing is lost by waiting: the console keeps the events
    /// in its ring, so a read held back here is asked for again, from the same sequence number, on
    /// the first poll after the session is INGAME.
    /// <para>
    /// A title the module has no game for is INGAME and has no watcher behind it, so the op answers
    /// UNSUPPORTED: there is nothing to prime a baseline from and nothing to poll for.
    /// </para>
    /// </summary>
    private bool AutosplitReadable => _latestSession is { State: SessionState.Ingame, IsUnknownGame: false };

    /// <summary>
    /// Reads the ring once on connect and records where the console has got to without raising
    /// anything: the events in it belong to a run this client was not watching.
    /// </summary>
    private async Task PrimeAutosplitAsync(CancellationToken token)
    {
        // Unprimed is the safe state: every push is dropped until there is a baseline, and the poll
        // loop primes as soon as the console will answer.
        if (!AutosplitReadable) return;

        try
        {
            var reply = await AutosplitEventsAsync(0, token).ConfigureAwait(false);
            Volatile.Write(ref _lastAutosplitSeq, reply.HighestSeq);
            _autosplitPrimed = true;
        }
        catch (QwarkStatusException ex) when (ex.Status == Status.Busy)
        {
            // The session moved between the check above and the request. Still no baseline, so
            // still not primed: the poll asks again.
        }
        catch (QwarkStatusException ex)
        {
            // A module from before revision 1.4 knows neither the op nor the push, so stop asking.
            if (ex.Status == Status.UnknownOp) _autosplitAvailable = false;
            _autosplitPrimed = true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
        {
            // The connection is in trouble; the poll loop primes again once it settles.
        }
    }

    /// <summary>
    /// Raises one pushed event, or (with null) whatever a poll turns up. A pushed sequence number
    /// more than one past the last one seen means a datagram was lost, so the missing events are
    /// fetched over TCP and raised first: subscribers always see the run in order.
    /// </summary>
    private async Task DeliverAutosplitAsync(AutosplitEvent? pushed, CancellationToken token)
    {
        // Without a baseline a push cannot be told from an old event; the prime and poll cover it.
        if (pushed is not null && !_autosplitPrimed) return;

        await _autosplitGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (pushed is not { } ev)
            {
                await FetchAutosplitAsync(token).ConfigureAwait(false);
                return;
            }

            uint last = Volatile.Read(ref _lastAutosplitSeq);
            if (ev.Seq <= last) return;   // one of the three copies of a push already handled

            // Hold the push back when the fetch that should precede it failed, rather than
            // delivering it out of order: the next poll replays the whole gap in sequence.
            if (ev.Seq > last + 1 && !await FetchAutosplitAsync(token).ConfigureAwait(false)) return;

            RaiseAutosplit(ev);
        }
        finally
        {
            _autosplitGate.Release();
        }
    }

    /// <summary>
    /// Asks for everything past the last sequence number seen and raises it in order. False when
    /// the request failed, which is not fatal: the next poll asks again from the same point.
    /// Callers hold <see cref="_autosplitGate"/>.
    /// </summary>
    private async Task<bool> FetchAutosplitAsync(CancellationToken token)
    {
        // The one place this op is sent from a running connection, and so the one place the launch
        // rule has to hold: a push that needed this to fill a gap is held back with it, in order.
        if (!AutosplitReadable) return false;

        try
        {
            var reply = await AutosplitEventsAsync(Volatile.Read(ref _lastAutosplitSeq), token).ConfigureAwait(false);
            foreach (var ev in reply.Events) RaiseAutosplit(ev);

            // latest_seq also accounts for events the ring dropped before this client asked.
            if (reply.LatestSeq > Volatile.Read(ref _lastAutosplitSeq))
            {
                Volatile.Write(ref _lastAutosplitSeq, reply.LatestSeq);
            }

            return true;
        }
        catch (QwarkStatusException ex)
        {
            if (ex.Status == Status.UnknownOp) _autosplitAvailable = false;
            return false;
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException
                                       or InvalidOperationException or ProtocolException)
        {
            return false;
        }
    }

    private void RaiseAutosplit(AutosplitEvent ev)
    {
        if (ev.Seq <= Volatile.Read(ref _lastAutosplitSeq)) return;

        Volatile.Write(ref _lastAutosplitSeq, ev.Seq);

        try
        {
            AutosplitEventReceived?.Invoke(ev);
        }
        catch (Exception)
        {
            // A subscriber that throws is its own problem: this runs on the telemetry receive
            // loop, and losing that would take the whole connection's live state with it.
        }
    }

    /// <summary>
    /// The backstop for a lost push. A few ms of latency is fine here: the datagram is what makes
    /// a split prompt, and this only exists so a blocked or dropped one still lands. It runs at
    /// 10 Hz when telemetry is already falling back to TCP, because that says UDP is not arriving.
    /// </summary>
    private async Task AutosplitPollLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_telemetryViaTcp ? 100 : 1000, token).ConfigureAwait(false);

                // No subscriber means nothing is watching a run, and polling a console once a
                // second for events nobody reads would also keep an otherwise idle connection
                // from ever reaching the heartbeat.
                if (!AutosplitSafetyPoll || AutosplitEventReceived is null) continue;
                if (!_transportUp || !_autosplitAvailable) continue;
                if (!AutosplitReadable) continue;

                if (!_autosplitPrimed)
                {
                    await PrimeAutosplitAsync(token).ConfigureAwait(false);
                    continue;
                }

                await DeliverAutosplitAsync(null, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Torn down deliberately.
        }
        catch (ObjectDisposedException)
        {
            // Torn down deliberately.
        }
    }

    // ---------------------------------------------------------------- disposal

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wantConnection = false;
        StopReconnectLoop();
        TeardownAsync(null, raiseEvent: false).GetAwaiter().GetResult();
        _sendLock.Dispose();
        _autosplitGate.Dispose();
    }
}
