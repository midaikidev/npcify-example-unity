using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Npcify.Sdk.Api
{
    /// <summary>
    /// A final player line error. Status 0: the line has no result of the server (for example
    /// <c>ACTOR_LINE_TIMEOUT</c>, or a connection that did not come back in time).
    /// </summary>
    public sealed class NpcifyLineException : Exception
    {
        public int Status { get; }
        public NpcifyLineException(int status, string code) : base(code) { Status = status; }
    }

    /// <summary>
    /// The time rules of one waiting line: the web SDK's line clock for a shown page (ADR 0018).
    /// The line ends after its limit from the send (120 s by default); a refused connect and a
    /// busy turn end it after the tries of 25 s. Tests give their own clock.
    /// </summary>
    internal sealed class NpcifyLineClock
    {
        internal static readonly TimeSpan RefusedTime = TimeSpan.FromSeconds(25);
        private static readonly int[] Delays = { 500, 1000, 2000, 4000 };
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly DateTimeOffset _ends;
        private DateTimeOffset? _refusedSince;
        private DateTimeOffset? _busySince;

        public NpcifyLineClock(TimeSpan limit, Func<DateTimeOffset> now = null,
            Func<TimeSpan, CancellationToken, Task> delay = null)
        {
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _delay = delay ?? ((span, token) => Task.Delay(span, token));
            _ends = _now() + limit;
        }

        /// <summary>The delay before try <paramref name="attempt"/> (1 or more): 0.5, 1, 2 and 4 s, then 8 s.</summary>
        public static TimeSpan Delay(int attempt) =>
            TimeSpan.FromMilliseconds(attempt <= 1 ? Delays[0] : attempt <= Delays.Length ? Delays[attempt - 1] : 8000);

        public Task WaitAsync(int attempt, CancellationToken token) => _delay(Delay(attempt), token);

        public TimeSpan Remaining => _ends - _now();

        public bool Overdue => _now() >= _ends;

        /// <summary>A refused connect before try <paramref name="attempt"/> + 1: true when the line ends now.</summary>
        public bool Refused(int attempt) => Exceeded(ref _refusedSince, attempt);

        /// <summary>A busy turn (409, 502 to 504): true when the line ends now.</summary>
        public bool Busy(int attempt) => Exceeded(ref _busySince, attempt);

        public void Connected() => _refusedSince = null;

        private bool Exceeded(ref DateTimeOffset? since, int attempt)
        {
            var now = _now();
            since ??= now;
            return now + Delay(attempt + 1) - since.Value > RefusedTime;
        }
    }

    /// <summary>Player role of one joined Socket.IO connection. Shared by Unity and VRChat.</summary>
    public sealed class NpcifyActorPlayer
    {
        /// <summary>More tries than the line clock allows: its time bounds end a line first.</summary>
        public const int DefaultRetries = 20;
        private static readonly TimeSpan ConnectAckTime = TimeSpan.FromSeconds(20);
        private static readonly string[] RefusedConnectCodes = { "ACTOR_CAPACITY", "ACTOR_HOST_EXISTS", "ACTOR_STAGE_ACTIVE" };
        private readonly Func<string, string, CancellationToken, Task<string>> _request;
        private readonly string _conversationId;
        private readonly string _integration;
        private readonly SemaphoreSlim _connecting = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, TaskCompletionSource<byte[]>> _pending =
            new Dictionary<string, TaskCompletionSource<byte[]>>(StringComparer.OrdinalIgnoreCase);
        private string _sessionId;
        private string _renderSessionId;
        private bool _closed;

        public NpcifyActorPlayer(string conversationId, string integration,
            Func<string, string, CancellationToken, Task<string>> request)
        {
            _conversationId = conversationId;
            _integration = integration;
            _request = request;
        }

        /// <summary>
        /// Sends a line, and again with the same request ID (and the same content, including the
        /// original parent) after a lost socket or session, a <c>not_current</c> receipt or a busy
        /// turn: the server gives the running or the stored turn, with no second charge. The line
        /// ends with its result, a refusal, the host's own close, <paramref name="timeout"/> from the
        /// send (120 s by default), or <paramref name="retries"/> new tries.
        /// </summary>
        public static Task<byte[]> SendAsync(Func<CancellationToken, Task<NpcifyActorPlayer>> joinedPlayer,
            string requestId, string text, string fields, string renderSessionId, TimeSpan timeout,
            int retries, Action<int> onRetry, CancellationToken cancellationToken)
        {
            return SendAsync(joinedPlayer, requestId, text, fields, renderSessionId, retries, onRetry,
                new NpcifyLineClock(timeout), cancellationToken);
        }

        internal static async Task<byte[]> SendAsync(Func<CancellationToken, Task<NpcifyActorPlayer>> joinedPlayer,
            string requestId, string text, string fields, string renderSessionId, int retries,
            Action<int> onRetry, NpcifyLineClock clock, CancellationToken cancellationToken)
        {
            var content = "{\"kind\":\"line\",\"requestId\":" + NpcifySocketIo.JsonString(requestId) +
                ",\"text\":" + NpcifySocketIo.JsonString(text) + ",\"incrementalPlayback\":true" + fields + "}";
            var failure = "ACTOR_CONNECTION_FAILED";
            NpcifyLineException busy = null;
            for (var attempt = 0; ; ++attempt)
            {
                if (attempt > 0)
                {
                    onRetry?.Invoke(attempt);
                    await clock.WaitAsync(attempt, cancellationToken).ConfigureAwait(false);
                    if (clock.Overdue) throw busy ?? new NpcifyLineException(0, failure);
                }
                var submitted = false;
                // The line ends with the cause of its last try: a busy turn only if the last try was one.
                busy = null;
                try
                {
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        var remaining = clock.Remaining;
                        limit.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1));
                        var player = await joinedPlayer(limit.Token).ConfigureAwait(false);
                        if (player != null)
                        {
                            submitted = true;
                            return await player.SubmitAsync(requestId, content, renderSessionId, clock, limit.Token)
                                .ConfigureAwait(false);
                        }
                        failure = "ACTOR_CONNECTION_FAILED";
                    }
                }
                catch (NpcifyLineException error) when (!cancellationToken.IsCancellationRequested)
                {
                    if (IsBusy(error))
                    {
                        if (clock.Busy(attempt)) throw;
                        busy = error;
                    }
                    else if (error.Status != 0)
                    {
                        throw;
                    }
                    else if (Array.IndexOf(RefusedConnectCodes, error.Message) >= 0)
                    {
                        if (clock.Refused(attempt)) throw;
                        failure = error.Message;
                    }
                    else
                    {
                        failure = error.Message;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    failure = submitted ? "ACTOR_LINE_TIMEOUT" : "ACTOR_CONNECTION_FAILED";
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested && Transient(error))
                {
                    failure = "ACTOR_CONNECTION_FAILED";
                }
                if (clock.Overdue || attempt >= retries)
                {
                    throw busy ?? new NpcifyLineException(0, failure);
                }
            }
        }

        private static bool IsBusy(NpcifyLineException error)
        {
            return error.Message != "TURN_INTERRUPTED" &&
                (error.Status == 409 || error.Status == 502 || error.Status == 503 || error.Status == 504);
        }

        private static bool Transient(Exception error)
        {
            return error is TimeoutException || error is System.Net.WebSockets.WebSocketException ||
                error is System.IO.IOException;
        }

        /// <summary>The code of a refused line (ADR 0018).</summary>
        private static NpcifyLineException Refusal(string reason)
        {
            if (reason == "too_long") return new NpcifyLineException(400, "ACTOR_LINE_TOO_LONG");
            return reason == "access"
                ? new NpcifyLineException(403, "ACTOR_ACCESS_DENIED")
                : new NpcifyLineException(400, "ACTOR_LINE_REFUSED");
        }

        private string Reference(string sessionId)
        {
            return "{\"conversationId\":" + NpcifySocketIo.JsonString(_conversationId) +
                ",\"sessionId\":" + NpcifySocketIo.JsonString(sessionId);
        }

        private async Task<string> ConnectAsync(string render, NpcifyLineClock clock, CancellationToken token)
        {
            await _connecting.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_pending)
                {
                    if (_closed) throw new NpcifyLineException(0, "ACTOR_CONNECTION_FAILED");
                    if (_sessionId != null)
                    {
                        if (render != _renderSessionId) throw new NpcifyLineException(400, "RENDER_SESSION_CHANGED");
                        return _sessionId;
                    }
                }
                var connect = "{\"conversationId\":" + NpcifySocketIo.JsonString(_conversationId) +
                    ",\"player\":true,\"integration\":" + NpcifySocketIo.JsonString(_integration) +
                    (string.IsNullOrEmpty(render) ? "" : ",\"renderSessionId\":" + NpcifySocketIo.JsonString(render)) + "}";
                string reply;
                using (var answer = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    // A connect checks access and takes the lease: it gets more time than a request.
                    answer.CancelAfter(ConnectAckTime);
                    try
                    {
                        reply = await _request("actor:connect", connect, answer.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new NpcifyLineException(0, "ACTOR_CONNECTION_FAILED");
                    }
                }
                var id = NpcifySocketIo.ReadStringField(reply, "sessionId");
                if (!NpcifySocketIo.ReadTrue(reply, "ok") || string.IsNullOrEmpty(id) ||
                    NpcifySocketIo.ReadStringField(reply, "conversationId") != _conversationId)
                {
                    var code = NpcifySocketIo.ReadStringField(reply, "error") ?? "ACTOR_CONNECTION_FAILED";
                    throw new NpcifyLineException(code == "ACTOR_ACCESS_DENIED" ? 403 :
                        code == "ACTOR_INVALID_INPUT" ? 400 : 0, code);
                }
                clock.Connected();
                lock (_pending)
                {
                    if (_closed) throw new NpcifyLineException(0, "ACTOR_CONNECTION_FAILED");
                    _sessionId = id;
                    _renderSessionId = render;
                }
                _ = SyncAsync(id);
                return id;
            }
            finally { _connecting.Release(); }
        }

        private async Task SyncAsync(string id)
        {
            try
            {
                for (long sequence = 1; ; ++sequence)
                {
                    lock (_pending) { if (_sessionId != id) return; }
                    var state = Reference(id) + ",\"sequence\":" + sequence +
                        ",\"observedAt\":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                        ",\"cognitiveLoad\":0,\"activeEntityCount\":1,\"stagingId\":null,\"lastCommandSequence\":0}";
                    var ack = await _request("actor:state_sync", state, CancellationToken.None).ConfigureAwait(false);
                    if (!NpcifySocketIo.ReadTrue(ack, "accepted")) break;
                    await Task.Delay(2000).ConfigureAwait(false);
                }
            }
            catch (Exception) { /* The waiting line, or the next one, connects again. */ }
            Reset(id, "ACTOR_CONNECTION_FAILED");
        }

        private async Task<byte[]> SubmitAsync(string key, string content, string render, NpcifyLineClock clock,
            CancellationToken token)
        {
            var id = await ConnectAsync(render, clock, token).ConfigureAwait(false);
            var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pending)
            {
                if (_sessionId != id) throw new NpcifyLineException(0, "ACTOR_CONNECTION_FAILED");
                _pending.Add(key, completion);
            }
            try
            {
                using (token.Register(() => completion.TrySetCanceled()))
                {
                    var body = Reference(id) + ",\"modality\":\"text\",\"eventId\":" + NpcifySocketIo.JsonString(key) +
                        ",\"occurredAt\":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                        ",\"actorId\":\"line:player\",\"actorName\":\"Player\",\"salience\":1,\"ttlMs\":60000," +
                        "\"content\":" + content + "}";
                    // A recovered result can arrive before the receipt.
                    var receipt = _request("actor:perception", body, token);
                    if (await Task.WhenAny(completion.Task, receipt).ConfigureAwait(false) == receipt &&
                        !completion.Task.IsCompleted)
                    {
                        var json = await receipt.ConfigureAwait(false);
                        if (!NpcifySocketIo.ReadTrue(json, "ok"))
                        {
                            Reset(id, "ACTOR_CONNECTION_FAILED");
                        }
                        else if (!NpcifySocketIo.ReadTrue(json, "accepted"))
                        {
                            var reason = NpcifySocketIo.ReadStringField(json, "reason");
                            // A session that closed or that another one replaced: the line connects
                            // again and goes again with its request ID (ADR 0018).
                            if (reason != "not_current") throw Refusal(reason);
                            Reset(id, "ACTOR_CONNECTION_FAILED");
                        }
                    }
                    return await completion.Task.ConfigureAwait(false);
                }
            }
            finally { lock (_pending) _pending.Remove(key); }
        }

        public void Receive(string name, string json, byte[] bytes)
        {
            var id = NpcifySocketIo.ReadStringField(json, "sessionId");
            if (string.IsNullOrEmpty(id) || NpcifySocketIo.ReadStringField(json, "conversationId") != _conversationId) return;
            if (name == "actor:error" || (name == "actor:status" && NpcifySocketIo.ReadStringField(json, "state") == "stopped"))
            {
                Reset(id, NpcifySocketIo.ReadStringField(json, "code") ?? "ACTOR_CONNECTION_FAILED");
                return;
            }
            if (name != "actor:line_result") return;
            var key = NpcifySocketIo.ReadStringField(json, "requestId");
            TaskCompletionSource<byte[]> result;
            lock (_pending)
            {
                // A socket gets each request's result once, with the session of its first delivery:
                // after a new connect on the same socket that is the earlier session (ADR 0018). A
                // waiting line takes its result by its request ID.
                if (key == null || !_pending.TryGetValue(key, out result)) return;
            }
            if (bytes != null && NpcifySocketIo.ReadTrue(json, "ok")) result.TrySetResult(bytes);
            else result.TrySetException(new NpcifyLineException((int)NpcifySocketIo.ReadNumber(json, "status", 500),
                NpcifySocketIo.ReadStringField(json, "message") ?? "ACTOR_LINE_FAILED"));
        }

        /// <summary>The connection closed: a waiting line goes again on the next one.</summary>
        public void Close() => Reset(null, "ACTOR_CONNECTION_FAILED");

        private void Reset(string id, string code)
        {
            lock (_pending)
            {
                if (id != null && _sessionId != id) return;
                if (id == null) _closed = true;
                _sessionId = null;
                foreach (var result in _pending.Values)
                    result.TrySetException(new NpcifyLineException(0, code));
                _pending.Clear();
            }
        }
    }
}
