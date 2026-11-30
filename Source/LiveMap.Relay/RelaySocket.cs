using System;
using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.LiveMap.Relay
{
    internal enum ReceivedKind { Binary, Text, Close, TooBig, Failed }

    /// <summary>One received WebSocket message. <see cref="Buffer"/> is pooled: call <see cref="Dispose"/> once decoded.</summary>
    internal struct Received : IDisposable
    {
        public ReceivedKind Kind;
        public byte[] Buffer;
        public int Length;
        public int? CloseStatus;

        public ReadOnlyMemory<byte> Data => Buffer.AsMemory(0, Length);

        public void Dispose()
        {
            if (Buffer != null)
            {
                ArrayPool<byte>.Shared.Return(Buffer);
                Buffer = null;
            }
        }
    }

    /// <summary>
    /// A server-side WebSocket with the relay's rules: messages assembled into pooled buffers that grow with the data actually received
    /// and never past the direction's limit (a larger message is refused as soon as it passes the limit, without reading the rest), one
    /// sender at a time, and a close that never blocks: the close frame is sent with a deadline and the socket is aborted if the peer does
    /// not finish the closing handshake in time.
    /// </summary>
    internal sealed class RelaySocket
    {
        private const int InitialBuffer = 4096;
        private readonly WebSocket _ws;
        private readonly SemaphoreSlim _send = new SemaphoreSlim(1, 1);
        private readonly TaskCompletionSource _receiveEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _graceMs;
        private int _closing;
        private long _sendStartedAt;

        public RelaySocket(WebSocket ws, int graceMs)
        {
            _ws = ws;
            _graceMs = graceMs;
        }

        public bool Closing => Volatile.Read(ref _closing) != 0;
        public int? CloseCodeSent { get; private set; }
        public WebSocketState State => _ws.State;

        /// <summary>When the send in progress started (monotonic ms), or 0 when no send is in progress.</summary>
        public long SendStartedAt => Volatile.Read(ref _sendStartedAt);

        public async Task<Received> ReceiveAsync(int maxBytes, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(InitialBuffer, maxBytes + 1));
            int length = 0;
            try
            {
                while (true)
                {
                    if (length == buffer.Length)
                    {
                        int size = (int)Math.Min((long)buffer.Length * 2, maxBytes + 1L);
                        var bigger = ArrayPool<byte>.Shared.Rent(size);
                        Array.Copy(buffer, bigger, length);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = bigger;
                    }

                    var r = await _ws.ReceiveAsync(buffer.AsMemory(length, Math.Min(buffer.Length, maxBytes + 1) - length), ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        int? status = _ws.CloseStatus.HasValue ? (int)_ws.CloseStatus.Value : null;
                        if (_ws.State == WebSocketState.CloseReceived)
                        {
                            // The peer started the close: answer it, then the connection is over.
                            _ = AnswerCloseAsync();
                        }

                        ArrayPool<byte>.Shared.Return(buffer);
                        return new Received { Kind = ReceivedKind.Close, CloseStatus = status };
                    }

                    if (r.MessageType == WebSocketMessageType.Text)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        return new Received { Kind = ReceivedKind.Text };
                    }

                    length += r.Count;
                    if (length > maxBytes)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        return new Received { Kind = ReceivedKind.TooBig };
                    }

                    if (r.EndOfMessage)
                    {
                        return new Received { Kind = ReceivedKind.Binary, Buffer = buffer, Length = length };
                    }
                }
            }
            catch (Exception e) when (e is WebSocketException || e is IOException || e is OperationCanceledException || e is ObjectDisposedException)
            {
                // Includes frames with reserved bits set: the WebSocket implementation answers them with close 1002 itself.
                ArrayPool<byte>.Shared.Return(buffer);
                return new Received { Kind = ReceivedKind.Failed };
            }
        }

        private async Task AnswerCloseAsync()
        {
            if (Interlocked.Exchange(ref _closing, 1) != 0)
            {
                return;
            }

            await SendCloseAsync(_ws.CloseStatus ?? WebSocketCloseStatus.NormalClosure, "").ConfigureAwait(false);
        }

        /// <summary>Sends one binary message. False when the socket is closing or failed.</summary>
        public async Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (Closing)
            {
                return false;
            }

            try
            {
                await _send.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            try
            {
                if (Closing || _ws.State != WebSocketState.Open)
                {
                    return false;
                }

                Volatile.Write(ref _sendStartedAt, Math.Max(1, Environment.TickCount64));
                await _ws.SendAsync(data, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception e) when (e is WebSocketException || e is IOException || e is OperationCanceledException || e is ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                Volatile.Write(ref _sendStartedAt, 0);
                _send.Release();
            }
        }

        /// <summary>Starts closing with a code and a short reason (never data from the peer). Idempotent; never blocks the caller.</summary>
        public void Close(int code, string reason)
        {
            if (Interlocked.Exchange(ref _closing, 1) != 0)
            {
                return;
            }

            CloseCodeSent = code;
            _ = Task.Run(async () =>
            {
                await SendCloseAsync((WebSocketCloseStatus)code, reason).ConfigureAwait(false);
                await Task.WhenAny(_receiveEnded.Task, Task.Delay(_graceMs)).ConfigureAwait(false);
                Abort();
            });
        }

        private async Task SendCloseAsync(WebSocketCloseStatus status, string reason)
        {
            reason ??= "";
            if (Encoding.UTF8.GetByteCount(reason) > 120)
            {
                reason = reason.Substring(0, 40);
            }

            try
            {
                if (await _send.WaitAsync(_graceMs).ConfigureAwait(false))
                {
                    try
                    {
                        if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseReceived)
                        {
                            using var deadline = new CancellationTokenSource(_graceMs);
                            await _ws.CloseOutputAsync(status, reason, deadline.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        _send.Release();
                    }
                }
                else
                {
                    Abort(); // a send has been stuck for the whole grace period
                }
            }
            catch (Exception e) when (e is WebSocketException || e is IOException || e is OperationCanceledException || e is ObjectDisposedException)
            {
                Abort();
            }
        }

        /// <summary>
        /// The receive loop has ended. When this side started a close, the rest of the input is read and discarded until the peer's close
        /// frame arrives (or the close task aborts the socket after the grace period), so that the close frame is delivered before the
        /// connection goes away.
        /// </summary>
        public async Task ReceiveEndedAsync()
        {
            if (CloseCodeSent != null)
            {
                var scratch = new byte[1024];
                try
                {
                    while (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseSent)
                    {
                        var r = await _ws.ReceiveAsync(scratch.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close)
                        {
                            break;
                        }
                    }
                }
                catch (Exception e) when (e is WebSocketException || e is IOException || e is OperationCanceledException || e is ObjectDisposedException)
                {
                    // aborted after the grace period, or the peer went away
                }
            }

            _receiveEnded.TrySetResult();
        }

        public void Abort()
        {
            Interlocked.Exchange(ref _closing, 1);
            try { _ws.Abort(); } catch (Exception) { /* already gone */ }
        }
    }
}
