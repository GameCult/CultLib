using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Logging;
using Isopoh.Cryptography.Argon2;
using MessagePack;
using R3;

namespace GameCult.Networking
{
    /// <summary>
    /// Hosts the server-side authentication, session, and message dispatch pipeline.
    /// </summary>
    public class Server : ICultNetSchemaServer, ICultNetSchemaServerPeerLifecycle, ICultNetSchemaServerLogger, IDisposable
    {
        private const string UsernamePattern = @"^[A-Za-z0-9]+(?:[ _-][A-Za-z0-9]+)*$";
        private const int DefaultPort = 3075;
        private const uint DefaultConnectionId = 0x43554c54;
        private const int DefaultMaxFragmentBytes = 1024;
        private const int DefaultMaxPendingReliablePackets = 256;
        private const int DefaultMaxFragmentsPerSet = 4096;
        private const int DefaultMaxPeers = 1024;
        private const long DefaultPeerTimeoutMs = 30_000;
        private const long DefaultResendDelayMs = 25;
        private static readonly byte[] SessionExpiredReason = Encoding.UTF8.GetBytes("session expired");
        private static readonly byte[] ServerStoppedReason = Encoding.UTF8.GetBytes("server stopped");
        private const int MinPasswordLength = 8;
        private const int MaxPasswordLength = 1024;
        private const int MaxEmailLength = 320;
        private const int MaxUsernameLength = 128;
        private const int MaxTrackedRateLimitIps = 16_384;
        private const float SessionTimeoutSeconds = 1800; // 30 minutes
        private const float SessionRefreshThresholdSeconds = 300; // 5 minutes
        private const int MaxConnectionAttemptsPerMinute = 30;
        private const int MaxLoginAttemptsPerMinute = 5;
        private const int MaxPendingDispatchPerPeer = 64;
        private const int PasswordHashMemoryCost = 16384;
        private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan UnverifiedPeerTimeout = TimeSpan.FromSeconds(60);
        private static readonly Stopwatch MonotonicClock = Stopwatch.StartNew();
        private static readonly string DummyArgon2Hash = Argon2.Hash("cultnet-dummy-timing-guard-password", memoryCost: PasswordHashMemoryCost);

        private readonly object _lifecycleGate = new();
        private readonly ConcurrentDictionary<Type, Delegate> _messageDelegates = new();
        private readonly ConcurrentDictionary<Type, Delegate> _legacyServerPeerMessageDelegates = new();
        private readonly ConcurrentDictionary<Type, Delegate> _cultNetServerPeerMessageDelegates = new();
        private readonly ConcurrentDictionary<Delegate, Delegate> _cultNetSchemaPeerAdapters = new();
        private readonly ConcurrentDictionary<long, User> _users = new();
        private readonly System.Threading.SemaphoreSlim[] _playerSessionGates = Enumerable.Range(0, 64)
            .Select(_ => new System.Threading.SemaphoreSlim(1, 1))
            .ToArray();
        private readonly RateLimiterTable _connectionLimiter = new(MaxConnectionAttemptsPerMinute, MaxTrackedRateLimitIps);
        private readonly RateLimiterTable _authLimiter = new(MaxLoginAttemptsPerMinute, MaxTrackedRateLimitIps);
        private readonly IDisposable _cleanupSubscription;
        private readonly CultCache _database;
        private readonly ServerSecurityOptions _security;
        private Socket? _socket;
        private CultNetRudpSocketTransportServer? _transport;
        private CancellationTokenSource? _pumpCts;
        private Thread? _pumpThread;
        private Stopwatch? _timer;
        private ILogger _logger = new NullLogger();
        private bool _disposed;

        /// <inheritdoc />
        public event Action<ICultNetSchemaServerPeer>? PeerDisconnected;

        /// <summary>
        /// Gets or sets the logger used by the server.
        /// </summary>
        public ILogger Logger
        {
            get => _logger;
            set => _logger = value ?? new NullLogger();
        }

        /// <summary>
        /// Gets or sets whether raw payload bodies may be logged for diagnostics. Defaults to <c>false</c>.
        /// </summary>
        public bool LogSensitivePayloads { get; set; }

        /// <summary>
        /// Gets or sets whether unverified peers may dispatch CultNet database messages
        /// (snapshot, put, delete, subscribe, unsubscribe, shard catalog/log). Defaults to <c>false</c> (fail closed).
        /// </summary>
        public bool AllowUnauthenticatedDatabaseMessages { get; set; }

        /// <summary>
        /// Gets or sets the UDP port <see cref="Start"/> binds (default 3075; 0 asks the OS for a free one). After
        /// <see cref="Start"/> it holds the port actually bound.
        /// </summary>
        public int Port { get; set; } = DefaultPort;

        /// <summary>
        /// Gets or sets the RUDP connection identifier accepted by this server.
        /// </summary>
        public uint ConnectionId { get; set; } = DefaultConnectionId;

        internal CultNetRudpSocketTransportServer? Transport => _transport;

        private float Time => (float)(_timer?.Elapsed.TotalSeconds ?? 0d);

        /// <summary>
        /// Gets a transport profile describing the server's RUDP production lane.
        /// </summary>
        public CultNetTransportProfile TransportProfile =>
            _transport?.Profile ?? CultNetTransportProfiles.CreateRudp(
                "csharp-server",
                new RudpTransportProfileOptions
                {
                    TransportId = "rudp-server",
                    Host = "0.0.0.0",
                    Port = Port,
                    MaxFragmentBytes = DefaultMaxFragmentBytes,
                    MaxPendingReliablePackets = DefaultMaxPendingReliablePackets
                });

        /// <summary>
        /// Initializes a new server instance over the supplied cache.
        /// </summary>
        /// <param name="cache">The backing cache used for player persistence.</param>
        /// <param name="security">Optional validated server security options. When omitted, strict environment-based configuration is used.</param>
        public Server(CultCache cache, ServerSecurityOptions? security = null)
        {
            _database = cache;
            _security = security ?? ServerSecurityOptions.FromEnvironment();
            LogSensitivePayloads = false;
            AddMessageListener<ChangeNameMessage>(async (message, serverPeer) =>
            {
                try
                {
                    if (message == null || serverPeer.TransportPeer == null)
                    {
                        return;
                    }

                    if (string.IsNullOrEmpty(message.Name) || !IsValidUsername(message.Name))
                    {
                        SendLegacy(serverPeer.TransportPeer, new ErrorMessage { Error = "Username Invalid" });
                        return;
                    }

                    if (_database.GetByName<PlayerData>(message.Name) != null)
                    {
                        SendLegacy(serverPeer.TransportPeer, new ErrorMessage { Error = "Username Taken" });
                        return;
                    }

                    if (_users.TryGetValue(serverPeer.TransportPeer.PeerId, out var user))
                    {
                        var data = SessionData(user);
                        if (data == null)
                        {
                            SendLegacy(serverPeer.TransportPeer, new ErrorMessage { Error = "User Not Verified" });
                            return;
                        }

                        data.Username = message.Name;
                        await _database.AddAsync(data).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError($"ChangeName handling failed: {ex.Message}");
                }
            });
            _cleanupSubscription = Observable.Timer(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60))
                .Subscribe(_ => CleanupExpiredSessions());
        }

        /// <summary>
        /// Validates an email address in linear time without backtracking.
        /// </summary>
        /// <param name="email">The email address to validate.</param>
        /// <returns><c>true</c> when the address matches the expected format.</returns>
        public bool IsValidEmail(string email)
        {
            if (string.IsNullOrEmpty(email) || email.Length > MaxEmailLength)
            {
                return false;
            }

            var atIndex = email.IndexOf('@');
            if (atIndex <= 0 || atIndex >= email.Length - 1 || email.IndexOf('@', atIndex + 1) != -1)
            {
                return false;
            }

            if (!IsValidEmailLocalPart(email.AsSpan(0, atIndex)))
            {
                return false;
            }

            return IsValidEmailDomain(email.AsSpan(atIndex + 1));
        }

        private static bool IsValidEmailLocalPart(ReadOnlySpan<char> local)
        {
            if (local.IsEmpty)
            {
                return false;
            }

            var previousWasSeparator = true;
            for (var i = 0; i < local.Length; i++)
            {
                var c = local[i];
                if (IsAsciiAlphanumeric(c))
                {
                    previousWasSeparator = false;
                }
                else if (c is '+' or '-' or '_' or '.')
                {
                    if (previousWasSeparator)
                    {
                        return false;
                    }

                    previousWasSeparator = true;
                }
                else
                {
                    return false;
                }
            }

            return !previousWasSeparator;
        }

        private static bool IsValidEmailDomain(ReadOnlySpan<char> domain)
        {
            if (domain.IsEmpty)
            {
                return false;
            }

            var labelCount = 0;
            var labelStart = 0;
            while (labelStart <= domain.Length)
            {
                var dotOffset = domain.Slice(labelStart).IndexOf('.');
                var labelEnd = dotOffset < 0 ? domain.Length : labelStart + dotOffset;
                var label = domain.Slice(labelStart, labelEnd - labelStart);
                if (label.IsEmpty)
                {
                    return false;
                }

                labelCount++;
                var isLastLabel = dotOffset < 0;
                if (isLastLabel)
                {
                    if (labelCount < 2 || label.Length < 2 || label.Length > 17)
                    {
                        return false;
                    }

                    for (var i = 0; i < label.Length; i++)
                    {
                        if (!IsAsciiAlphanumeric(label[i]))
                        {
                            return false;
                        }
                    }

                    return true;
                }

                if (!IsAsciiAlphanumeric(label[0]))
                {
                    return false;
                }

                for (var i = 1; i < label.Length; i++)
                {
                    var c = label[i];
                    if (!IsAsciiAlphanumeric(c) && c != '-' && c != '_')
                    {
                        return false;
                    }
                }

                labelStart = labelEnd + 1;
            }

            return false;
        }

        private static bool IsAsciiAlphanumeric(char c) =>
            (c is >= '0' and <= '9') || (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z');

        /// <summary>
        /// Validates a username against the server's accepted pattern.
        /// </summary>
        /// <param name="name">The username to validate.</param>
        /// <returns><c>true</c> when the username matches the expected format.</returns>
        public bool IsValidUsername(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxUsernameLength)
            {
                return false;
            }

            return Regex.IsMatch(name, UsernamePattern, RegexOptions.None, RegexMatchTimeout);
        }

        /// <summary>
        /// Removes all registered message listeners.
        /// </summary>
        public void ClearMessageListeners()
        {
            _messageDelegates.Clear();
            _legacyServerPeerMessageDelegates.Clear();
            _cultNetServerPeerMessageDelegates.Clear();
        }

        /// <summary>
        /// Adds a listener for a specific authenticated message type.
        /// </summary>
        /// <typeparam name="T">The message type to subscribe to.</typeparam>
        /// <param name="callback">The callback to invoke when the message is received.</param>
        public void AddMessageListener<T>(Action<T> callback) where T : Message
        {
            var type = typeof(T);
            _messageDelegates.AddOrUpdate(type,
                _ => callback,
                (t, current) =>
                {
                    var combined = Delegate.Combine(current, callback) as Action<T>;
                    return combined ?? throw new InvalidOperationException($"Failed to combine delegates for {t.Name}");
                });
        }

        /// <summary>
        /// Adds a peer-aware listener for a specific authenticated legacy message type.
        /// </summary>
        /// <typeparam name="T">The message type to subscribe to.</typeparam>
        /// <param name="callback">The callback to invoke when the message is received.</param>
        public void AddMessageListener<T>(Func<T, CultNetServerPeer, Task> callback) where T : Message
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            var type = typeof(T);
            _legacyServerPeerMessageDelegates.AddOrUpdate(type,
                _ => callback,
                (t, current) =>
                {
                    var combined = Delegate.Combine(current, callback) as Func<T, CultNetServerPeer, Task>;
                    return combined ?? throw new InvalidOperationException($"Failed to combine delegates for {t.Name}");
                });
        }

        /// <summary>
        /// Adds a listener for a specific authenticated message type.
        /// </summary>
        public void On<T>(Action<T> callback) where T : Message
        {
            AddMessageListener(callback);
        }

        /// <summary>
        /// Adds a transport-aware listener for a modern CultNet schema-v0 message type.
        /// </summary>
        public void AddCultNetMessageListener<T>(Func<T, CultNetServerPeer, Task> callback)
            where T : ICultNetSchemaMessage
        {
            var type = typeof(T);
            _cultNetServerPeerMessageDelegates.AddOrUpdate(type,
                _ => callback,
                (t, current) =>
                {
                    var combined = Delegate.Combine(current, callback) as Func<T, CultNetServerPeer, Task>;
                    return combined ?? throw new InvalidOperationException($"Failed to combine delegates for {t.Name}");
                });
        }

        /// <summary>
        /// Adds a transport-aware listener for a modern CultNet schema-v0 message type.
        /// </summary>
        public void AddCultNetMessageListener<T>(Action<T, CultNetServerPeer> callback)
            where T : ICultNetSchemaMessage
        {
            AddCultNetMessageListener<T>((message, peer) =>
            {
                callback(message, peer);
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// Adds a transport-aware listener for a modern CultNet schema-v0 message type.
        /// </summary>
        public void OnCultNet<T>(Func<T, CultNetServerPeer, Task> callback)
            where T : ICultNetSchemaMessage
        {
            AddCultNetMessageListener(callback);
        }

        /// <summary>
        /// Adds a transport-aware listener for a modern CultNet schema-v0 message type.
        /// </summary>
        public void OnCultNet<T>(Action<T, CultNetServerPeer> callback)
            where T : ICultNetSchemaMessage
        {
            AddCultNetMessageListener(callback);
        }

        /// <inheritdoc />
        public void OnCultNet<T>(Func<T, ICultNetSchemaServerPeer, Task> callback)
            where T : ICultNetSchemaMessage
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            Func<T, CultNetServerPeer, Task> adapter = (message, peer) => callback(message, peer);
            _cultNetSchemaPeerAdapters[callback] = adapter;
            AddCultNetMessageListener(adapter);
        }

        /// <summary>
        /// Sends a legacy GameCult.Networking union message to a connected RUDP peer.
        /// </summary>
        public void Send(CultNetRudpSocketServerPeer? peer, Message message)
        {
            SendLegacy(peer, message);
        }

        /// <summary>
        /// Sends a CultNet schema-v0 message to a connected RUDP peer.
        /// </summary>
        public void SendCultNet<T>(CultNetRudpSocketServerPeer? peer, T message)
            where T : ICultNetSchemaMessage
        {
            SendSchema(peer, message);
        }

        /// <summary>
        /// Gets the transport-aware server peer context for a connected RUDP peer.
        /// </summary>
        public CultNetServerPeer GetPeerContext(CultNetRudpSocketServerPeer peer)
        {
            if (peer == null) throw new ArgumentNullException(nameof(peer));
            var user = GetOrCreateUser(peer);
            return CreateServerPeer(peer, user);
        }

        private User GetOrCreateUser(CultNetRudpSocketServerPeer peer)
        {
            var transport = _transport;
            var user = _users.GetOrAdd(peer.PeerId, _ => new User
            {
                Peer = peer,
                Transport = transport,
                ReceiptChannel = CreateReceiptChannel(peer, transport)
            });
            user.ReceiptChannel ??= CreateReceiptChannel(peer, user.Transport ?? transport);
            return user;
        }

        private CultNetWriteReceiptChannel CreateReceiptChannel(
            CultNetRudpSocketServerPeer peer,
            CultNetRudpSocketTransportServer? owningTransport) =>
            new(
                message => SendSchema(peer, message, owningTransport),
                () => EndPeerSession(peer, RudpCultNetSchemaServer.WriteAnswerFailedReason, owningTransport));

        private CultNetServerPeer CreateServerPeer(CultNetRudpSocketServerPeer peer, User? user)
        {
            var owningTransport = user?.Transport ?? _transport;
            var receiptChannel = user?.ReceiptChannel ?? CreateReceiptChannel(peer, owningTransport);
            var authenticatedUsername = user != null ? SessionData(user)?.Username : null;
            var authenticatedPlayerId = user == null || string.IsNullOrWhiteSpace(authenticatedUsername)
                ? Guid.Empty
                : user.PlayerId;
            return new CultNetServerPeer(
                peer,
                receiptChannel,
                () => _transport?.Stats ?? new CultNetTransportStats(),
                message => SendLegacy(peer, message, owningTransport),
                message => SendSchema(peer, message, owningTransport),
                () => EndPeerSession(peer, RudpCultNetSchemaServer.WriteAnswerFailedReason, owningTransport),
                authenticatedPlayerId,
                authenticatedUsername);
        }

        /// <summary>
        /// Removes a previously registered listener for a specific message type.
        /// </summary>
        /// <typeparam name="T">The message type to unsubscribe from.</typeparam>
        /// <param name="callback">The callback to remove.</param>
        public void RemoveMessageListener<T>(Action<T> callback) where T : Message
        {
            if (_messageDelegates.TryGetValue(typeof(T), out var currentDelegate))
            {
                var newDelegate = Delegate.Remove(currentDelegate, callback) as Action<T>;
                if (newDelegate == null)
                {
                    _messageDelegates.TryRemove(typeof(T), out _);
                }
                else
                {
                    _messageDelegates[typeof(T)] = newDelegate;
                }
            }
        }

        /// <summary>
        /// Removes a previously registered listener for a specific authenticated message type.
        /// </summary>
        public void Off<T>(Action<T> callback) where T : Message
        {
            RemoveMessageListener(callback);
        }

        /// <summary>
        /// Removes a previously registered modern CultNet schema-v0 listener.
        /// </summary>
        public void RemoveCultNetMessageListener<T>(Delegate callback) where T : ICultNetSchemaMessage
        {
            if (_cultNetSchemaPeerAdapters.TryRemove(callback, out var adapter))
            {
                callback = adapter;
            }

            if (_cultNetServerPeerMessageDelegates.TryGetValue(typeof(T), out var currentServerPeerDelegate))
            {
                var newDelegate = Delegate.Remove(currentServerPeerDelegate, callback);
                if (newDelegate == null)
                {
                    _cultNetServerPeerMessageDelegates.TryRemove(typeof(T), out _);
                }
                else
                {
                    _cultNetServerPeerMessageDelegates[typeof(T)] = newDelegate;
                }
            }
        }

        /// <summary>
        /// Stops the underlying RUDP server.
        /// </summary>
        public void Stop()
        {
            lock (_lifecycleGate)
            {
                StopLocked();
            }
        }

        private void StopLocked()
        {
            var cts = _pumpCts;
            var pumpThread = _pumpThread;
            var transport = _transport;
            _pumpCts = null;
            _pumpThread = null;
            _transport = null;
            _socket = null;

            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }

            if (pumpThread != null && pumpThread != Thread.CurrentThread)
            {
                pumpThread.Join(TimeSpan.FromSeconds(2));
            }

            if (transport != null)
            {
                transport.PeerDisconnected -= OnTransportPeerDisconnected;
                foreach (var peer in transport.Peers)
                {
                    transport.EndPeerSession(peer, ServerStoppedReason);
                }
                transport.Dispose();
            }

            cts?.Dispose();

            foreach (var entry in _users.ToArray())
            {
                entry.Value.Disconnected = true;
            }
            _users.Clear();
        }

        /// <summary>
        /// Starts listening for RUDP connections and configures message handlers.
        /// </summary>
        public void Start()
        {
            lock (_lifecycleGate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(Server));
                }

                StopLocked();
                _timer = Stopwatch.StartNew();

                Socket? socket = null;
                CultNetRudpSocketTransportServer? transport = null;
                CancellationTokenSource? cts = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    socket.Bind(new IPEndPoint(IPAddress.Any, Port));
                    Port = ((IPEndPoint)socket.LocalEndPoint!).Port;

                    transport = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
                    {
                        RuntimeId = "csharp-server",
                        Socket = socket,
                        ConnectionId = ConnectionId,
                        ResendDelayMs = DefaultResendDelayMs,
                        TransportId = "rudp-server",
                        MaxFragmentBytes = DefaultMaxFragmentBytes,
                        MaxPendingReliablePackets = DefaultMaxPendingReliablePackets,
                        MaxFragmentsPerSet = DefaultMaxFragmentsPerSet,
                        MaxPeers = DefaultMaxPeers,
                        PeerTimeoutMs = DefaultPeerTimeoutMs,
                        ShouldAcceptPeer = remote => remote is not IPEndPoint ip || CheckConnectionRateLimit(ip.Address.ToString())
                    });
                    transport.PeerDisconnected += OnTransportPeerDisconnected;

                    cts = new CancellationTokenSource();
                    var token = cts.Token;
                    var pumpThread = new Thread(() => Pump(transport, token))
                    {
                        IsBackground = true,
                        Name = "CultNet RUDP server pump"
                    };

                    _socket = socket;
                    _transport = transport;
                    _pumpCts = cts;
                    _pumpThread = pumpThread;
                    pumpThread.Start();

                    Logger.LogInfo($"Server started on port {Port}.");
                }
                catch
                {
                    _pumpThread = null;
                    _pumpCts = null;
                    _transport = null;
                    _socket = null;
                    if (transport != null)
                    {
                        transport.PeerDisconnected -= OnTransportPeerDisconnected;
                        transport.Dispose();
                    }
                    else
                    {
                        socket?.Dispose();
                    }
                    cts?.Dispose();
                    throw;
                }
            }
        }

        private void Pump(CultNetRudpSocketTransportServer transport, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var consumed = 0;
                    while (consumed < 256 && !token.IsCancellationRequested && transport.TryReceiveOnce(out var delivered))
                    {
                        consumed++;
                        if (delivered != null)
                        {
                            EnqueuePeerDispatch(transport, delivered, token);
                        }
                    }

                    transport.PollResends();
                    if (consumed == 0)
                    {
                        Thread.Sleep(1);
                    }
                }
            }
            catch (ObjectDisposedException) when (token.IsCancellationRequested || _disposed)
            {
            }
            catch (SocketException) when (token.IsCancellationRequested || _disposed)
            {
            }
            catch (Exception ex)
            {
                Logger.LogError($"Server RUDP pump failed: {ex.Message}");
            }
        }

        private void EnqueuePeerDispatch(
            CultNetRudpSocketTransportServer transport,
            CultNetRudpSocketServerFrame delivered,
            CancellationToken token)
        {
            var peer = delivered.Peer;
            var user = TryAdmitReceiveUser(peer);
            if (user == null)
            {
                return;
            }

            if (Interlocked.Increment(ref user.PendingDispatchCount) > MaxPendingDispatchPerPeer)
            {
                Interlocked.Decrement(ref user.PendingDispatchCount);
                Logger.LogWarning($"Dropping frame from {peer.RemoteEndPoint}: pending dispatch limit ({MaxPendingDispatchPerPeer}) exceeded.");
                return;
            }

            lock (user.DispatchGate)
            {
                var previous = user.DispatchTail;
                user.DispatchTail = Task.Run(async () =>
                {
                    try
                    {
                        try
                        {
                            await previous.ConfigureAwait(false);
                        }
                        catch
                        {
                        }

                        if (!token.IsCancellationRequested &&
                            ReferenceEquals(_transport, transport) &&
                            IsActiveUser(peer, user))
                        {
                            await DispatchFrameAsync(peer, user, delivered.Frame).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref user.PendingDispatchCount);
                    }
                }, CancellationToken.None);
            }
        }

        private void OnTransportPeerDisconnected(CultNetRudpSocketServerPeer peer)
        {
            Logger.LogInfo($"User Disconnected: {peer.RemoteEndPoint}");
            CultNetServerPeer context;
            if (_users.TryGetValue(peer.PeerId, out var existingUser) &&
                ReferenceEquals(existingUser.Peer, peer) &&
                ((ICollection<KeyValuePair<long, User>>)_users).Remove(new KeyValuePair<long, User>(peer.PeerId, existingUser)))
            {
                context = CreateServerPeer(peer, existingUser);
                existingUser.Disconnected = true;
            }
            else
            {
                context = CreateServerPeer(peer, null);
            }

            PeerDisconnected?.Invoke(context);
        }

        private async Task DispatchFrameAsync(
            CultNetRudpSocketServerPeer peer,
            User user,
            CultNetTransportFrame frame)
        {
            try
            {
                if (!IsActiveUser(peer, user) || !peer.Connected)
                {
                    return;
                }

                if (!string.Equals(frame.ChannelId, "schema", StringComparison.Ordinal))
                {
                    return;
                }

                if (CultNetFrameClassifier.TryDeserializeCultNet(frame.Payload, out var cultNetMessage))
                {
                    Logger.LogDebug($"Received CultNet schema message {cultNetMessage.SchemaVersion}");
                    var isReliableNonSequenced = frame.Reliable && !frame.Sequenced;
                    if (user.ReceiptChannel!.RefuseUnreliableWrite(cultNetMessage, isReliableNonSequenced))
                    {
                        return;
                    }

                    await HandleCultNetSchemaMessageAsync(peer, user, cultNetMessage).ConfigureAwait(false);
                    return;
                }

                Message message;
                try
                {
                    message = MessageSerialization.Deserialize<Message>(frame.Payload);
                }
                catch (Exception ex)
                {
                    if (user.ReceiptChannel?.WriteReceipts != null)
                    {
                        // A frame that decodes on neither channel is classed legacy, so this is where an unreadable frame lands.
                        // A receipt-capable peer is told which frame was unreadable (by its id, if the frame still holds one).
                        Logger.LogWarning($"CultNet frame unreadable: {ex.Message}");
                        user.ReceiptChannel.AnswerUnreadableSchemaFrame(frame.Payload);
                    }
                    else
                    {
                        Logger.LogError($"Message processing failed: {ex.Message}");
                    }

                    return;
                }

                if (LogSensitivePayloads)
                {
                    Logger.LogDebug($"Received message: {MessagePackSerializer.ConvertToJson(new ReadOnlyMemory<byte>(frame.Payload))}");
                }
                else
                {
                    Logger.LogDebug($"Received message {message?.GetType().Name ?? "unknown"}");
                }

                if (message == null)
                {
                    return;
                }

                if (message is LoginMessage or RegisterMessage or VerifyMessage)
                {
                    if (IsVerified(user))
                    {
                        await SendSessionTokenAsync(peer, user, user.PlayerId, expectedSessionVersion: user.SessionVersion).ConfigureAwait(false);
                        return;
                    }

                    var remoteIp = (peer.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? string.Empty;
                    if (!CheckAuthRateLimit(remoteIp))
                    {
                        SendLegacy(peer, new ErrorMessage { Error = "Too Many Attempts" });
                        return;
                    }

                    switch (message)
                    {
                        case RegisterMessage register:
                            await HandleRegisterAsync(peer, user, register).ConfigureAwait(false);
                            break;
                        case VerifyMessage verify:
                            await HandleVerifyAsync(peer, user, verify).ConfigureAwait(false);
                            break;
                        case LoginMessage login:
                            await HandleLoginAsync(peer, user, login).ConfigureAwait(false);
                            break;
                    }
                }
                else if (IsVerified(user))
                {
                    var dispatched = false;
                    if (_messageDelegates.TryGetValue(message.GetType(), out var del) && del != null)
                    {
                        del.DynamicInvoke(message);
                        dispatched = true;
                    }

                    if (_legacyServerPeerMessageDelegates.TryGetValue(message.GetType(), out var serverPeerDel) && serverPeerDel != null)
                    {
                        var serverPeer = CreateServerPeer(peer, user);
                        foreach (var listener in serverPeerDel.GetInvocationList())
                        {
                            if (!IsActiveUser(peer, user) || !peer.Connected)
                            {
                                return;
                            }

                            var result = listener.DynamicInvoke(message, serverPeer);
                            if (result is Task task)
                            {
                                await task.ConfigureAwait(false);
                            }
                        }

                        dispatched = true;
                    }

                    if (!dispatched)
                    {
                        Logger.LogWarning($"No listener for {message.GetType().Name}");
                    }

                    await RefreshSessionIfNeededAsync(peer, user).ConfigureAwait(false);
                    if (IsActiveUser(peer, user) && IsVerified(user))
                    {
                        user.SessionExpiresAt = DateTimeOffset.UtcNow.AddSeconds(SessionTimeoutSeconds);
                    }
                }
                else
                {
                    SendLegacy(peer, new ErrorMessage { Error = "User Not Verified" });
                }
            }
            catch (Exception ex)
            {
                Logger.LogError($"Message processing failed: {ex.Message}");
            }
        }

        private async Task HandleCultNetSchemaMessageAsync(CultNetRudpSocketServerPeer peer, User user, ICultNetSchemaMessage message)
        {
            if (!IsVerified(user) && !CanProcessBeforeVerification(message))
            {
                SendSchema(peer, new CultNetErrorMessage { Error = "User Not Verified" });
                return;
            }

            var handled = false;
            if (_cultNetServerPeerMessageDelegates.TryGetValue(message.GetType(), out var serverPeerDel) && serverPeerDel != null)
            {
                if (!IsActiveUser(peer, user) || !peer.Connected)
                {
                    return;
                }

                var serverPeer = CreateServerPeer(peer, user);
                foreach (var listener in serverPeerDel.GetInvocationList())
                {
                    if (!IsActiveUser(peer, user) || !peer.Connected)
                    {
                        return;
                    }

                    var result = listener.DynamicInvoke(message, serverPeer);
                    if (result is Task task)
                    {
                        await task.ConfigureAwait(false);
                    }
                }

                handled = true;
            }

            if (handled)
            {
                if (IsActiveUser(peer, user) && IsVerified(user))
                {
                    await RefreshSessionIfNeededAsync(peer, user).ConfigureAwait(false);
                    if (IsActiveUser(peer, user) && IsVerified(user))
                    {
                        user.SessionExpiresAt = DateTimeOffset.UtcNow.AddSeconds(SessionTimeoutSeconds);
                    }
                }
            }
            else
            {
                Logger.LogWarning($"No listener for CultNet schema message {message.SchemaVersion}");
            }
        }

        private bool CanProcessBeforeVerification(ICultNetSchemaMessage message)
        {
            if (message is CultNetHelloMessage or CultNetSchemaCatalogRequestMessage)
            {
                return true;
            }

            if (!AllowUnauthenticatedDatabaseMessages)
            {
                return false;
            }

            return message is CultNetDocumentPutRawMessage
                or CultNetDocumentDeleteMessage
                or CultNetDatabaseSubscribeMessage
                or CultNetDatabaseUnsubscribeMessage
                or CultNetSnapshotRequestMessage
                or CultNetSnapshotRequestV1Message
                or CultNetDatabaseSubscribeV1Message
                or CultNetShardCatalogRequestMessage
                or CultNetShardLogRequestMessage;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_lifecycleGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _cleanupSubscription.Dispose();
                StopLocked();
            }
        }

        private async Task HandleRegisterAsync(CultNetRudpSocketServerPeer peer, User user, RegisterMessage register)
        {
            string? name;
            string? email;
            string? password;
            try
            {
                name = Secret.DecryptString(register.Name, Secret.DeriveFieldNonce(register.Nonce, "register.name"), _security);
                email = Secret.DecryptString(register.Email, Secret.DeriveFieldNonce(register.Nonce, "register.email"), _security);
                password = Secret.DecryptString(register.Password, Secret.DeriveFieldNonce(register.Nonce, "register.password"), _security);
            }
            catch (CryptographicException)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Registration Payload Invalid" });
                return;
            }

            if (string.IsNullOrWhiteSpace(name) || !IsValidUsername(name))
            {
                SendLegacy(peer, new ErrorMessage { Error = "Username Invalid" });
                return;
            }

            if (string.IsNullOrWhiteSpace(email) || !IsValidEmail(email))
            {
                SendLegacy(peer, new ErrorMessage { Error = "Email Invalid" });
                return;
            }

            if (_database.GetByIndex<PlayerData>("Email", email) != null)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Email Taken" });
                return;
            }

            if (_database.GetByName<PlayerData>(name) != null)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Username Taken" });
                return;
            }

            if (string.IsNullOrWhiteSpace(password) || password.Length < MinPasswordLength || password.Length > MaxPasswordLength)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Password Invalid" });
                return;
            }

            var newUserData = new PlayerData
            {
                PlayerId = Guid.NewGuid(),
                Email = email,
                PasswordHash = Argon2.Hash(password, memoryCost: PasswordHashMemoryCost),
                Username = name
            };

            await _database.AddAsync(newUserData).ConfigureAwait(false);
            if (!IsActiveUser(peer, user))
            {
                return;
            }
            await SendSessionTokenAsync(peer, user, newUserData).ConfigureAwait(false);
        }

        private async Task HandleVerifyAsync(CultNetRudpSocketServerPeer peer, User user, VerifyMessage verify)
        {
            string? token;
            try
            {
                token = Secret.DecryptString(verify.Session, verify.Nonce, _security);
            }
            catch (CryptographicException)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Session Invalid" });
                return;
            }

            if (!Secret.TryValidateSessionToken(token, _security, out var playerId, out _, out var sessionVersion))
            {
                SendLegacy(peer, new ErrorMessage { Error = "Session Invalid" });
                return;
            }

            var player = _database.GetByIndex<PlayerData>("PlayerId", playerId.ToString("D"));
            if (player == null)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Session Not Found" });
                return;
            }

            if (player.SessionVersion != sessionVersion)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Session Superseded" });
                return;
            }

            if (!IsActiveUser(peer, user))
            {
                return;
            }
            await SendSessionTokenAsync(peer, user, player, expectedSessionVersion: sessionVersion).ConfigureAwait(false);
        }

        private async Task HandleLoginAsync(CultNetRudpSocketServerPeer peer, User user, LoginMessage login)
        {
            string? auth;
            string? password;
            try
            {
                auth = Secret.DecryptString(login.Auth, Secret.DeriveFieldNonce(login.Nonce, "login.auth"), _security);
                password = Secret.DecryptString(login.Password, Secret.DeriveFieldNonce(login.Nonce, "login.password"), _security);
            }
            catch (CryptographicException)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Invalid credentials" });
                return;
            }

            if (string.IsNullOrWhiteSpace(auth) || string.IsNullOrWhiteSpace(password) || password.Length > MaxPasswordLength)
            {
                SendLegacy(peer, new ErrorMessage { Error = "Invalid credentials" });
                return;
            }

            var isEmail = IsValidEmail(auth);
            var userData = isEmail
                ? _database.GetByIndex<PlayerData>("Email", auth)
                : _database.GetByName<PlayerData>(auth);

            if (userData == null)
            {
                _ = Argon2.Verify(DummyArgon2Hash, password);
                SendLegacy(peer, new ErrorMessage { Error = "Invalid credentials" });
                return;
            }

            if (!Argon2.Verify(userData.PasswordHash, password))
            {
                SendLegacy(peer, new ErrorMessage { Error = "Invalid credentials" });
                return;
            }

            if (!IsActiveUser(peer, user))
            {
                return;
            }
            await SendSessionTokenAsync(peer, user, userData).ConfigureAwait(false);
        }

        private bool IsActiveUser(CultNetRudpSocketServerPeer peer, User expectedUser) =>
            !expectedUser.Disconnected &&
            ReferenceEquals(expectedUser.Peer, peer) &&
            _users.TryGetValue(peer.PeerId, out var current) &&
            ReferenceEquals(current, expectedUser);

        private bool IsVerified(User? user)
        {
            if (user == null ||
                user.Disconnected ||
                user.PlayerId == Guid.Empty ||
                user.SessionExpiresAt <= DateTimeOffset.UtcNow)
            {
                return false;
            }

            var player = _database.GetByIndex<PlayerData>("PlayerId", user.PlayerId.ToString("D"));
            return player != null && player.SessionVersion == user.SessionVersion;
        }

        private PlayerData? SessionData(User user)
        {
            if (!IsVerified(user))
            {
                return null;
            }

            var player = _database.GetByIndex<PlayerData>("PlayerId", user.PlayerId.ToString("D"));
            return player != null && player.SessionVersion == user.SessionVersion ? player : null;
        }

        internal User? TryAdmitReceiveUser(CultNetRudpSocketServerPeer peer)
        {
            var user = GetOrCreateUser(peer);
            if (!ReferenceEquals(user.Peer, peer))
            {
                return null;
            }
            if (user.Disconnected || !peer.Connected)
            {
                ((ICollection<KeyValuePair<long, User>>)_users).Remove(new KeyValuePair<long, User>(peer.PeerId, user));
                return null;
            }
            return user;
        }

        internal int AuthRateLimitBucketCount => _authLimiter.BucketCount;
        internal int ConnectionRateLimitBucketCount => _connectionLimiter.BucketCount;
        internal int GetAuthRateLimitSampleCount(string ip) => _authLimiter.GetSampleCount(ip);

        internal bool CheckConnectionRateLimit(string ip) => _connectionLimiter.Check(ip, MonotonicClock.ElapsedMilliseconds);

        internal bool CheckConnectionRateLimitAt(string ip, long monotonicNowMs) => _connectionLimiter.Check(ip, monotonicNowMs);

        internal bool CheckAuthRateLimit(string ip) => _authLimiter.Check(ip, MonotonicClock.ElapsedMilliseconds);

        internal bool CheckAuthRateLimitAt(string ip, long monotonicNowMs) => _authLimiter.Check(ip, monotonicNowMs);

        internal void CleanupExpiredSessions(DateTimeOffset? nowOverride = null) =>
            CleanupExpiredSessionsAt(nowOverride, MonotonicClock.ElapsedMilliseconds);

        internal void CleanupExpiredSessionsAt(DateTimeOffset? nowOverride, long monotonicNowMs)
        {
            var now = nowOverride ?? DateTimeOffset.UtcNow;
            foreach (var entry in _users.ToArray())
            {
                var user = entry.Value;
                var sessionExpired = user.SessionExpiresAt != default && user.SessionExpiresAt <= now;
                var unverifiedTimedOut = user.PlayerId == Guid.Empty && now - user.ConnectedAtUtc > UnverifiedPeerTimeout;
                if (sessionExpired || unverifiedTimedOut)
                {
                    if (_transport != null && user.Peer != null)
                    {
                        EndPeerSession(user.Peer, SessionExpiredReason);
                    }
                    else if (_users.TryRemove(entry.Key, out var removed))
                    {
                        removed.Disconnected = true;
                    }
                }
            }

            var windowStartMs = monotonicNowMs - RateLimiterTable.WindowMs;
            _connectionLimiter.PruneExpired(windowStartMs);
            _authLimiter.PruneExpired(windowStartMs);
        }

        private Task SendSessionTokenAsync(
            CultNetRudpSocketServerPeer peer,
            User expectedUser,
            Guid playerId,
            long? expectedSessionVersion = null,
            bool onlyIfRefreshNeeded = false)
        {
            var player = _database.GetByIndex<PlayerData>("PlayerId", playerId.ToString("D"));
            if (player == null)
            {
                if (IsActiveUser(peer, expectedUser))
                {
                    SendLegacy(peer, new ErrorMessage { Error = "Session Not Found" });
                }
                return Task.CompletedTask;
            }

            return SendSessionTokenAsync(peer, expectedUser, player, expectedSessionVersion, onlyIfRefreshNeeded);
        }

        private async Task SendSessionTokenAsync(
            CultNetRudpSocketServerPeer peer,
            User expectedUser,
            PlayerData player,
            long? expectedSessionVersion = null,
            bool onlyIfRefreshNeeded = false)
        {
            var gate = _playerSessionGates[(uint)player.PlayerId.GetHashCode() % (uint)_playerSessionGates.Length];
            await gate.WaitAsync().ConfigureAwait(false);
            string token;
            DateTimeOffset expiresAtUtc;
            try
            {
                if (!IsActiveUser(peer, expectedUser))
                {
                    return;
                }

                if (onlyIfRefreshNeeded)
                {
                    var currentTokenExpiresAt = expectedUser.TokenExpiresAt != default
                        ? expectedUser.TokenExpiresAt
                        : expectedUser.SessionExpiresAt;
                    if ((currentTokenExpiresAt - DateTimeOffset.UtcNow).TotalSeconds > SessionRefreshThresholdSeconds)
                    {
                        return;
                    }
                }

                var currentPlayer = _database.GetByIndex<PlayerData>("PlayerId", player.PlayerId.ToString("D"));
                if (currentPlayer == null)
                {
                    SendLegacy(peer, new ErrorMessage { Error = "Session Not Found" });
                    return;
                }

                if (expectedSessionVersion.HasValue && currentPlayer.SessionVersion != expectedSessionVersion.Value)
                {
                    SendLegacy(peer, new ErrorMessage { Error = "Session Superseded" });
                    return;
                }

                expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(SessionTimeoutSeconds);
                currentPlayer.SessionVersion++;
                token = Secret.CreateSessionToken(currentPlayer.PlayerId, expiresAtUtc, currentPlayer.SessionVersion, _security);
                await _database.AddAsync(currentPlayer).ConfigureAwait(false);

                if (!IsActiveUser(peer, expectedUser))
                {
                    return;
                }

                expectedUser.PlayerId = currentPlayer.PlayerId;
                expectedUser.SessionExpiresAt = expiresAtUtc;
                expectedUser.TokenExpiresAt = expiresAtUtc;
                expectedUser.SessionVersion = currentPlayer.SessionVersion;
                expectedUser.SessionToken = token;
            }
            finally
            {
                gate.Release();
            }

            if (!IsActiveUser(peer, expectedUser))
            {
                return;
            }

            var nonce = Secret.NewNonce;
            SendLegacy(peer, new LoginSuccessMessage
            {
                Nonce = nonce,
                Session = Secret.EncryptString(token, nonce, _security) ?? Array.Empty<byte>()
            });
        }

        private async Task RefreshSessionIfNeededAsync(CultNetRudpSocketServerPeer peer, User user)
        {
            if (!IsActiveUser(peer, user) || user.PlayerId == Guid.Empty)
            {
                return;
            }

            var tokenExpiresAt = user.TokenExpiresAt != default ? user.TokenExpiresAt : user.SessionExpiresAt;
            if ((tokenExpiresAt - DateTimeOffset.UtcNow).TotalSeconds > SessionRefreshThresholdSeconds)
            {
                return;
            }

            await SendSessionTokenAsync(peer, user, user.PlayerId, expectedSessionVersion: user.SessionVersion, onlyIfRefreshNeeded: true).ConfigureAwait(false);
        }

        private void SendLegacy(
            CultNetRudpSocketServerPeer? peer,
            Message message,
            CultNetRudpSocketTransportServer? expectedTransport = null)
        {
            if (peer == null || message == null)
            {
                return;
            }

            var transport = _transport;
            if (transport == null || (expectedTransport != null && !ReferenceEquals(transport, expectedTransport)))
            {
                return;
            }

            if (_users.TryGetValue(peer.PeerId, out var user))
            {
                if (user.Disconnected ||
                    !ReferenceEquals(user.Peer, peer) ||
                    (user.Transport != null && !ReferenceEquals(user.Transport, transport)))
                {
                    return;
                }

                transport.SendSchema(peer, MessageSerialization.Serialize(message));
                return;
            }

            if (peer.Connected && expectedTransport == null)
            {
                transport.SendSchema(peer, MessageSerialization.Serialize(message));
            }
        }

        private void SendSchema(
            CultNetRudpSocketServerPeer? peer,
            ICultNetSchemaMessage message,
            CultNetRudpSocketTransportServer? expectedTransport = null)
        {
            if (peer == null || message == null)
            {
                return;
            }

            var transport = _transport;
            if (transport == null || (expectedTransport != null && !ReferenceEquals(transport, expectedTransport)))
            {
                return;
            }

            if (_users.TryGetValue(peer.PeerId, out var user))
            {
                if (user.Disconnected ||
                    !ReferenceEquals(user.Peer, peer) ||
                    (user.Transport != null && !ReferenceEquals(user.Transport, transport)))
                {
                    return;
                }

                var userPayload = MessagePackSerializer.Serialize(
                    message.GetType(),
                    message,
                    CultNetSchemaMessageSerialization.Options);
                transport.SendSchema(peer, userPayload);
                return;
            }

            if (peer.Connected && expectedTransport == null)
            {
                var payload = MessagePackSerializer.Serialize(
                    message.GetType(),
                    message,
                    CultNetSchemaMessageSerialization.Options);
                transport.SendSchema(peer, payload);
            }
        }

        private void EndPeerSession(
            CultNetRudpSocketServerPeer? peer,
            byte[] reason,
            CultNetRudpSocketTransportServer? expectedTransport = null)
        {
            if (peer == null)
            {
                return;
            }

            var transport = _transport;
            if (transport == null || (expectedTransport != null && !ReferenceEquals(transport, expectedTransport)))
            {
                return;
            }

            transport.RequestEndPeerSession(peer, reason);
        }

        private sealed class RateLimiterTable
        {
            public const long WindowMs = 60_000;

            private sealed class IpRateBucket
            {
                public readonly Queue<long> Timestamps = new();
                public LinkedListNode<string> LruNode = null!;
                public LinkedListNode<string>? NonBannedNode;
                public long LastSeenMs;
            }

            private readonly object _gate = new();
            private readonly Dictionary<string, IpRateBucket> _buckets = new(StringComparer.Ordinal);
            private readonly LinkedList<string> _lruOrder = new();
            private readonly LinkedList<string> _nonBannedLru = new();
            private readonly int _maxAttemptsPerMinute;
            private readonly int _maxTrackedIps;

            public RateLimiterTable(int maxAttemptsPerMinute, int maxTrackedIps)
            {
                _maxAttemptsPerMinute = maxAttemptsPerMinute;
                _maxTrackedIps = maxTrackedIps;
            }

            public int BucketCount
            {
                get { lock (_gate) return _buckets.Count; }
            }

            public int GetSampleCount(string ip)
            {
                var key = NormalizeRateLimitKey(ip);
                lock (_gate)
                {
                    return _buckets.TryGetValue(key, out var bucket) ? bucket.Timestamps.Count : 0;
                }
            }

            public bool Check(string ip, long nowMs)
            {
                var key = NormalizeRateLimitKey(ip);
                var windowStartMs = nowMs - WindowMs;
                lock (_gate)
                {
                    if (_buckets.TryGetValue(key, out var bucket))
                    {
                        while (bucket.Timestamps.Count > 0 && bucket.Timestamps.Peek() < windowStartMs)
                        {
                            bucket.Timestamps.Dequeue();
                        }

                        if (bucket.Timestamps.Count >= _maxAttemptsPerMinute)
                        {
                            if (bucket.NonBannedNode != null)
                            {
                                _nonBannedLru.Remove(bucket.NonBannedNode);
                                bucket.NonBannedNode = null;
                            }

                            return false;
                        }

                        _lruOrder.Remove(bucket.LruNode);
                        _lruOrder.AddLast(bucket.LruNode);
                        bucket.LastSeenMs = nowMs;

                        bucket.Timestamps.Enqueue(nowMs);
                        if (bucket.Timestamps.Count >= _maxAttemptsPerMinute)
                        {
                            if (bucket.NonBannedNode != null)
                            {
                                _nonBannedLru.Remove(bucket.NonBannedNode);
                                bucket.NonBannedNode = null;
                            }
                        }
                        else if (bucket.NonBannedNode != null)
                        {
                            _nonBannedLru.Remove(bucket.NonBannedNode);
                            _nonBannedLru.AddLast(bucket.NonBannedNode);
                        }
                        else
                        {
                            bucket.NonBannedNode = _nonBannedLru.AddLast(key);
                        }

                        return true;
                    }

                    if (_buckets.Count >= _maxTrackedIps)
                    {
                        PruneExpiredLocked(windowStartMs);
                        if (_buckets.Count >= _maxTrackedIps &&
                            !TryEvictOldestNonBannedLocked() &&
                            !TryEvictOldestBucketLocked())
                        {
                            return false;
                        }
                    }

                    var newBucket = new IpRateBucket { LastSeenMs = nowMs };
                    newBucket.Timestamps.Enqueue(nowMs);
                    newBucket.LruNode = _lruOrder.AddLast(key);
                    if (newBucket.Timestamps.Count < _maxAttemptsPerMinute)
                    {
                        newBucket.NonBannedNode = _nonBannedLru.AddLast(key);
                    }
                    _buckets[key] = newBucket;
                    return true;
                }
            }

            private static string NormalizeRateLimitKey(string ip)
            {
                if (string.IsNullOrWhiteSpace(ip))
                {
                    return string.Empty;
                }

                if (!IPAddress.TryParse(ip.Trim(), out var address))
                {
                    return ip;
                }

                if (address.IsIPv4MappedToIPv6)
                {
                    return address.MapToIPv4().ToString();
                }

                if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                {
                    var bytes = address.GetAddressBytes();
                    Array.Clear(bytes, 8, 8);
                    return $"{new IPAddress(bytes)}/64";
                }

                return address.ToString();
            }

            public void PruneExpired(long windowStartMs)
            {
                lock (_gate)
                {
                    PruneExpiredLocked(windowStartMs);
                }
            }

            private void PruneExpiredLocked(long windowStartMs)
            {
                while (_lruOrder.First != null)
                {
                    var key = _lruOrder.First.Value;
                    var bucket = _buckets[key];
                    if (bucket.LastSeenMs >= windowStartMs)
                    {
                        break;
                    }

                    _lruOrder.RemoveFirst();
                    if (bucket.NonBannedNode != null)
                    {
                        _nonBannedLru.Remove(bucket.NonBannedNode);
                        bucket.NonBannedNode = null;
                    }
                    _buckets.Remove(key);
                }
            }

            private bool TryEvictOldestNonBannedLocked()
            {
                var oldest = _nonBannedLru.First;
                if (oldest == null)
                {
                    return false;
                }

                var key = oldest.Value;
                var bucket = _buckets[key];
                _nonBannedLru.RemoveFirst();
                bucket.NonBannedNode = null;
                _lruOrder.Remove(bucket.LruNode);
                _buckets.Remove(key);
                return true;
            }

            private bool TryEvictOldestBucketLocked()
            {
                var oldest = _lruOrder.First;
                if (oldest == null)
                {
                    return false;
                }

                var key = oldest.Value;
                var bucket = _buckets[key];
                _lruOrder.RemoveFirst();
                if (bucket.NonBannedNode != null)
                {
                    _nonBannedLru.Remove(bucket.NonBannedNode);
                    bucket.NonBannedNode = null;
                }
                _buckets.Remove(key);
                return true;
            }
        }
    }

    /// <summary>
    /// Transport-aware server peer context for built-in CultNet service bodies.
    /// </summary>
    public sealed class CultNetServerPeer :
        ICultNetSchemaServerPeer,
        ICultNetSchemaServerPeerLocation,
        ICultNetSchemaServerPeerIdentity,
        ICultNetAuthenticatedSchemaPeer,
        ICultNetReceiptAwarePeer
    {
        private readonly CultNetWriteReceiptChannel _receiptChannel;
        private readonly Func<CultNetTransportStats> _getStats;
        private readonly Action<Message> _sendLegacy;
        private readonly Action<ICultNetSchemaMessage> _sendSchema;
        private readonly Action _end;

        internal CultNetServerPeer(
            CultNetRudpSocketServerPeer transportPeer,
            CultNetWriteReceiptChannel receiptChannel,
            Func<CultNetTransportStats> getStats,
            Action<Message> sendLegacy,
            Action<ICultNetSchemaMessage> sendSchema,
            Action end,
            Guid authenticatedPlayerId = default,
            string? authenticatedUsername = null)
        {
            TransportPeer = transportPeer ?? throw new ArgumentNullException(nameof(transportPeer));
            _receiptChannel = receiptChannel ?? throw new ArgumentNullException(nameof(receiptChannel));
            _getStats = getStats ?? throw new ArgumentNullException(nameof(getStats));
            _sendLegacy = sendLegacy ?? throw new ArgumentNullException(nameof(sendLegacy));
            _sendSchema = sendSchema ?? throw new ArgumentNullException(nameof(sendSchema));
            _end = end ?? throw new ArgumentNullException(nameof(end));
            AuthenticatedPlayerId = authenticatedPlayerId;
            AuthenticatedUsername = authenticatedUsername;
        }

        /// <summary>
        /// Gets the underlying RUDP peer identity.
        /// </summary>
        public CultNetRudpSocketServerPeer TransportPeer { get; }

        /// <inheritdoc />
        public EndPoint RemoteEndPoint => TransportPeer.RemoteEndPoint;

        /// <inheritdoc />
        public string PeerKey => TransportPeer != null
            ? $"rudp:{TransportPeer.PeerId}"
            : $"rudp-uninitialized:{RuntimeHelpers.GetHashCode(this)}";

        /// <inheritdoc />
        public bool IsConnected => TransportPeer?.Connected == true;

        /// <inheritdoc />
        public void End() => _end();

        CultNetWriteReceiptChannel? ICultNetReceiptAwarePeer.WriteReceiptChannel => _receiptChannel;

        /// <summary>
        /// Gets the authenticated player identifier bound to this server peer, or <see cref="Guid.Empty"/> if unauthenticated.
        /// </summary>
        public Guid AuthenticatedPlayerId { get; }

        /// <summary>
        /// Gets the authenticated username bound to this server peer, or <c>null</c> if unauthenticated.
        /// </summary>
        public string? AuthenticatedUsername { get; }

        /// <summary>
        /// Gets whether this server peer has a verified authenticated session identity.
        /// </summary>
        public bool IsAuthenticated => AuthenticatedPlayerId != Guid.Empty && !string.IsNullOrWhiteSpace(AuthenticatedUsername);

        /// <summary>
        /// Gets a snapshot of transport counters for this peer's host server.
        /// </summary>
        public CultNetTransportStats Stats => _getStats();

        /// <summary>
        /// Sends a legacy GameCult.Networking union message through the server RUDP transport.
        /// </summary>
        public void Send(Message message)
        {
            _sendLegacy(message);
        }

        /// <summary>
        /// Sends a CultNet schema-v0 message through the server RUDP transport.
        /// </summary>
        public void SendCultNet<T>(T message)
            where T : ICultNetSchemaMessage
        {
            _sendSchema(message);
        }
    }

    /// <summary>
    /// Represents an active authenticated session.
    /// </summary>
    public class Session
    {
        /// <summary>
        /// The last time the session was observed as active.
        /// </summary>
        public DateTime LastUpdate;

        /// <summary>
        /// Player data associated with the session.
        /// </summary>
        public PlayerData Data = null!;
    }

    /// <summary>
    /// Tracks connection state for a connected peer.
    /// </summary>
    public class User
    {
        /// <summary>
        /// The connected RUDP peer.
        /// </summary>
        public CultNetRudpSocketServerPeer Peer = null!;

        internal CultNetRudpSocketTransportServer? Transport;

        internal CultNetWriteReceiptChannel? ReceiptChannel;

        internal readonly object DispatchGate = new();

        internal Task DispatchTail = Task.CompletedTask;

        internal int PendingDispatchCount;

        /// <summary>
        /// The last reported latency for the peer.
        /// </summary>
        public int Latency;

        /// <summary>
        /// The authenticated player identifier.
        /// </summary>
        public Guid PlayerId;

        /// <summary>
        /// The current session expiration timestamp in UTC.
        /// </summary>
        public DateTimeOffset SessionExpiresAt;

        internal DateTimeOffset TokenExpiresAt;

        /// <summary>
        /// The latest signed session token issued to the peer.
        /// </summary>
        public string SessionToken = string.Empty;

        /// <summary>
        /// The session version associated with the latest issued token.
        /// </summary>
        public long SessionVersion;

        /// <summary>
        /// Timestamp in UTC when this peer connected (used to expire idle unverified peers).
        /// </summary>
        public DateTimeOffset ConnectedAtUtc = DateTimeOffset.UtcNow;

        internal volatile bool Disconnected;
    }
}
