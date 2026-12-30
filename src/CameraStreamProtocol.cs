using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;

namespace V380Decoder.src
{
    internal static class CameraStreamProtocol
    {
        internal const int AuthReplySize = 256;
        internal const int StreamReplyMaximum = 412;
        internal const int StreamReplyMinimum = 8;
        internal const int ReplyTimeoutMilliseconds = 5000;
        internal const int StreamReplyIdleMilliseconds = 300;
        internal const int MediaReadTimeoutMilliseconds = 15000;

        // V380 Pro captures contain flow ACKs on every observed cloud connection,
        // regardless of the LAN firmware combination. Keep the #24 compatibility
        // behavior on LAN (other LAN captures do not use periodic ACKs).
        internal static bool RequiresFlowControl(SourceStream source, ushort deviceVersion, ushort communicationVersion) =>
            source == SourceStream.Cloud || (deviceVersion == 31 && communicationVersion == 20);

        internal static uint MediaSelector(OutputMode mode) => mode == OutputMode.Video ? 0x1000u : 0x1001u;

        internal static void ApplyQuality(byte[] command, SourceStream source, CameraQuality quality,
            bool extendedFlags = true)
        {
            _ = CameraQualityOption.Name(quality);
            int qualityOffset = source == SourceStream.Lan ? 26 : 74;
            int flagsOffset = source == SourceStream.Lan ? 30 : 88;
            BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(qualityOffset), (uint)quality);

            // #18: confirmed in nine LAN and thirteen cloud cmd301 captures from
            // V380 Pro across several firmware generations, in both SD and HD.
            // These are protocol-specific offsets, NOT interchangeable fields.
            // Deliberately leave every other byte unchanged.
            byte value = extendedFlags ? (byte)1 : (byte)0;
            command[flagsOffset] = command[flagsOffset + 1] = command[flagsOffset + 2] = value;
        }

        internal static bool Start(Func<byte[], bool> send, OutputMode mode)
        {
            var start = new byte[256];
            BinaryPrimitives.WriteUInt32LittleEndian(start, 303);
            BinaryPrimitives.WriteUInt16LittleEndian(start.AsSpan(4), 0x3001);
            if (!send(start)) return false;
            // MediaStart is independent of flow ACKs. Captures contain it on LAN
            // (including v32) and cloud; #27 confirms 0x1001 enables audio.
            var request = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(request, 0x2101);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), MediaSelector(mode));
            return send(request);
        }

        // TCP reads are not message boundaries. AUTH requires all 256 bytes.
        // Stream-login responses have variable length; only after the minimum
        // has arrived may an idle interval terminate a short response.
        internal static byte[] ReadReply(NetworkStream stream, int minimum, int maximum,
            int timeoutMilliseconds = ReplyTimeoutMilliseconds,
            int idleMilliseconds = StreamReplyIdleMilliseconds,
            CancellationToken cancellationToken = default)
        {
            if (minimum <= 0 || maximum < minimum || timeoutMilliseconds <= 0 || idleMilliseconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(minimum));

            cancellationToken.ThrowIfCancellationRequested();
            var buffer = new byte[maximum];
            int total = 0;
            var elapsed = Stopwatch.StartNew();
            while (total < maximum)
            {
                long remaining = timeoutMilliseconds - elapsed.ElapsedMilliseconds;
                if (remaining <= 0) break;
                int wait = (int)Math.Min(remaining, total >= minimum ? idleMilliseconds : remaining);

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(wait);
                try
                {
                    int read = stream.ReadAsync(buffer.AsMemory(total, maximum - total), deadline.Token)
                        .AsTask().GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (read == 0) return null; // peer closed; no usable connection
                    total += read;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return total < minimum ? null : buffer[..total];
        }

        // Bound each connection attempt and allow shutdown during TCP connect.
        internal static bool TryConnect(TcpClient client, string host, int port,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ReplyTimeoutMilliseconds);
            try
            {
                client.ConnectAsync(host, port, deadline.Token).AsTask().GetAwaiter().GetResult();
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
        }

        // Read a complete media block without DataAvailable polling (PR #20).
        // One deadline covers the entire block, not each individual TCP read;
        // the caller must discard a partial header/payload and reconnect.
        internal static bool TryReadMediaExactly(NetworkStream stream, byte[] buffer,
            int offset, int count, CancellationToken cancellationToken,
            int timeoutMilliseconds = MediaReadTimeoutMilliseconds)
        {
            if (timeoutMilliseconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeoutMilliseconds);
            try
            {
                stream.ReadExactlyAsync(buffer.AsMemory(offset, count), deadline.Token)
                    .AsTask().GetAwaiter().GetResult();
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
            catch (IOException) // EOF, reset, or another I/O failure
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
            catch (ObjectDisposedException) // stream was closed while receiving
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
        }
    }

    // One instance per stream connection. The on-wire uint16 count wraps,
    // but the independent interval counter still acknowledges every 30 fragments.
    internal sealed class StreamFlowControl
    {
        internal const int FragmentsPerAck = 30;
        private readonly Func<long> milliseconds;
        private long lastAck;
        private ushort fragmentCount;
        private int sinceAck;

        internal StreamFlowControl(Func<long> milliseconds = null)
        {
            if (milliseconds == null)
            {
                var timer = Stopwatch.StartNew();
                milliseconds = () => timer.ElapsedMilliseconds;
            }
            this.milliseconds = milliseconds;
            lastAck = milliseconds();
        }

        internal bool FragmentReceived(Func<byte[], bool> send)
        {
            fragmentCount = unchecked((ushort)(fragmentCount + 1));
            if (++sinceAck < FragmentsPerAck) return true;

            var now = milliseconds();
            var ack = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(ack, 0x138D);
            BinaryPrimitives.WriteUInt16LittleEndian(ack.AsSpan(4), fragmentCount);
            BinaryPrimitives.WriteUInt16LittleEndian(ack.AsSpan(6),
                (ushort)Math.Clamp(now - lastAck, 0L, (long)ushort.MaxValue));
            if (!send(ack)) return false;

            sinceAck = 0;
            lastAck = now;
            return true;
        }
    }
}
