using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Npcify.Sdk.Protocol;
using Npcify.Sdk.Speech;

namespace Npcify.Sdk.Api
{
    /// <summary>Streamed voice input on the conversation stream (docs/voice-input.md, Streaming).</summary>
    public sealed partial class NpcifyConversationStream
    {
        private const int SpeechStopTimeoutMs = 20_000;

        // The server has one speech session for each socket: the next recording starts after the
        // start or the cancel of the last one.
        private readonly SemaphoreSlim _speech = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Recognises a recording while it is made (speech:start, speech:audio, speech:stop). It
        /// starts no turn. Gives null when the server gave no text for any reason: not joined, a
        /// lost connection, a timeout or a refusal. Then the caller uploads the recording.
        /// </summary>
        internal async Task<NpcifySpeechTranscript> RecognizeSpeechAsync(NpcifyVoiceRecording recording)
        {
            await _speech.WaitAsync(recording.Cancelled).ConfigureAwait(false);
            try
            {
                if (!await recording.BeginStreamAsync().ConfigureAwait(false))
                {
                    return null;
                }
                Connection connection;
                lock (_gate)
                {
                    connection = _joinedConversationId == Normalize(recording.ConversationId) ? _connection : null;
                }
                return connection == null ? null : await StreamSpeechAsync(connection, recording).ConfigureAwait(false);
            }
            catch (Exception error) when (!recording.Cancelled.IsCancellationRequested)
            {
                Log?.Invoke("The speech stream failed: " + error.Message);
                return null;
            }
            finally
            {
                _speech.Release();
            }
        }

        private async Task<NpcifySpeechTranscript> StreamSpeechAsync(Connection connection, NpcifyVoiceRecording recording)
        {
            var language = string.IsNullOrWhiteSpace(recording.Options.Language)
                ? string.Empty
                : ",\"language\":" + NpcifySocketIo.JsonString(recording.Options.Language.Trim());
            var started = await SpeechRequestAsync(
                connection,
                "speech:start",
                "{\"conversationId\":" + NpcifySocketIo.JsonString(recording.ConversationId) +
                ",\"requestId\":\"" + Guid.NewGuid().ToString("D") + "\",\"send\":false" + language +
                ",\"format\":{\"encoding\":\"pcm_s16le\",\"sampleRate\":16000,\"channels\":1}}",
                TimeoutMs).ConfigureAwait(false);
            if (started == null)
            {
                return null;
            }
            var session = "{\"sessionId\":" + NpcifySocketIo.JsonString(started["sessionId"] as string);
            try
            {
                byte[] frame;
                for (var sequence = 0; (frame = await recording.NextFrameAsync().ConfigureAwait(false)) != null; sequence++)
                {
                    var header = "451-[\"speech:audio\"," + session + ",\"sequence\":" +
                                 sequence.ToString(CultureInfo.InvariantCulture) + ",\"audio\":{\"_placeholder\":true,\"num\":0}}]";
                    if (!await SendBinaryEventAsync(connection, header, frame, CancellationToken.None).ConfigureAwait(false))
                    {
                        return null;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                await SendAsync(connection, NpcifySocketIo.Event("speech:cancel", session + "}"), CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            var recognised = await SpeechRequestAsync(connection, "speech:stop", session + "}", SpeechStopTimeoutMs).ConfigureAwait(false);
            return recognised == null
                ? null
                : new NpcifySpeechTranscript
                {
                    Text = recognised["text"] as string ?? string.Empty,
                    Language = recognised["language"] as string,
                    DurationMs = recognised["durationMs"] is double durationMs ? (int)durationMs : 0,
                };
        }

        /// <summary>The data of an accepted request; null without an answer or for a refusal.</summary>
        private async Task<Dictionary<string, object>> SpeechRequestAsync(Connection connection, string eventName, string json, int timeoutMs)
        {
            var reply = await RequestAsync(connection, eventName, json, CancellationToken.None, timeoutMs).ConfigureAwait(false);
            if (reply == null)
            {
                Log?.Invoke(eventName + " got no answer.");
                return null;
            }
            if (NpcifySocketIo.ReadTrue(reply, "ok") && NpcifyJson.TryParse(reply) is List<object> arguments &&
                arguments[0] is Dictionary<string, object> body)
            {
                return body["data"] as Dictionary<string, object>;
            }
            Log?.Invoke(eventName + " was refused: " + NpcifySocketIo.ReadStringField(reply, "error"));
            return null;
        }
    }
}
