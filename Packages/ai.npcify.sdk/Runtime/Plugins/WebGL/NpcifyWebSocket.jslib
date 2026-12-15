mergeInto(LibraryManager.library, {
  $NpcifySockets: { next: 1, entries: {} },
  NpcifySocketOpen__deps: ['$NpcifySockets'],
  NpcifySocketOpen: function (address) {
    var id = NpcifySockets.next++;
    var socket = new WebSocket(UTF8ToString(address));
    var queue = [];
    socket.binaryType = 'arraybuffer';
    socket.onmessage = function (event) {
      var text = typeof event.data === 'string';
      var bytes = text ? new TextEncoder().encode(event.data) : new Uint8Array(event.data);
      if (bytes.length > 16777216 || queue.length >= 1024) {
        socket.close();
        return;
      }
      queue.push({ bytes: bytes, text: text });
    };
    NpcifySockets.entries[id] = { socket: socket, queue: queue };
    return id;
  },
  NpcifySocketState__deps: ['$NpcifySockets'],
  NpcifySocketState: function (id) {
    var entry = NpcifySockets.entries[id];
    return entry ? entry.socket.readyState : 3;
  },
  NpcifySocketSend__deps: ['$NpcifySockets'],
  NpcifySocketSend: function (id, ptr, length, text) {
    var entry = NpcifySockets.entries[id];
    if (!entry || entry.socket.readyState !== 1) return 0;
    var bytes = HEAPU8.subarray(ptr, ptr + length);
    entry.socket.send(text ? new TextDecoder().decode(bytes) : bytes);
    return 1;
  },
  NpcifySocketPeek__deps: ['$NpcifySockets'],
  NpcifySocketPeek: function (id) {
    var entry = NpcifySockets.entries[id];
    var message = entry && entry.queue[0];
    if (!message) return 0;
    return (message.bytes.length + 1) * (message.text ? 1 : -1);
  },
  NpcifySocketRead__deps: ['$NpcifySockets'],
  NpcifySocketRead: function (id, ptr) {
    HEAPU8.set(NpcifySockets.entries[id].queue.shift().bytes, ptr);
  },
  NpcifySocketClose__deps: ['$NpcifySockets'],
  NpcifySocketClose: function (id) {
    var entry = NpcifySockets.entries[id];
    if (!entry) return;
    delete NpcifySockets.entries[id];
    entry.socket.onmessage = null;
    entry.socket.close();
  },
});
