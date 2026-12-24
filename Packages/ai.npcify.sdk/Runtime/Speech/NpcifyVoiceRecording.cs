using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Npcify.Sdk.Speech
{
    /// <summary>
    /// One recording of the player (docs/voice-input.md, Engine SDKs), from
    /// NpcifyCharacterRuntime.StartRecording. Give it the samples of the microphone with Push:
    /// they stream while the player speaks. FinishRecordingAsync gives the result.
    /// </summary>
    public sealed class NpcifyVoiceRecording
    {
        private const int FrameSamples = NpcifySpeechAudio.SampleRate / 10;
        private const int MinStreamSamples = (int)(NpcifySpeechAudio.SampleRate * NpcifySpeechAudio.MinHoldSeconds);

        private readonly object _gate = new object();
        private readonly List<short> _pcm = new List<short>();
        private readonly NpcifyPcmStream _converter = new NpcifyPcmStream();
        private readonly SemaphoreSlim _changed = new SemaphoreSlim(0);
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private int _framed;
        private bool _ended;

        internal NpcifyVoiceRecording(string conversationId, NpcifyListeningOptions options)
        {
            ConversationId = conversationId;
            Options = options;
        }

        internal string ConversationId { get; }
        internal NpcifyListeningOptions Options { get; }
        internal CancellationToken Cancelled => _cancel.Token;

        /// <summary>The recognition of the stream: its transcript, or null when it gave none.</summary>
        internal Task<NpcifySpeechTranscript> Stream { get; set; }

        /// <summary>The stream takes the audio. A stream that is not ready at the end does not start.</summary>
        internal bool Streams { get; private set; }

        /// <summary>Adds interleaved samples of the microphone. Audio after 30 seconds is dropped.</summary>
        public void Push(float[] samples, int channels, int sampleRate)
        {
            lock (_gate)
            {
                if (_ended)
                {
                    return;
                }
                _converter.Push(samples, channels, sampleRate, _pcm);
                if (_pcm.Count > NpcifySpeechAudio.MaxSamples)
                {
                    _pcm.RemoveRange(NpcifySpeechAudio.MaxSamples, _pcm.Count - NpcifySpeechAudio.MaxSamples);
                }
            }
            _changed.Release();
        }

        /// <summary>Discards the recording.</summary>
        public void Cancel()
        {
            // The cancel comes first: the stream must not take the end for the end of speech.
            _cancel.Cancel();
            End();
        }

        /// <summary>Ends the recording and gives all of its audio.</summary>
        internal short[] End()
        {
            short[] pcm;
            lock (_gate)
            {
                _ended = true;
                pcm = _pcm.ToArray();
            }
            _changed.Release();
            return pcm;
        }

        /// <summary>
        /// Waits for the first 0.3 s, so that a short press costs nothing. False when the
        /// recording ended before: then it does not stream.
        /// </summary>
        internal async Task<bool> BeginStreamAsync()
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_ended)
                    {
                        return false;
                    }
                    if (_pcm.Count >= MinStreamSamples)
                    {
                        Streams = true;
                        return true;
                    }
                }
                await _changed.WaitAsync(Cancelled).ConfigureAwait(false);
            }
        }

        /// <summary>The next 100 ms of audio, the rest after the end, then null.</summary>
        internal async Task<byte[]> NextFrameAsync()
        {
            while (true)
            {
                Cancelled.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    var count = Math.Min(FrameSamples, _pcm.Count - _framed);
                    if (count == FrameSamples || (_ended && count > 0))
                    {
                        var frame = new byte[count * 2];
                        Buffer.BlockCopy(_pcm.GetRange(_framed, count).ToArray(), 0, frame, 0, frame.Length);
                        _framed += count;
                        return frame;
                    }
                    if (_ended)
                    {
                        return null;
                    }
                }
                await _changed.WaitAsync(Cancelled).ConfigureAwait(false);
            }
        }
    }
}
