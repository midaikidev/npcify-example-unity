#if UNITY_WEBGL && !UNITY_EDITOR
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Npcify.Sdk.Api
{
    /// <summary>WebGL uses the browser socket with the same Engine.IO packet reader.</summary>
    internal sealed class NpcifyBrowserSocket : INpcifySocketTransport
    {
        [DllImport("__Internal")] private static extern int NpcifySocketOpen(string address);
        [DllImport("__Internal")] private static extern int NpcifySocketState(int id);
        [DllImport("__Internal")] private static extern int NpcifySocketSend(int id, byte[] data, int length, int text);
        [DllImport("__Internal")] private static extern int NpcifySocketPeek(int id);
        [DllImport("__Internal")] private static extern void NpcifySocketRead(int id, [Out] byte[] data);
        [DllImport("__Internal")] private static extern void NpcifySocketClose(int id);
        private int _id;

        public async Task ConnectAsync(Uri uri, CancellationToken token)
        {
            _id = NpcifySocketOpen(uri.AbsoluteUri);
            while (NpcifySocketState(_id) == 0)
            {
                token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            if (NpcifySocketState(_id) != 1) throw new IOException("Failed to open WebSocket.");
        }

        public Task SendTextAsync(string text, CancellationToken token) => Send(Encoding.UTF8.GetBytes(text), 1, token);
        public Task SendBinaryAsync(byte[] data, CancellationToken token) => Send(data, 0, token);

        private Task Send(byte[] data, int text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (NpcifySocketSend(_id, data, data.Length, text) == 0) throw new IOException("WebSocket closed.");
            return Task.CompletedTask;
        }

        public async Task<NpcifySocketMessage> ReceiveAsync(CancellationToken token)
        {
            int next;
            while ((next = NpcifySocketPeek(_id)) == 0)
            {
                if (NpcifySocketState(_id) != 1) return null;
                token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            var data = new byte[Math.Abs(next) - 1];
            NpcifySocketRead(_id, data);
            return next > 0 ? new NpcifySocketMessage { Text = Encoding.UTF8.GetString(data) }
                : new NpcifySocketMessage { IsBinary = true, Data = data };
        }

        public void Abort()
        {
            NpcifySocketClose(_id);
            _id = 0;
        }
        public void Dispose() => Abort();
    }
}
#endif
