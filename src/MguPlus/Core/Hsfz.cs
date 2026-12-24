using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;

namespace MguPlus.Core
{
    /// <summary>Errors of the ENET (HSFZ) layer (mgu7/hsfz.py HsfzError).</summary>
    public class HsfzError : Exception
    {
        public HsfzError(string message) : base(message)
        {
        }
    }

    /// <summary>A negative or unexpected UDS response (mgu7/hsfz.py UdsReject).</summary>
    public sealed class UdsReject : HsfzError
    {
        public int Sid { get; }
        public int Nrc { get; }

        public UdsReject(string message, int sid = 0, int nrc = 0) : base(message)
        {
            Sid = sid;
            Nrc = nrc;
        }
    }

    /// <summary>
    /// One HSFZ frame: u32 length of [src][dst][payload], u16 type, src, dst, payload (mgu7/hsfz.py class T).
    /// </summary>
    public sealed class HFrameRaw
    {
        public int Type { get; }
        public byte Src { get; }
        public byte Dst { get; }
        public byte[] Payload { get; }

        public HFrameRaw(int type, byte src, byte dst, byte[] payload)
        {
            Type = type;
            Src = src;
            Dst = dst;
            Payload = payload;
        }

        public byte[] Raw()
        {
            int body = 2 + Payload.Length;
            if (body > Hsfz.MaxFrame)
            {
                throw new HsfzError("HSFZ frame exceeds the supported size.");
            }
            var f = new byte[6 + body];
            f[0] = (byte)(body >> 24);
            f[1] = (byte)(body >> 16);
            f[2] = (byte)(body >> 8);
            f[3] = (byte)body;
            f[4] = (byte)(Type >> 8);
            f[5] = (byte)Type;
            f[6] = Src;
            f[7] = Dst;
            Array.Copy(Payload, 0, f, 8, Payload.Length);
            return f;
        }

        public static HFrameRaw Parse(byte[] data, int offset, int count)
        {
            if (count < 8)
            {
                throw new HsfzError("HSFZ frame is shorter than its header.");
            }
            uint length = ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
            int type = (data[offset + 4] << 8) | data[offset + 5];
            if (length < 2 || length > Hsfz.MaxFrame)
            {
                throw new HsfzError("HSFZ frame contains an invalid body length.");
            }
            if (count != 6 + length)
            {
                throw new HsfzError("HSFZ frame length does not match its header.");
            }
            var payload = new byte[length - 2];
            Array.Copy(data, offset + 8, payload, 0, payload.Length);
            return new HFrameRaw(type, data[offset + 6], data[offset + 7], payload);
        }

        /// <summary>Total length of the frame whose header starts at offset (mgu7/hsfz.py T.total_length).</summary>
        public static int TotalLength(byte[] data, int offset, int available)
        {
            if (available < 6)
            {
                throw new HsfzError("The ENET gateway returned a truncated HSFZ header.");
            }
            uint length = ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
            if (length < 2 || length > Hsfz.MaxFrame)
            {
                throw new HsfzError("The ENET gateway returned an invalid HSFZ frame length.");
            }
            return 6 + (int)length;
        }
    }

    /// <summary>A UDS payload with its negative-response fields (mgu7/hsfz.py class X).</summary>
    public sealed class Uds
    {
        public byte[] Data { get; }
        public bool Negative { get; }
        public int Sid { get; }
        public int Nrc { get; }

        public Uds(byte[]? payload)
        {
            Data = payload ?? Array.Empty<byte>();
            Negative = Data.Length >= 3 && Data[0] == 0x7F;
            if (Negative)
            {
                Sid = Data[1];
                Nrc = Data[2];
            }
        }

        public bool IsPending
        {
            get { return Negative && Nrc == 0x78; }
        }

        /// <summary>Positive answer to this request (the whole request: the echoed identifier is checked too).</summary>
        public void Require(byte[] request)
        {
            Require(request.Length > 0 ? request[0] : 0, request);
        }

        /// <summary>Positive answer to this service id (no echo check).</summary>
        public void Require(int requestSid)
        {
            Require(requestSid, null);
        }

        private void Require(int requestSid, byte[]? payload)
        {
            if (Data.Length == 0)
            {
                throw new UdsReject("The ECU returned an empty UDS response.", requestSid, 0);
            }
            if (Negative)
            {
                throw new UdsReject("The ECU rejected service 0x" + Sid.ToString("X2") + " with NRC 0x" + Nrc.ToString("X2") + ".", Sid, Nrc);
            }
            int expected = (requestSid + 64) & 255;
            if (Data[0] != expected)
            {
                throw new UdsReject("Unexpected UDS response service 0x" + Data[0].ToString("X2") + "; expected 0x" + expected.ToString("X2") + ".", requestSid, 0);
            }
            if (payload != null)
            {
                Hsfz.CheckEcho(Data, payload);
            }
        }
    }

    /// <summary>Receive window of a request (mgu7/hsfz.py class Profile).</summary>
    public sealed class Profile
    {
        public string Name { get; }
        public int OverallMs { get; }
        public int QuietMs { get; }

        /// <summary>Slice of one wait, in microseconds (Python slice_us is given in ms and multiplied by 1000).</summary>
        public int SliceUs { get; }
        public int SleepMs { get; }
        public bool RequireComplete { get; }

        public Profile(string name, int overallMs, int quietMs, int sliceMs, int sleepMs, bool requireComplete = false)
        {
            Name = name;
            OverallMs = overallMs;
            QuietMs = quietMs;
            SliceUs = sliceMs * 1000;
            SleepMs = sleepMs;
            RequireComplete = requireComplete;
        }
    }

    /// <summary>One awaited answer (mgu7/hsfz.py class Response).</summary>
    public sealed class Response
    {
        public HFrameRaw? Frame { get; }
        public Uds? Payload { get; }
        public int Pending { get; }
        public bool Timeout { get; }

        public Response(HFrameRaw? frame, int pending, bool timeout)
        {
            Frame = frame;
            Payload = frame != null ? new Uds(frame.Payload) : null;
            Pending = pending;
            Timeout = timeout;
        }

        public int Type
        {
            get { return Frame?.Type ?? 0; }
        }
    }

    /// <summary>Constants and helpers of mgu7/hsfz.py.</summary>
    public static class Hsfz
    {
        public const int EnetPort = 6801;
        public const byte Tester = 244;
        public const byte Mgu = 99;
        public const byte Gateway = 223;
        public const int TypeDiag = 1;
        public const int TypeEcho = 2;
        public const int TypeReject = 255;
        /// <summary>The gateway asks whether the tester is still there.</summary>
        public const int TypeAlive = 0x12;
        public const int TypeAliveReply = 0x13;
        public const int MaxFrame = 1048576;
        public const string DefaultGateway = "169.254.0.2";

        public static readonly Profile PMain = new Profile("delphi-main", 8001, 251, 100, 0);
        public static readonly Profile PReadIp = new Profile("delphi-read-ip", 2001, 201, 50, 0);
        public static readonly Profile PAdvanced = new Profile("delphi-advanced", 10000, 300, 60, 1, true);
        public static readonly Profile PSvk = new Profile("delphi-svk", 10000, 300, 60, 0);
        public static readonly Profile PIstep = new Profile("delphi-istep", 5001, 301, 50, 0);
        public static readonly Profile PFa = new Profile("delphi-fa", 6000, 1200, 100, 0);
        public static readonly Profile PFlashTail = new Profile("flash-functional-tail", 15000, 251, 100, 0, true);
        public static readonly Profile PNbtClose = new Profile("nbt-ssh-close", 6001, 151, 100, 0);

        /// <summary>Bytes after the service id that a positive answer echoes (mgu7/hsfz.py _ECHO_BYTES).</summary>
        private static readonly Dictionary<int, int> EchoBytes = new Dictionary<int, int>
        {
            [34] = 2,
            [46] = 2,
            [49] = 3,
            [16] = 1,
            [17] = 1,
            [25] = 1,
            [39] = 1,
            [40] = 1,
            [54] = 1,
            [62] = 1,
            [133] = 1,
        };

        public static void CheckEcho(byte[] response, byte[] request)
        {
            int sid = request[0];
            int n = EchoBytes.TryGetValue(sid, out int v) ? v : 0;
            if (n == 0)
            {
                return;
            }
            if (request.Length < 1 + n || response.Length < 1 + n)
            {
                throw new UdsReject("The positive UDS response is too short to verify its echoed identifier.", sid, 0);
            }
            for (int i = 0; i < n; i++)
            {
                if (response[1 + i] != request[1 + i])
                {
                    throw new UdsReject("The positive UDS response echoes a different subfunction or identifier.", sid, 0);
                }
            }
        }

        /// <summary>The last diagnostic frame from src to dst, as a UDS payload, or null.</summary>
        public static Uds? MatchResponse(List<HFrameRaw> frames, byte src, byte dst = Tester)
        {
            Uds? result = null;
            foreach (HFrameRaw f in frames)
            {
                if (f.Type == TypeDiag && f.Src == src && f.Dst == dst)
                {
                    result = new Uds(f.Payload);
                }
            }
            return result;
        }

        public static Uds? RequireResponse(List<HFrameRaw> frames, byte[] request, byte src, byte dst = Tester, bool allowMissing = false)
        {
            Uds? x = MatchResponse(frames, src, dst);
            if (x == null && !allowMissing)
            {
                throw new UdsReject("The ECU returned no complete diagnostic response for service 0x" + request[0].ToString("X2") + ".", request[0], 0);
            }
            x?.Require(request[0]);
            return x;
        }

        /// <summary>
        /// True when a diagnostic frame answers this request to dst: right route, right service and, for a positive answer,
        /// the same identifier or subfunction. False for an answer that belongs to an earlier request.
        /// </summary>
        public static bool IsOwnAnswer(HFrameRaw frame, byte dst, byte[] request)
        {
            byte[] data = frame.Payload;
            if (!IsRouteOk(frame, Tester, dst) || data.Length == 0)
            {
                return false;
            }
            if (data[0] == 0x7F)
            {
                return data.Length < 2 || data[1] == request[0];
            }
            if (data[0] != ((request[0] + 0x40) & 0xFF))
            {
                return false;
            }
            int n = EchoBytes.TryGetValue(request[0], out int v) ? v : 0;
            for (int i = 1; i <= n && i < data.Length && i < request.Length; i++)
            {
                if (data[i] != request[i])
                {
                    return false;
                }
            }
            return true;
        }

        public static bool IsRouteOk(HFrameRaw frame, byte reqSrc, byte reqDst)
        {
            if (frame.Type != TypeDiag || frame.Dst != reqSrc)
            {
                return false;
            }
            if (reqDst != Gateway)
            {
                return frame.Src == reqDst;
            }
            return frame.Src != 0 && frame.Src != reqSrc && frame.Src != reqDst;
        }
    }

    /// <summary>The frame journal: direction "tx", "rx" or "rx-reset".</summary>
    public delegate void FrameLog(string direction, HFrameRaw frame);

    /// <summary>
    /// TCP connection to the ENET gateway, port 6801 (mgu7/hsfz.py EnetClient), with the same receive rules:
    /// request() collects every frame until the profile's quiet time after the last data or its overall time;
    /// await_one() waits for the first answer that is not "response pending" (78) to this request; await_routine()
    /// sends a functional RoutineControl to the gateway and picks the routine's answer; await_reset() waits for the
    /// answer to 11 01 after the gateway's echo.
    /// </summary>
    public sealed class EnetClient : IDisposable
    {
        private readonly object _lock = new object();
        private Socket? _sock;
        private byte[] _buf = Array.Empty<byte>();
        private Profile? _profile;

        public string Gateway { get; }
        public int Port { get; }
        public FrameLog Journal { get; set; }

        public EnetClient(string gateway, int port = Hsfz.EnetPort, FrameLog? journal = null)
        {
            Gateway = gateway;
            Port = port;
            Journal = journal ?? ((d, f) => { });
        }

        public bool Connected
        {
            get { return _sock != null; }
        }

        public void Connect()
        {
            Close();
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                s.Connect(Gateway, Port);
            }
            catch
            {
                s.Dispose();
                throw;
            }
            _sock = s;
            _buf = Array.Empty<byte>();
        }

        public void Close()
        {
            if (_sock != null)
            {
                try
                {
                    _sock.Dispose();
                }
                catch (SocketException)
                {
                    // already gone
                }
                _sock = null;
                _buf = Array.Empty<byte>();
                _profile = null;
            }
        }

        public void Dispose()
        {
            Close();
        }

        public void SendSuppressed(byte dst, byte[] request)
        {
            lock (_lock)
            {
                if (!Connected)
                {
                    throw new HsfzError("The ENET gateway is not connected.");
                }
                SendFrame(new HFrameRaw(Hsfz.TypeDiag, Hsfz.Tester, dst, request));
            }
        }

        private void SendFrame(HFrameRaw frame)
        {
            if (_sock == null)
            {
                throw new HsfzError("The ENET gateway is not connected.");
            }
            byte[] raw = frame.Raw();
            int sent = 0;
            while (sent < raw.Length)
            {
                sent += _sock.Send(raw, sent, raw.Length - sent, SocketFlags.None);
            }
            Journal("tx", frame);
        }

        private static byte[] Concat(byte[] a, byte[] b, int bCount)
        {
            var r = new byte[a.Length + bCount];
            Array.Copy(a, r, a.Length);
            Array.Copy(b, 0, r, a.Length, bCount);
            return r;
        }

        /// <summary>n bytes, waiting at most until the deadline (null: no limit). TimeoutException on expiry.</summary>
        private byte[] ReadExact(int n, DateTime? deadline)
        {
            var chunk = new byte[65536];
            while (_buf.Length < n)
            {
                if (_sock == null)
                {
                    throw new HsfzError("The ENET connection was closed.");
                }
                if (deadline.HasValue)
                {
                    double remain = (deadline.Value - DateTime.UtcNow).TotalMilliseconds;
                    if (remain <= 0)
                    {
                        throw new TimeoutException();
                    }
                    if (!_sock.Poll((int)Math.Max(1000, remain * 1000), SelectMode.SelectRead))
                    {
                        throw new TimeoutException();
                    }
                }
                int k = _sock.Receive(chunk, 0, chunk.Length, SocketFlags.None);
                if (k <= 0)
                {
                    throw new HsfzError("The ENET connection was closed.");
                }
                _buf = Concat(_buf, chunk, k);
            }
            var outp = new byte[n];
            Array.Copy(_buf, outp, n);
            var rest = new byte[_buf.Length - n];
            Array.Copy(_buf, n, rest, 0, rest.Length);
            _buf = rest;
            return outp;
        }

        private static bool IsAlive(byte[] data, int offset)
        {
            return ((data[offset + 4] << 8) | data[offset + 5]) == Hsfz.TypeAlive;
        }

        /// <summary>Size of the frame at offset; an alive check may come without the two addresses, so its length can be 0.</summary>
        private static int FrameSize(byte[] data, int offset, int available)
        {
            if (available >= 6 && IsAlive(data, offset))
            {
                uint length = ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
                if (length <= Hsfz.MaxFrame)
                {
                    return 6 + (int)length;
                }
            }
            return HFrameRaw.TotalLength(data, offset, available);
        }

        private void AnswerAlive()
        {
            Journal("rx", new HFrameRaw(Hsfz.TypeAlive, 0, 0, Array.Empty<byte>()));
            try
            {
                SendFrame(new HFrameRaw(Hsfz.TypeAliveReply, 0, Hsfz.Tester, Array.Empty<byte>()));
            }
            catch (SocketException)
            {
                // the next read or send reports the lost connection
            }
        }

        private HFrameRaw ReadFrame(DateTime? deadline)
        {
            while (true)
            {
                byte[] head = ReadExact(6, deadline);
                byte[] body;
                try
                {
                    body = ReadExact(FrameSize(head, 0, head.Length) - 6, deadline);
                }
                catch (TimeoutException)
                {
                    // the rest is still on its way: keep the frame whole
                    _buf = Concat(head, _buf, _buf.Length);
                    throw;
                }
                if (IsAlive(head, 0))
                {
                    AnswerAlive();
                    continue;
                }
                byte[] all = Concat(head, body, body.Length);
                HFrameRaw frame = HFrameRaw.Parse(all, 0, all.Length);
                Journal("rx", frame);
                return frame;
            }
        }

        /// <summary>The whole frames in the buffer, alive checks answered and left out. The rest stays in the buffer.</summary>
        private List<HFrameRaw> TakeFrames()
        {
            var frames = new List<HFrameRaw>();
            byte[] data = _buf;
            _buf = Array.Empty<byte>();
            int pos = 0;
            while (pos + 6 <= data.Length)
            {
                int total;
                try
                {
                    total = FrameSize(data, pos, data.Length - pos);
                }
                catch (HsfzError)
                {
                    break;
                }
                if (total > data.Length - pos)
                {
                    break;
                }
                if (IsAlive(data, pos))
                {
                    AnswerAlive();
                }
                else
                {
                    HFrameRaw frame = HFrameRaw.Parse(data, pos, total);
                    frames.Add(frame);
                    Journal("rx", frame);
                }
                pos += total;
            }
            _buf = data.AsSpan(pos).ToArray();
            return frames;
        }

        /// <summary>Drops what came in since the last request (a late answer), so it cannot pass for the next one.</summary>
        private void Drain()
        {
            var chunk = new byte[65536];
            while (_sock != null && _sock.Poll(0, SelectMode.SelectRead))
            {
                int k = _sock.Receive(chunk, 0, chunk.Length, SocketFlags.None);
                if (k <= 0)
                {
                    break; // closed: the request itself reports it
                }
                _buf = Concat(_buf, chunk, k);
            }
            TakeFrames();
        }

        private static double Now()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        /// <summary>
        /// With own (dst, request) the answers to other requests are left out and the one to this request is awaited up to
        /// the overall time, instead of stopping at the quiet time after the gateway's echo.
        /// </summary>
        private List<HFrameRaw> Receive(Profile profile, bool requireData = true, (byte dst, byte[] request)? own = null)
        {
            var frames = new List<HFrameRaw>();
            bool answered = own == null;
            double? lastData = null;
            double deadline = Now() + profile.OverallMs / 1000.0;
            bool complete = false;
            var chunk = new byte[262144];
            while (true)
            {
                double now = Now();
                if (now >= deadline)
                {
                    break;
                }
                if (answered && frames.Count > 0 && lastData.HasValue && now - lastData.Value >= profile.QuietMs / 1000.0)
                {
                    complete = true;
                    break;
                }
                if (_sock == null)
                {
                    throw new HsfzError("The ENET connection was closed.");
                }
                double remain = Math.Min(deadline - now, profile.SliceUs / 1000000.0);
                bool readable = _sock.Poll((int)Math.Max(0, remain * 1000000), SelectMode.SelectRead);
                if (readable)
                {
                    int k;
                    try
                    {
                        k = _sock.Receive(chunk, 0, chunk.Length, SocketFlags.None);
                    }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.ConnectionAborted)
                    {
                        if (frames.Count == 0)
                        {
                            throw new HsfzError("The ENET connection was closed.");
                        }
                        break;
                    }
                    if (k <= 0)
                    {
                        if (frames.Count == 0)
                        {
                            throw new HsfzError("The ENET connection was closed.");
                        }
                        break;
                    }
                    _buf = Concat(_buf, chunk, k);
                    lastData = Now();
                }
                foreach (HFrameRaw frame in TakeFrames())
                {
                    if (own != null && frame.Type != Hsfz.TypeEcho)
                    {
                        if (frame.Type == Hsfz.TypeDiag)
                        {
                            if (!Hsfz.IsOwnAnswer(frame, own.Value.dst, own.Value.request))
                            {
                                continue;
                            }
                            answered = answered || !new Uds(frame.Payload).IsPending;
                        }
                        else
                        {
                            answered = true;
                        }
                    }
                    frames.Add(frame);
                }
                if (_buf.Length > 0)
                {
                    lastData = Now();
                }
                if (profile.SleepMs > 0)
                {
                    Thread.Sleep(profile.SleepMs);
                }
            }
            if (requireData && frames.Count == 0)
            {
                throw new HsfzError("No diagnostic response arrived within " + profile.OverallMs + " ms.");
            }
            if (frames.Count > 0 && answered && profile.RequireComplete && !complete)
            {
                throw new HsfzError("The diagnostic response did not finish within the receive window.");
            }
            return frames;
        }

        private static bool IsTransport(Exception e)
        {
            return e is SocketException || e is ObjectDisposedException || (e is System.IO.IOException);
        }

        /// <summary>Sends a request and collects the frames of the answer (one reconnect on a socket error).</summary>
        public List<HFrameRaw> Request(byte dst, byte[] request, Profile profile, bool ownOnly = false)
        {
            if (request.Length == 0)
            {
                throw new HsfzError("A UDS request is required.");
            }
            lock (_lock)
            {
                if (!Connected)
                {
                    throw new HsfzError("The ENET gateway is not connected.");
                }
                _profile = profile;
                (byte, byte[])? own = ownOnly ? (dst, request) : null;
                List<HFrameRaw> frames;
                try
                {
                    Drain();
                    SendFrame(new HFrameRaw(Hsfz.TypeDiag, Hsfz.Tester, dst, request));
                    frames = Receive(profile, own: own);
                }
                catch (Exception e) when (IsTransport(e))
                {
                    Journal("rx-reset", new HFrameRaw(0, 0, 0, Array.Empty<byte>()));
                    try
                    {
                        Close();
                        Connect();
                        _profile = profile;
                        SendFrame(new HFrameRaw(Hsfz.TypeDiag, Hsfz.Tester, dst, request));
                        frames = Receive(profile, own: own);
                    }
                    catch (Exception e2) when (IsTransport(e2))
                    {
                        throw new HsfzError("The ENET gateway connection failed: " + e2.Message);
                    }
                }
                foreach (HFrameRaw f in frames)
                {
                    if (f.Type == Hsfz.TypeReject)
                    {
                        throw new HsfzError("The ENET gateway rejected the diagnostic frame.");
                    }
                }
                return frames;
            }
        }

        /// <summary>
        /// AwaitOne for the coding: what is left of earlier requests is dropped and only an answer to this request counts.
        /// The flash keeps AwaitOne, whose sequence is the one proven on the cars.
        /// </summary>
        public Response AwaitAnswer(byte dst, byte[] request, int timeoutMs)
        {
            return AwaitOne(dst, request, timeoutMs, true);
        }

        /// <summary>First answer that is not "response pending" for this request (gateway echoes restart the wait).</summary>
        public Response AwaitOne(byte dst, byte[] request, int timeoutMs, bool ownOnly = false)
        {
            if (request.Length == 0)
            {
                throw new HsfzError("A UDS request is required.");
            }
            if (timeoutMs < 1)
            {
                throw new HsfzError("timeout must be positive");
            }
            lock (_lock)
            {
                if (!Connected)
                {
                    throw new HsfzError("The ENET gateway is not connected.");
                }
                if (ownOnly)
                {
                    Drain();
                }
                SendFrame(new HFrameRaw(Hsfz.TypeDiag, Hsfz.Tester, dst, request));
                int pending = 0;
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (true)
                {
                    if (deadline <= DateTime.UtcNow)
                    {
                        return new Response(null, pending, true);
                    }
                    HFrameRaw frame;
                    try
                    {
                        frame = ReadFrame(deadline);
                    }
                    catch (TimeoutException)
                    {
                        return new Response(null, pending, true);
                    }
                    catch (HsfzError e) when (e.Message.Contains("closed"))
                    {
                        return new Response(null, pending, true);
                    }
                    if (frame.Type == Hsfz.TypeEcho)
                    {
                        deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                        continue;
                    }
                    if (ownOnly && frame.Type == Hsfz.TypeDiag && !Hsfz.IsOwnAnswer(frame, dst, request))
                    {
                        continue;
                    }
                    var payload = new Uds(frame.Payload);
                    if (!(payload.IsPending && payload.Sid == request[0] && Hsfz.IsRouteOk(frame, Hsfz.Tester, dst)))
                    {
                        return new Response(frame, pending, false);
                    }
                    pending++;
                    deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                }
            }
        }

        /// <summary>Functional RoutineControl to the gateway: the routine's positive answer, else its negative one.</summary>
        public Response AwaitRoutine(byte[] request, Profile? profile = null)
        {
            if (request.Length < 4 || request[0] != 49)
            {
                throw new HsfzError("A RoutineControl request with a routine identifier is required.");
            }
            profile = profile ?? _profile ?? Hsfz.PFlashTail;
            List<HFrameRaw> frames;
            byte src = Hsfz.Tester;
            byte dst = Hsfz.Gateway;
            lock (_lock)
            {
                if (!Connected)
                {
                    throw new HsfzError("The ENET gateway is not connected.");
                }
                SendFrame(new HFrameRaw(Hsfz.TypeDiag, src, dst, request));
                try
                {
                    frames = Receive(profile);
                }
                catch (HsfzError e) when (e.Message.Contains("No diagnostic response"))
                {
                    return new Response(null, 0, true);
                }
            }
            HFrameRaw? positive = null;
            HFrameRaw? negative = null;
            int pending = 0;
            foreach (HFrameRaw f in frames)
            {
                if (f.Type != Hsfz.TypeDiag || f.Dst != src || f.Src == 0 || f.Src == src || f.Src == dst)
                {
                    continue;
                }
                byte[] data = f.Payload;
                if (data.Length >= 3 && data[0] == 127 && data[1] == request[0])
                {
                    if (data[2] == 120)
                    {
                        pending++;
                    }
                    else if (negative == null)
                    {
                        negative = f;
                    }
                }
                else if (data.Length >= 4 && data[0] == 113 && data[1] == request[1] && data[2] == request[2] && data[3] == request[3] && positive == null)
                {
                    positive = f;
                }
            }
            HFrameRaw? chosen = positive ?? negative;
            if (chosen == null)
            {
                return new Response(null, pending, true);
            }
            return new Response(chosen, pending, false);
        }

        /// <summary>11 01 to dst: the answer is taken only after the gateway's echo of the request.</summary>
        public Response AwaitReset(byte dst, byte[] request, int timeoutMs)
        {
            if (request.Length != 2 || request[0] != 17 || request[1] != 1)
            {
                throw new HsfzError("An ECUReset hard-reset request is required.");
            }
            if (timeoutMs < 1)
            {
                throw new HsfzError("timeout must be positive");
            }
            lock (_lock)
            {
                if (!Connected)
                {
                    throw new HsfzError("The ENET gateway is not connected.");
                }
                SendFrame(new HFrameRaw(Hsfz.TypeDiag, Hsfz.Tester, dst, request));
                int pending = 0;
                bool sawEcho = false;
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (true)
                {
                    if (deadline <= DateTime.UtcNow)
                    {
                        return new Response(null, pending, true);
                    }
                    HFrameRaw frame;
                    try
                    {
                        frame = ReadFrame(deadline);
                    }
                    catch (TimeoutException)
                    {
                        return new Response(null, pending, true);
                    }
                    catch (HsfzError e) when (e.Message.Contains("closed"))
                    {
                        return new Response(null, pending, true);
                    }
                    if (frame.Type == Hsfz.TypeEcho)
                    {
                        if (frame.Src == Hsfz.Tester && frame.Dst == dst)
                        {
                            sawEcho = true;
                        }
                        continue;
                    }
                    if (!sawEcho)
                    {
                        continue;
                    }
                    if (frame.Type != Hsfz.TypeDiag || frame.Src != dst || frame.Dst != Hsfz.Tester)
                    {
                        continue;
                    }
                    byte[] data = frame.Payload;
                    if (data.Length >= 3 && data[0] == 127 && data[1] == 17 && data[2] == 120)
                    {
                        pending++;
                        continue;
                    }
                    if ((data.Length >= 2 && data[0] == 81 && data[1] == 1) || (data.Length >= 3 && data[0] == 127 && data[1] == 17))
                    {
                        return new Response(frame, pending, false);
                    }
                }
            }
        }
    }
}
