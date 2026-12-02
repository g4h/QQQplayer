using System.Text;
using System.Text.Json;

namespace QQPlayer.Core.Services;

/// <summary>
/// Helsinki-NLP / Marian token ids. SentencePiece ids are NOT model ids;
/// pieces must be mapped through vocab.json (65001 entries, eos=0, unk=1, pad=65000).
/// </summary>
public sealed class MarianVocab
{
    public const int EosId = 0;
    public const int UnkId = 1;
    public const int PadId = 65000;
    public const int DecoderStartId = 65000;

    private readonly Dictionary<string, int> _pieceToId;
    private readonly string[] _idToPiece;

    private MarianVocab(Dictionary<string, int> pieceToId, string[] idToPiece)
    {
        _pieceToId = pieceToId;
        _idToPiece = idToPiece;
    }

    public int Count => _idToPiece.Length;

    public static MarianVocab Load(string vocabJsonPath)
    {
        if (!File.Exists(vocabJsonPath))
            throw new FileNotFoundException("缺少 Marian 词表 vocab.json", vocabJsonPath);

        var json = File.ReadAllText(vocabJsonPath);
        var map = JsonSerializer.Deserialize<Dictionary<string, int>>(json)
                  ?? throw new InvalidDataException("vocab.json 无效：" + vocabJsonPath);
        if (map.Count == 0)
            throw new InvalidDataException("vocab.json 没有词条：" + vocabJsonPath);

        var max = 0;
        foreach (var id in map.Values)
            if (id > max) max = id;
        var idToPiece = new string[max + 1];
        foreach (var (piece, id) in map)
        {
            if ((uint)id < (uint)idToPiece.Length)
                idToPiece[id] = piece;
        }

        return new MarianVocab(map, idToPiece);
    }

    public int IdOf(string piece) =>
        _pieceToId.TryGetValue(piece, out var id) ? id : UnkId;

    public int[] MapPieces(IEnumerable<string> pieces, bool addEos = true)
    {
        var ids = new List<int>(32);
        foreach (var piece in pieces)
            ids.Add(IdOf(piece));
        if (addEos)
            ids.Add(EosId);
        return ids.ToArray();
    }

    public string Decode(IEnumerable<int> ids)
    {
        var sb = new StringBuilder();
        foreach (var id in ids)
        {
            if ((uint)id >= (uint)_idToPiece.Length) continue;
            var piece = _idToPiece[id];
            if (string.IsNullOrEmpty(piece)) continue;
            if (piece is "</s>" or "<unk>" or "<pad>" or "<s>") continue;
            sb.Append(piece);
        }
        return sb.ToString().Replace('▁', ' ').Trim();
    }
}
