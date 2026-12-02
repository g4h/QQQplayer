using System.Text;

namespace QQPlayer.Core.Services;

/// <summary>Minimal SentencePiece Unigram loader for Marian / Opus-MT .spm files.</summary>
public sealed class SentencePieceUnigram
{
    private const int Normal = 1;
    private const int Unknown = 2;
    private const int Control = 3;
    private const int Unused = 5;

    private readonly string[] _pieces;
    private readonly int[] _types;
    private readonly TrieNode _root;
    private readonly int _unkId;

    private SentencePieceUnigram(string[] pieces, float[] scores, int[] types)
    {
        _pieces = pieces;
        _types = types;
        _unkId = 1;
        for (var i = 0; i < pieces.Length; i++)
        {
            if (types[i] == Unknown || pieces[i] == "<unk>")
            {
                _unkId = i;
                break;
            }
        }

        _root = new TrieNode();
        for (var i = 0; i < pieces.Length; i++)
        {
            if (types[i] is Control or Unused or Unknown) continue;
            var node = _root;
            foreach (var rune in pieces[i].EnumerateRunes())
            {
                if (!node.Next.TryGetValue(rune.Value, out var child))
                {
                    child = new TrieNode();
                    node.Next[rune.Value] = child;
                }
                node = child;
            }
            node.PieceId = i;
            node.Score = scores[i];
        }
    }

    public static SentencePieceUnigram Load(string path)
    {
        var data = File.ReadAllBytes(path);
        var pieces = new List<string>();
        var scores = new List<float>();
        var types = new List<int>();

        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadKey(data, ref pos, out var field, out var wire))
                break;
            if (field == 1 && wire == 2)
            {
                var msg = ReadBytes(data, ref pos);
                ParsePiece(msg, out var piece, out var score, out var type);
                if (piece is not null)
                {
                    pieces.Add(piece);
                    scores.Add(score);
                    types.Add(type);
                }
            }
            else
            {
                SkipValue(data, ref pos, wire);
            }
        }

        if (pieces.Count == 0)
            throw new InvalidDataException("SentencePiece 模型没有词表：" + path);

        return new SentencePieceUnigram(pieces.ToArray(), scores.ToArray(), types.ToArray());
    }

    public string[] EncodePieces(string text)
    {
        var ids = Encode(text, addEos: false);
        var pieces = new string[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            pieces[i] = (uint)id < (uint)_pieces.Length ? _pieces[id] : "<unk>";
        }
        return pieces;
    }

    public int[] Encode(string text, bool addEos = true, int eosId = 0)
    {
        var normalized = Normalize(text);
        var runes = normalized.EnumerateRunes().ToArray();
        var n = runes.Length;
        var bestScore = new float[n + 1];
        var prev = new int[n + 1];
        var tokenAt = new int[n + 1];
        Array.Fill(bestScore, float.NegativeInfinity);
        Array.Fill(prev, -1);
        Array.Fill(tokenAt, -1);
        bestScore[0] = 0;

        for (var i = 0; i < n; i++)
        {
            if (float.IsNegativeInfinity(bestScore[i])) continue;
            var node = _root;
            var j = i;
            var matched = false;
            while (j < n && node.Next.TryGetValue(runes[j].Value, out var child))
            {
                node = child;
                j++;
                if (node.PieceId >= 0)
                {
                    matched = true;
                    var cand = bestScore[i] + node.Score;
                    if (cand > bestScore[j])
                    {
                        bestScore[j] = cand;
                        prev[j] = i;
                        tokenAt[j] = node.PieceId;
                    }
                }
            }

            if (!matched)
            {
                var next = i + 1;
                var cand = bestScore[i] - 10f;
                if (cand > bestScore[next])
                {
                    bestScore[next] = cand;
                    prev[next] = i;
                    tokenAt[next] = _unkId;
                }
            }
        }

        var end = n;
        if (float.IsNegativeInfinity(bestScore[end]))
        {
            for (var i = n; i >= 0; i--)
            {
                if (!float.IsNegativeInfinity(bestScore[i]))
                {
                    end = i;
                    break;
                }
            }
        }

        var ids = new List<int>(32);
        for (var i = end; i > 0 && prev[i] >= 0; i = prev[i])
            ids.Add(tokenAt[i]);
        ids.Reverse();
        if (addEos)
            ids.Add(eosId);
        return ids.ToArray();
    }

    public string Decode(IEnumerable<int> ids)
    {
        var sb = new StringBuilder();
        foreach (var id in ids)
        {
            if ((uint)id >= (uint)_pieces.Length) continue;
            var type = _types[id];
            if (type is Control or Unknown or Unused) continue;
            var piece = _pieces[id];
            if (piece is "<pad>" or "<s>" or "</s>" or "<unk>") continue;
            sb.Append(piece);
        }

        return sb.ToString().Replace('▁', ' ').Trim();
    }

    private static string Normalize(string text)
    {
        var s = text.Trim();
        if (s.Length == 0) return "▁";
        var sb = new StringBuilder(s.Length + 1);
        sb.Append('▁');
        var prevSpace = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (prevSpace) continue;
                sb.Append('▁');
                prevSpace = true;
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    private static void ParsePiece(byte[] msg, out string? piece, out float score, out int type)
    {
        piece = null;
        score = 0;
        type = Normal;
        var pos = 0;
        while (pos < msg.Length)
        {
            if (!TryReadKey(msg, ref pos, out var field, out var wire))
                break;
            switch (field)
            {
                case 1 when wire == 2:
                    piece = Encoding.UTF8.GetString(ReadBytes(msg, ref pos));
                    break;
                case 2 when wire == 5:
                    score = BitConverter.ToSingle(msg, pos);
                    pos += 4;
                    break;
                case 3 when wire == 0:
                    type = (int)ReadVarint(msg, ref pos);
                    break;
                default:
                    SkipValue(msg, ref pos, wire);
                    break;
            }
        }
    }

    private static bool TryReadKey(byte[] data, ref int pos, out int field, out int wire)
    {
        field = 0;
        wire = 0;
        if (pos >= data.Length) return false;
        var key = ReadVarint(data, ref pos);
        field = (int)(key >> 3);
        wire = (int)(key & 7);
        return true;
    }

    private static void SkipValue(byte[] data, ref int pos, int wire)
    {
        switch (wire)
        {
            case 0:
                ReadVarint(data, ref pos);
                break;
            case 1:
                pos += 8;
                break;
            case 2:
                var len = (int)ReadVarint(data, ref pos);
                pos += len;
                break;
            case 5:
                pos += 4;
                break;
            default:
                pos = data.Length;
                break;
        }
    }

    private static byte[] ReadBytes(byte[] data, ref int pos)
    {
        var len = (int)ReadVarint(data, ref pos);
        len = Math.Clamp(len, 0, data.Length - pos);
        var slice = data.AsSpan(pos, len).ToArray();
        pos += len;
        return slice;
    }

    private static long ReadVarint(byte[] data, ref int pos)
    {
        long result = 0;
        var shift = 0;
        while (pos < data.Length)
        {
            var b = data[pos++];
            result |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
            if (shift > 63) break;
        }
        return result;
    }

    private sealed class TrieNode
    {
        public readonly Dictionary<int, TrieNode> Next = new();
        public int PieceId = -1;
        public float Score;
    }
}
