using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Npcify.Sdk.Models;
using Npcify.Sdk.Protocol;

namespace Npcify.Sdk.Api
{
    /// <summary>
    /// The conversation stream of the server (<c>conversations:stream</c> over Socket.IO): the
    /// SDK joins the room of its conversation before a turn, so that the streamed reply and the
    /// live motion frames reach it while the server generates the turn. It reconnects after a
    /// lost connection and joins the conversation again. Sight frames and the player's speech go
    /// on the same connection (NpcifyConversationStream.Sight.cs and .Speech.cs). Events arrive
    /// on a background thread.
    /// </summary>
    public sealed partial class NpcifyConversationStream : IDisposable
    {
        private const int TimeoutMs = 10_000;

        private sealed class Connection
        {
            public INpcifySocketTransport Transport;
            public readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
            public readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
            public readonly TaskCompletionSource<bool> Connected =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly Dictionary<long, TaskCompletionSource<string>> Acks = new Dictionary<long, TaskCompletionSource<string>>();
            public long NextAckId;
            public long LastReceivedTicks = DateTime.UtcNow.Ticks;
            public long PingTimeoutMs = 45_000;
            public bool Closed;
            public NpcifyActorPlayer Player;
            public string BinaryHeader;
            public string BinaryEvent;
            public int BinaryExpected;
            public readonly List<byte[]> BinaryParts = new List<byte[]>();
        }

        private readonly object _gate = new object();
        private readonly NpcifyOptions _options;
        private readonly Func<INpcifySocketTransport> _transportFactory;
        private Connection _connection;
        private Task<Connection> _connecting;
        private string _desiredConversationId;
        private string _joinedConversationId;
        // The last join of this conversation failed; the stream reconnects in the background.
        private string _failedConversationId;
        // The server refused this conversation (for example a rotated key): no retry for it.
        private string _refusedConversationId;
        private bool _disposed;
        private int _generation;
        internal int Generation => Volatile.Read(ref _generation);
        private bool _reconnecting;

        public NpcifyConversationStream(NpcifyOptions options, Func<INpcifySocketTransport> transportFactory = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
#if UNITY_WEBGL && !UNITY_EDITOR
            _transportFactory = transportFactory ?? (() => new NpcifyBrowserSocket());
#else
            _transportFactory = transportFactory ?? (() => new NpcifyClientWebSocketTransport());
#endif
        }

        /// <summary>A stream event of the joined conversation: its ID and the decoded event map.</summary>
        public event Action<string, Dictionary<string, object>> StreamEvent;

        /// <summary>Connection notes for diagnostics.</summary>
        public event Action<string> Log;

        public string JoinedConversationId
        {
            get
            {
                lock (_gate)
                {
                    return _joinedConversationId;
                }
            }
        }

        public bool IsJoined(string conversationId)
        {
            conversationId = Normalize(conversationId);
            lock (_gate)
            {
                return conversationId != null && _joinedConversationId == conversationId && _connection != null && !_connection.Closed;
            }
        }

        /// <summary>The last join of this conversation failed and no join succeeded since.</summary>
        public bool IsFailing(string conversationId)
        {
            conversationId = Normalize(conversationId);
            lock (_gate)
            {
                return conversationId != null && _failedConversationId == conversationId &&
                       !(_joinedConversationId == conversationId && _connection != null && !_connection.Closed);
            }
        }

        /// <summary>
        /// The server refused this conversation, for example after the API key was rotated. The
        /// stream does not try it again; a new conversation or a new stream can.
        /// </summary>
        public bool IsRefused(string conversationId)
        {
            conversationId = Normalize(conversationId);
            lock (_gate)
            {
                return conversationId != null && _refusedConversationId == conversationId;
            }
        }

        private static string Normalize(string conversationId)
        {
            return string.IsNullOrWhiteSpace(conversationId) ? null : conversationId.Trim();
        }

        /// <summary>The Socket.IO URL of an API base URL (its origin; the path is not used).</summary>
        public static Uri BuildUri(string baseUrl)
        {
            var api = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? "https://api.npcify.ai" : baseUrl);
            var scheme = api.Scheme == Uri.UriSchemeHttps || api.Scheme == "wss" ? "wss" : "ws";
            var builder = new UriBuilder(scheme, api.Host, api.Port, "/socket.io/") { Query = "EIO=4&transport=websocket" };
            return builder.Uri;
        }

        /// <summary>
        /// Joins the room of a conversation; connects first when needed. Returns false when the
        /// connection or the join fails.
        /// </summary>
        public async Task<bool> JoinAsync(string conversationId, CancellationToken cancellationToken = default)
        {
            // The server trims the ID and names that one in a refusal: send and compare that one.
            conversationId = Normalize(conversationId);
            if (conversationId == null)
            {
                return false;
            }
            lock (_gate)
            {
                if (_disposed || _refusedConversationId == conversationId)
                {
                    return false;
                }
                if (_connection?.Player != null && _desiredConversationId != conversationId)
                {
                    Leave();
                }
                _desiredConversationId = conversationId;
                if (_joinedConversationId == conversationId && _connection != null && !_connection.Closed)
                {
                    return true;
                }
            }
            try
            {
                var connection = await ConnectAsync(conversationId, cancellationToken).ConfigureAwait(false);
                if (connection != null)
                {
                    var reply = await RequestAsync(
                        connection,
                        "conversations:join",
                        "{\"conversationId\":" + NpcifySocketIo.JsonString(conversationId) + "}",
                        cancellationToken).ConfigureAwait(false);
                    if (reply != null && NpcifySocketIo.ReadTrue(reply, "ok"))
                    {
                        lock (_gate)
                        {
                            if (_desiredConversationId == conversationId && !connection.Closed)
                            {
                                _joinedConversationId = conversationId;
                                _failedConversationId = null;
                                return true;
                            }
                        }
                    }
                    else
                    {
                        Log?.Invoke("The conversation stream did not join the conversation.");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                Log?.Invoke("The conversation stream failed: " + error.Message);
            }
            JoinFailed(conversationId);
            return false;
        }

        private void JoinFailed(string conversationId)
        {
            lock (_gate)
            {
                if (_disposed || _refusedConversationId == conversationId || _desiredConversationId != conversationId)
                {
                    return;
                }
                _failedConversationId = conversationId;
            }
            ScheduleReconnect(null, true);
        }

        // The receive thread marks a refusal at once, before the join that waits for it fails. A
        // refusal names its conversation (cause.data.conversationId): one that is no longer wanted
        // (the game started another conversation while the server looked it up) changes nothing.
        // A refusal without a name refuses the conversation that is wanted. True when it marked one.
        private bool MarkRefused(string conversationId)
        {
            lock (_gate)
            {
                if (_desiredConversationId == null || (conversationId != null && conversationId != _desiredConversationId))
                {
                    return false;
                }
                _refusedConversationId = _desiredConversationId;
                _desiredConversationId = null;
                _joinedConversationId = null;
            }
            Log?.Invoke("The conversation stream refused the conversation; no retry for it.");
            return true;
        }

        /// <summary>Leaves the conversation and closes its player session.</summary>
        public void Leave()
        {
            Connection connection;
            string left;
            lock (_gate)
            {
                ++_generation;
                left = _joinedConversationId ?? _desiredConversationId;
                _desiredConversationId = null;
                _joinedConversationId = null;
                _failedConversationId = null;
                // An explicit leave also allows a refused conversation to try again.
                _refusedConversationId = null;
                connection = _connection;
            }
            if (connection?.Player != null)
            {
                Close(connection);
                return;
            }
            if (left != null && connection != null && !connection.Closed)
            {
                _ = SendAsync(connection, NpcifySocketIo.Event(
                    "conversations:leave",
                    "{\"conversationId\":" + NpcifySocketIo.JsonString(left) + "}"), CancellationToken.None);
            }
        }

        public void Dispose()
        {
            Connection connection;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                ++_generation;
                _desiredConversationId = null;
                _joinedConversationId = null;
                connection = _connection;
                _connection = null;
            }
            if (connection != null)
            {
                Close(connection);
            }
        }

        private Task<Connection> ConnectAsync(string conversationId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_refusedConversationId == conversationId || _desiredConversationId != conversationId)
                {
                    // Refused or replaced while this join started: no connection for it.
                    return Task.FromResult<Connection>(null);
                }
                if (_connection != null && !_connection.Closed)
                {
                    return Task.FromResult(_connection);
                }
                if (_connecting == null || _connecting.IsCompleted)
                {
                    _connecting = OpenAsync();
                }
                return WithTimeout(_connecting, Timeout.InfiniteTimeSpan, cancellationToken);
            }
        }

        private async Task<Connection> OpenAsync()
        {
            var connection = new Connection { Transport = _transportFactory() };
            try
            {
                using (var timeout = new CancellationTokenSource(TimeoutMs))
                {
                    await connection.Transport.ConnectAsync(BuildUri(_options.BaseUrl), timeout.Token).ConfigureAwait(false);
                }
                _ = ReceiveLoopAsync(connection);
                _ = WatchdogAsync(connection);
                var connected = await WithTimeout(connection.Connected.Task, TimeSpan.FromMilliseconds(TimeoutMs), CancellationToken.None).ConfigureAwait(false);
                if (!connected)
                {
                    Close(connection);
                    return null;
                }
                lock (_gate)
                {
                    if (_disposed)
                    {
                        Close(connection);
                        return null;
                    }
                    _connection = connection;
                }
                return connection;
            }
            catch (Exception error)
            {
                Log?.Invoke("The conversation stream could not connect: " + error.Message);
                Close(connection);
                return null;
            }
        }

        internal async Task<NpcifyActorPlayer> PlayerAsync(string conversationId, int generation, CancellationToken token)
        {
            if (generation != Generation || _disposed) throw new NpcifyLineException(410, "ACTOR_SESSION_CLOSED");
            if (!await JoinAsync(conversationId, token).ConfigureAwait(false))
            {
                if (IsRefused(conversationId)) throw new NpcifyLineException(403, "CONVERSATION_ACCESS_DENIED");
                return null;
            }
            lock (_gate)
            {
                if (generation != Generation) throw new NpcifyLineException(410, "ACTOR_SESSION_CLOSED");
                var connection = _connection;
                if (connection == null || connection.Closed || _joinedConversationId != conversationId) return null;
                return connection.Player ??= new NpcifyActorPlayer(conversationId, "unity",
                    (name, json, ct) => RequestAsync(connection, name, json, ct));
            }
        }

        private async Task<string> RequestAsync(Connection connection, string eventName, string json, CancellationToken cancellationToken,
            int timeoutMs = TimeoutMs)
        {
            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            long ackId;
            lock (connection.Acks)
            {
                ackId = connection.NextAckId++;
                connection.Acks[ackId] = reply;
            }
            try
            {
                if (connection.Closed)
                {
                    // Closed before the request: no answer can come.
                    return null;
                }
                await SendAsync(connection, NpcifySocketIo.Event(eventName, json, ackId), cancellationToken).ConfigureAwait(false);
                return await WithTimeout(reply.Task, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return null;
            }
            finally
            {
                lock (connection.Acks)
                {
                    connection.Acks.Remove(ackId);
                }
            }
        }

        private static async Task SendAsync(Connection connection, string text, CancellationToken cancellationToken)
        {
            await connection.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!connection.Closed)
                {
                    await connection.Transport.SendTextAsync(text, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                connection.SendLock.Release();
            }
        }

        private async Task ReceiveLoopAsync(Connection connection)
        {
            try
            {
                while (!connection.Lifetime.IsCancellationRequested)
                {
                    var message = await connection.Transport.ReceiveAsync(connection.Lifetime.Token).ConfigureAwait(false);
                    if (message == null)
                    {
                        break;
                    }
                    Interlocked.Exchange(ref connection.LastReceivedTicks, DateTime.UtcNow.Ticks);
                    if (message.IsBinary)
                    {
                        ReceiveAttachment(connection, message.Data);
                        continue;
                    }
                    if (!await HandleTextAsync(connection, message.Text).ConfigureAwait(false))
                    {
                        break;
                    }
                }
            }
            catch (Exception error) when (!(error is OperationCanceledException && connection.Lifetime.IsCancellationRequested))
            {
                Log?.Invoke("The conversation stream closed: " + error.Message);
            }
            catch (OperationCanceledException)
            {
                // Closed by the SDK.
            }
            Close(connection);
            ScheduleReconnect(connection);
        }

        private async Task<bool> HandleTextAsync(Connection connection, string text)
        {
            var packet = NpcifySocketIo.Parse(text);
            switch (packet.EngineType)
            {
                case 0:
                {
                    var interval = NpcifySocketIo.ReadNumber(packet.Json, "pingInterval", 25_000);
                    var timeout = NpcifySocketIo.ReadNumber(packet.Json, "pingTimeout", 20_000);
                    connection.PingTimeoutMs = Math.Max(5_000, interval + timeout);
                    await SendAsync(connection, NpcifySocketIo.Connect(_options.ResolvedToken), connection.Lifetime.Token).ConfigureAwait(false);
                    return true;
                }
                case 1:
                    return false;
                case 2:
                    await SendAsync(connection, "3", connection.Lifetime.Token).ConfigureAwait(false);
                    return true;
                case 4:
                    break;
                default:
                    return true;
            }
            if (packet.Namespace != "/")
            {
                return true;
            }
            switch (packet.SocketType)
            {
                case 0:
                    connection.Connected.TrySetResult(true);
                    return true;
                case 1:
                    return false;
                case 3:
                    TaskCompletionSource<string> ack = null;
                    lock (connection.Acks)
                    {
                        if (packet.AckId >= 0 && connection.Acks.TryGetValue(packet.AckId, out ack))
                        {
                            connection.Acks.Remove(packet.AckId);
                        }
                    }
                    ack?.TrySetResult(packet.Json);
                    return true;
                case 4:
                    Log?.Invoke("The conversation stream refused the connection: " +
                                (NpcifySocketIo.ReadStringField(packet.Json, "message") ?? "no reason"));
                    MarkRefused(null);
                    connection.Connected.TrySetResult(false);
                    return false;
                case 2:
                {
                    var eventName = NpcifySocketIo.ReadEventName(packet.Json);
                    if (eventName != null && eventName.StartsWith("actor:", StringComparison.Ordinal))
                    {
                        connection.Player?.Receive(eventName, packet.Json, null);
                        return true;
                    }
                    if (eventName == SightObservationEvent)
                    {
                        DispatchSightObservation(packet.Json);
                        return true;
                    }
                    if (eventName == "exception")
                    {
                        Log?.Invoke("The conversation stream reported: " + packet.Json);
                        // The server refuses the join of a conversation that the key cannot read
                        // and disconnects: retrying fails the same way. The refusal of a conversation
                        // that is no longer wanted does not stop the wanted one: after the disconnect
                        // the stream connects again and joins it.
                        if (packet.Json.IndexOf("CONVERSATION_ACCESS_DENIED", StringComparison.Ordinal) >= 0 &&
                            MarkRefused(NpcifySocketIo.ReadCauseConversationId(packet.Json)))
                        {
                            return false;
                        }
                    }
                    return true;
                }
                case 5:
                case 6:
                    connection.BinaryEvent = packet.SocketType == 5 ? NpcifySocketIo.ReadEventName(packet.Json) : null;
                    connection.BinaryHeader = packet.Json;
                    connection.BinaryExpected = packet.Attachments;
                    connection.BinaryParts.Clear();
                    if (packet.Attachments == 0)
                    {
                        DispatchBinary(connection);
                    }
                    return true;
                default:
                    return true;
            }
        }

        private void ReceiveAttachment(Connection connection, byte[] data)
        {
            if (connection.BinaryExpected <= connection.BinaryParts.Count)
            {
                return;
            }
            connection.BinaryParts.Add(data);
            if (connection.BinaryParts.Count == connection.BinaryExpected)
            {
                DispatchBinary(connection);
            }
        }

        private void DispatchBinary(Connection connection)
        {
            var name = connection.BinaryEvent;
            var parts = connection.BinaryParts.ToArray();
            connection.BinaryEvent = null;
            connection.BinaryExpected = 0;
            connection.BinaryParts.Clear();
            if (name == "actor:line_result" && parts.Length == 1)
            {
                connection.Player?.Receive(name, connection.BinaryHeader, parts[0]);
                return;
            }
            if (name != "conversations:stream" || parts.Length != 1)
            {
                return;
            }
            try
            {
                var decoded = NpcifyPerformanceCodec.Decode(parts[0], NpcifyPerformanceKind.Stream) as Dictionary<string, object>;
                if (decoded == null ||
                    !(decoded.TryGetValue("conversationId", out var idValue) && idValue is string conversationId) ||
                    !(decoded.TryGetValue("event", out var eventValue) && eventValue is Dictionary<string, object> streamEvent))
                {
                    return;
                }
                lock (_gate)
                {
                    if (conversationId != _joinedConversationId && conversationId != _desiredConversationId)
                    {
                        return;
                    }
                }
                StreamEvent?.Invoke(conversationId, streamEvent);
            }
            catch (Exception error)
            {
                Log?.Invoke("A conversation stream event was dropped: " + error.Message);
            }
        }

        private async Task WatchdogAsync(Connection connection)
        {
            try
            {
                while (!connection.Lifetime.IsCancellationRequested)
                {
                    await Task.Delay(1_000, connection.Lifetime.Token).ConfigureAwait(false);
                    var silentMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref connection.LastReceivedTicks)) / TimeSpan.TicksPerMillisecond;
                    if (silentMs > connection.PingTimeoutMs)
                    {
                        Log?.Invoke("The conversation stream timed out.");
                        connection.Transport.Abort();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Closed.
            }
        }

        private void Close(Connection connection)
        {
            List<TaskCompletionSource<string>> pending;
            lock (_gate)
            {
                if (connection.Closed)
                {
                    return;
                }
                connection.Closed = true;
                if (_connection == connection)
                {
                    _connection = null;
                    _joinedConversationId = null;
                }
            }
            connection.Player?.Close();
            lock (connection.Acks)
            {
                pending = new List<TaskCompletionSource<string>>(connection.Acks.Values);
                connection.Acks.Clear();
            }
            foreach (var ack in pending)
            {
                ack.TrySetResult(null);
            }
            connection.Connected.TrySetResult(false);
            connection.Lifetime.Cancel();
            try
            {
                connection.Transport.Abort();
                connection.Transport.Dispose();
            }
            catch (Exception)
            {
                // The transport is gone already.
            }
        }

        private void ScheduleReconnect(Connection connection, bool afterFailedJoin = false)
        {
            string conversationId;
            lock (_gate)
            {
                // A lost connection reconnects unless a newer one exists; a failed join tries again
                // also on an open connection that did not join.
                if (_disposed || _reconnecting || _desiredConversationId == null ||
                    (!afterFailedJoin && _connection != null && _connection != connection))
                {
                    return;
                }
                _reconnecting = true;
                conversationId = _desiredConversationId;
            }
            _ = ReconnectAsync(conversationId);
        }

        private async Task ReconnectAsync(string conversationId)
        {
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    await Task.Delay(Math.Min(10_000, 1_000 << Math.Min(attempt, 4))).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_disposed || _desiredConversationId != conversationId)
                        {
                            return;
                        }
                    }
                    if (await JoinAsync(conversationId).ConfigureAwait(false))
                    {
                        Log?.Invoke("The conversation stream reconnected.");
                        return;
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    _reconnecting = false;
                }
            }
        }

        /// <summary>The result of a task, or a TimeoutException after the timeout.</summary>
        private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (task.IsCompleted)
            {
                return await task.ConfigureAwait(false);
            }
            using (var delayCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var delay = Task.Delay(timeout, delayCancel.Token);
                var finished = await Task.WhenAny(task, delay).ConfigureAwait(false);
                if (finished == task)
                {
                    delayCancel.Cancel();
                    return await task.ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException();
            }
        }
    }
}
