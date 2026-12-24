using System;
using System.Threading;
using System.Threading.Tasks;
using Npcify.Sdk.Api;
using Npcify.Sdk.Speech;

namespace Npcify.Sdk.Character
{
    /// <summary>The recordings of the player (docs/voice-input.md, Engine SDKs).</summary>
    public sealed partial class NpcifyCharacterRuntime
    {
        /// <summary>
        /// Starts a recording: give it the samples of the microphone, then call
        /// FinishRecordingAsync or Cancel. In a conversation its audio streams while the player
        /// speaks. It needs the Voice mode.
        /// </summary>
        public NpcifyVoiceRecording StartRecording(NpcifyListeningOptions options = null)
        {
            RequireVoice();
            var recording = new NpcifyVoiceRecording(_conversationId, options ?? new NpcifyListeningOptions());
            if (!string.IsNullOrEmpty(_conversationId))
            {
                recording.Stream = StreamRecordingAsync(recording);
            }
            return recording;
        }

        /// <summary>
        /// Ends a recording, recognises it and, unless options.Send is false, sends its text as the
        /// player's message. Without a text from the stream, the recording goes to the server as
        /// one file (RecognizeAndReplyAsync). Less than 100 ms of audio sends nothing.
        /// </summary>
        public async Task<NpcifySpeechInputResult> FinishRecordingAsync(NpcifyVoiceRecording recording)
        {
            var pcm = recording.End();
            if (pcm.Length < NpcifySpeechAudio.SampleRate / 10)
            {
                recording.Cancel();
                return new NpcifySpeechInputResult();
            }
            var transcript = recording.Streams ? await recording.Stream : null;
            if (!string.IsNullOrEmpty(recording.ConversationId) && recording.ConversationId != _conversationId)
            {
                // The conversation ended meanwhile.
                return new NpcifySpeechInputResult();
            }
            return transcript != null
                ? ReplyWithTranscript(transcript, recording.Options, CancellationToken.None)
                : await RecognizeAndReplyAsync(NpcifySpeechAudio.EncodeWav(pcm), recording.Options);
        }

        private async Task<NpcifySpeechTranscript> StreamRecordingAsync(NpcifyVoiceRecording recording)
        {
            return await JoinStreamAsync(recording.ConversationId, CancellationToken.None)
                ? await _stream.RecognizeSpeechAsync(recording)
                : null;
        }

        private NpcifySpeechInputResult ReplyWithTranscript(
            NpcifySpeechTranscript transcript,
            NpcifyListeningOptions options,
            CancellationToken cancellationToken
        )
        {
            OnTranscript?.Invoke(transcript);
            var text = transcript.Text?.Trim() ?? string.Empty;
            var result = new NpcifySpeechInputResult
            {
                Text = text,
                Language = transcript.Language,
                DurationMs = transcript.DurationMs,
            };
            if (options.Send && text.Length > 0)
            {
                result.Sent = true;
                result.Turn = SendAsync(text, cancellationToken);
            }
            return result;
        }
    }
}
