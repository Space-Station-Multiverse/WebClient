using System;
using System.Collections.Generic;
using System.Net;
using Lidgren.Network;

namespace SSMV.WebClient.Renderer;

/// <summary>
/// Browser (WASM) Lidgren socket shim: tunnels a client <see cref="NetPeer"/>'s UDP datagrams over
/// the WebSocket game channel (the real game protocol rides the pipe unchanged because the browser
/// runs the REAL NetManager/Lidgren — only the socket is swapped). Installed via
/// <see cref="NetSocketShimHub"/>; inbound datagrams are fed by <see cref="WebSocketTransport"/>.
/// </summary>
internal sealed class BrowserSocketShim : INetSocketShim
{
    private readonly object _lock = new();
    private readonly Queue<byte[]> _inbound = new();
    private int _sendLogs;

    public BrowserSocketShim(IPEndPoint remote)
    {
        RemoteEndPoint = remote;
    }

    public IPEndPoint RemoteEndPoint { get; }

    public bool HasData
    {
        get
        {
            lock (_lock)
                return _inbound.Count > 0;
        }
    }

    public int Send(byte[] data, int offset, int length)
    {
        if (_sendLogs < 6)
        {
            _sendLogs++;
            System.Console.WriteLine($"[ws] shim.Send({offset},{length}) called; remote={RemoteEndPoint}");
        }

        if (offset == 0 && length == data.Length)
        {
            WebSocketTransport.Send(data);
        }
        else
        {
            var slice = new byte[length];
            Array.Copy(data, offset, slice, 0, length);
            WebSocketTransport.Send(slice);
        }

        return length;
    }

    public int TryReceive(byte[] buffer, out IPEndPoint from)
    {
        byte[]? frame;
        lock (_lock)
        {
            if (_inbound.Count == 0)
            {
                from = RemoteEndPoint;
                return 0;
            }

            frame = _inbound.Dequeue();
        }

        if (frame.Length > buffer.Length)
        {
            from = RemoteEndPoint;
            return 0;
        }

        Array.Copy(frame, buffer, frame.Length);
        from = RemoteEndPoint;
        return frame.Length;
    }

    /// <summary>Feeds inbound datagrams from the WebSocket transport.</summary>
    public void Enqueue(byte[] frame)
    {
        lock (_lock)
        {
            // Drop stale frames if the peer can't keep up (the real stack re-acknowledges anyway).
            if (_inbound.Count > 4096)
                _inbound.Clear();
            _inbound.Enqueue(frame);
        }
    }
}
