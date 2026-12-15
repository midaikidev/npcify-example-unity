using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Npcify.Sdk.Api
{
    /// <summary>One complete WebSocket message.</summary>
    public sealed class NpcifySocketMessage
    {
        public bool IsBinary;
        public string Text;
        public byte[] Data;
    }

    /// <summary>The WebSocket under <see cref="NpcifyConversationStream"/>; tests replace it.</summary>
    public interface INpcifySocketTransport : IDisposable
    {
        Task ConnectAsync(Uri uri, CancellationToken cancellationToken);

        Task SendTextAsync(string text, CancellationToken cancellationToken);

        /// <summary>One binary message: the attachment of a binary Socket.IO event.</summary>
        Task SendBinaryAsync(byte[] data, CancellationToken cancellationToken);

        /// <summary>One complete message, or null when the connection closed.</summary>
        Task<NpcifySocketMessage> ReceiveAsync(CancellationToken cancellationToken);

        void Abort();
    }

    /// <summary>The default transport: <see cref="ClientWebSocket"/> (not available on WebGL).</summary>
    public sealed class NpcifyClientWebSocketTransport : INpcifySocketTransport
    {
        private const int MaxMessageBytes = 16 * 1024 * 1024;
        private readonly ClientWebSocket _socket = new ClientWebSocket();
        private readonly byte[] _buffer = new byte[64 * 1024];

        public Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            _socket.Options.KeepAliveInterval = TimeSpan.Zero;
            return _socket.ConnectAsync(uri, cancellationToken);
        }

        public Task SendTextAsync(string text, CancellationToken cancellationToken)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
        }

        public Task SendBinaryAsync(byte[] data, CancellationToken cancellationToken)
        {
            return _socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, cancellationToken);
        }

        public async Task<NpcifySocketMessage> ReceiveAsync(CancellationToken cancellationToken)
        {
            using (var stream = new MemoryStream())
            {
                while (true)
                {
                    var result = await _socket.ReceiveAsync(new ArraySegment<byte>(_buffer), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return null;
                    }
                    stream.Write(_buffer, 0, result.Count);
                    if (stream.Length > MaxMessageBytes)
                    {
                        throw new InvalidDataException("The conversation stream sent a message that is too large.");
                    }
                    if (!result.EndOfMessage)
                    {
                        continue;
                    }
                    var data = stream.ToArray();
                    return result.MessageType == WebSocketMessageType.Binary
                        ? new NpcifySocketMessage { IsBinary = true, Data = data }
                        : new NpcifySocketMessage { Text = Encoding.UTF8.GetString(data) };
                }
            }
        }

        public void Abort()
        {
            _socket.Abort();
        }

        public void Dispose()
        {
            _socket.Dispose();
        }
    }
}
