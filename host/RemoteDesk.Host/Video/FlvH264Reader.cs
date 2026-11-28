using System.Buffers.Binary;

namespace RemoteDesk.Host.Video;

public sealed record H264Config(byte[] Sps, byte[] Pps, int Width, int Height);

/// <summary>
/// Читает поток FLV из stdout ffmpeg и превращает его в кадры H.264 Annex-B.
///
/// Почему FLV, а не сырой .h264: в сыром потоке конец кадра становится понятен только
/// когда приходит начало следующего, а это +1 кадр задержки. FLV-тег содержит ровно один
/// закодированный кадр с известной длиной, поэтому кадр отправляется сразу.
/// </summary>
public sealed class FlvH264Reader
{
    private static readonly byte[] StartCode = { 0, 0, 0, 1 };
    private readonly Stream _stream;
    private int _nalLengthSize = 4;

    public FlvH264Reader(Stream stream) => _stream = new BufferedStream(stream, 1 << 16);

    /// <summary>Блокирующее чтение до конца потока.</summary>
    public void Run(Action<H264Config> onConfig, Action<byte[], bool, long> onFrame)
    {
        var header = new byte[9];
        _stream.ReadExactly(header);
        if (header[0] != 'F' || header[1] != 'L' || header[2] != 'V')
            throw new InvalidDataException("ffmpeg выдал не FLV");
        int headerSize = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5));
        Skip(headerSize - 9 + 4); // остаток заголовка + PreviousTagSize0

        var tagHeader = new byte[11];
        while (true)
        {
            _stream.ReadExactly(tagHeader);
            int type = tagHeader[0] & 0x1F;
            int size = (tagHeader[1] << 16) | (tagHeader[2] << 8) | tagHeader[3];
            long ts = (uint)((tagHeader[7] << 24) | (tagHeader[4] << 16) | (tagHeader[5] << 8) | tagHeader[6]);
            if (size < 0 || size > 64 * 1024 * 1024)
                throw new InvalidDataException($"Подозрительный размер FLV-тега: {size}");

            var data = new byte[size];
            _stream.ReadExactly(data);
            Skip(4); // PreviousTagSize

            if (type == 9 && size > 0)
                HandleVideoTag(data, ts, onConfig, onFrame);
        }
    }

    private void HandleVideoTag(byte[] d, long ts, Action<H264Config> onConfig, Action<byte[], bool, long> onFrame)
    {
        byte b0 = d[0];
        bool exHeader = (b0 & 0x80) != 0;
        if (!exHeader)
        {
            // Классический FLV: [frameType:4|codecId:4][AVCPacketType][CTS:24][data]
            if ((b0 & 0x0F) != 7 || d.Length < 5) return; // 7 = AVC
            bool key = ((b0 >> 4) & 0x0F) == 1;
            byte packetType = d[1];
            if (packetType == 0) ParseConfig(d.AsSpan(5), onConfig);
            else if (packetType == 1) EmitFrame(d.AsSpan(5), key, ts, onFrame);
            return;
        }

        // Enhanced RTMP/FLV: [1|frameType:3|packetType:4][FourCC:4]...
        if (d.Length < 5) return;
        bool exKey = ((b0 >> 4) & 0x07) == 1;
        int exPacketType = b0 & 0x0F;
        if (d[1] != 'a' || d[2] != 'v' || d[3] != 'c' || d[4] != '1') return;
        switch (exPacketType)
        {
            case 0: ParseConfig(d.AsSpan(5), onConfig); break;          // SequenceStart
            case 1: if (d.Length >= 8) EmitFrame(d.AsSpan(8), exKey, ts, onFrame); break; // CodedFrames (+CTS)
            case 3: EmitFrame(d.AsSpan(5), exKey, ts, onFrame); break;  // CodedFramesX
        }
    }

    /// <summary>Разбор AVCDecoderConfigurationRecord.</summary>
    private void ParseConfig(ReadOnlySpan<byte> r, Action<H264Config> onConfig)
    {
        if (r.Length < 7) return;
        _nalLengthSize = (r[4] & 0x03) + 1;
        int pos = 5;
        int numSps = r[pos++] & 0x1F;
        byte[]? sps = null, pps = null;
        for (int i = 0; i < numSps; i++)
        {
            int len = BinaryPrimitives.ReadUInt16BigEndian(r[pos..]);
            pos += 2;
            sps ??= r.Slice(pos, len).ToArray();
            pos += len;
        }
        int numPps = r[pos++];
        for (int i = 0; i < numPps; i++)
        {
            int len = BinaryPrimitives.ReadUInt16BigEndian(r[pos..]);
            pos += 2;
            pps ??= r.Slice(pos, len).ToArray();
            pos += len;
        }
        if (sps != null && pps != null)
            onConfig(new H264Config(sps, pps, 0, 0));
    }

    /// <summary>AVCC (длина + NAL) → Annex-B (00 00 00 01 + NAL).</summary>
    private void EmitFrame(ReadOnlySpan<byte> avcc, bool key, long ts, Action<byte[], bool, long> onFrame)
    {
        int total = 0, pos = 0;
        while (pos + _nalLengthSize <= avcc.Length)
        {
            int len = ReadNalLength(avcc[pos..]);
            pos += _nalLengthSize;
            if (len <= 0 || pos + len > avcc.Length) break;
            total += 4 + len;
            pos += len;
        }
        if (total == 0) return;

        var output = new byte[total];
        int o = 0;
        pos = 0;
        while (pos + _nalLengthSize <= avcc.Length)
        {
            int len = ReadNalLength(avcc[pos..]);
            pos += _nalLengthSize;
            if (len <= 0 || pos + len > avcc.Length) break;
            if ((avcc[pos] & 0x1F) == 5) key = true; // IDR
            StartCode.CopyTo(output, o);
            avcc.Slice(pos, len).CopyTo(output.AsSpan(o + 4));
            o += 4 + len;
            pos += len;
        }
        onFrame(output, key, ts);
    }

    private int ReadNalLength(ReadOnlySpan<byte> s) => _nalLengthSize switch
    {
        1 => s[0],
        2 => BinaryPrimitives.ReadUInt16BigEndian(s),
        3 => (s[0] << 16) | (s[1] << 8) | s[2],
        _ => BinaryPrimitives.ReadInt32BigEndian(s),
    };

    private void Skip(int count)
    {
        if (count <= 0) return;
        var tmp = new byte[count];
        _stream.ReadExactly(tmp);
    }
}
