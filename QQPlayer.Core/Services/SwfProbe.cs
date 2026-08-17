using System.IO.Compression;
using Microsoft.Extensions.Logging;

namespace QQPlayer.Core.Services;

/// <summary>Fast C# metadata probe for .swf Flash courseware files.</summary>
public static class SwfProbe
{
    public static MediaProbeResult? Probe(string filePath, ILogger? logger = null)
    {
        try
        {
            if (!File.Exists(filePath)) return null;

            using var stream = File.OpenRead(filePath);
            if (stream.Length < 12) return null;

            var header = new byte[8];
            if (stream.Read(header, 0, 8) < 8) return null;

            var sig = $"{(char)header[0]}{(char)header[1]}{(char)header[2]}";
            if (sig != "FWS" && sig != "CWS") return null;

            byte[] body;
            if (sig == "FWS")
            {
                body = new byte[64];
                var read = stream.Read(body, 0, body.Length);
                if (read < 14) return null;
            }
            else // CWS: zlib stream starts at offset 8 (standard zlib header is 2 bytes: 0x78 ...)
            {
                // Read the zlib stream and decompress first 64 bytes
                stream.Position = 8;
                using var zlib = new ZLibStream(stream, CompressionMode.Decompress, leaveOpen: true);
                body = new byte[64];
                var read = zlib.Read(body, 0, body.Length);
                if (read < 14) return null;
            }

            // Parse RECT
            var nbits = body[0] >> 3;
            var rectBits = 5 + 4 * nbits;
            var rectBytes = (rectBits + 7) / 8;

            // Calculate width and height in twips (1 px = 20 twips)
            var (w, h) = ParseRect(body, nbits);

            // FPS and Frames
            var pos = rectBytes;
            if (pos + 4 > body.Length) return null;

            var fpsRaw = body[pos] | (body[pos + 1] << 8);
            var fps = fpsRaw / 256.0;
            if (fps <= 0) fps = 12.0;

            var frames = body[pos + 2] | (body[pos + 3] << 8);
            var duration = frames > 0 && fps > 0 ? (double?)frames / fps : null;

            return new MediaProbeResult(
                duration,
                w > 0 ? w : 1024,
                h > 0 ? h : 768,
                "swf",
                "mp3");
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "SwfProbe failed for {File}", filePath);
            return null;
        }
    }

    private static (int width, int height) ParseRect(byte[] data, int nbits)
    {
        try
        {
            // Read 4 signed values of nbits: xMin, xMax, yMin, yMax (in twips, 20 twips = 1 px)
            var bitPos = 5;
            var xMin = ReadBits(data, ref bitPos, nbits);
            var xMax = ReadBits(data, ref bitPos, nbits);
            var yMin = ReadBits(data, ref bitPos, nbits);
            var yMax = ReadBits(data, ref bitPos, nbits);

            var w = Math.Max(0, (xMax - xMin) / 20);
            var h = Math.Max(0, (yMax - yMin) / 20);
            return (w, h);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static int ReadBits(byte[] bytes, ref int bitPos, int count)
    {
        var val = 0;
        for (var i = 0; i < count; i++)
        {
            var byteIdx = bitPos / 8;
            var bitIdx = 7 - (bitPos % 8);
            if (byteIdx < bytes.Length)
            {
                var bit = (bytes[byteIdx] >> bitIdx) & 1;
                val = (val << 1) | bit;
            }
            bitPos++;
        }
        return val;
    }
}
