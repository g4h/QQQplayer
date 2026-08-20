using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace QQPlayer.App.Services;

/// <summary>
/// Helsinki-NLP Opus-MT en→zh (Marian) via INT8 ONNX.
/// Same architecture/weights family as the CTranslate2 INT8_FLOAT16 conversion.
/// </summary>
internal sealed class OpusMtTranslationEngine : IDisposable
{
    private const int DecoderStartId = 65000;
    private const int EosId = 0;
    private const int PadId = 65000;
    private const int MaxSourceTokens = 96;
    private const int MaxTargetTokens = 96;

    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly SentencePieceUnigram _sourceSpm;
    private readonly SentencePieceUnigram _targetSpm;
    private readonly string _encInputIds;
    private readonly string? _encAttention;
    private readonly string _encHiddenOut;
    private readonly string _decInputIds;
    private readonly string _decHidden;
    private readonly string? _decEncAttention;
    private readonly string _decLogits;
    private readonly bool _encIdsInt32;
    private readonly bool _decIdsInt32;
    private readonly bool _encMaskInt32;
    private readonly bool _decMaskInt32;
    private bool _disposed;

    public OpusMtTranslationEngine(string folder)
    {
        var encoderPath = Path.Combine(folder, "encoder_model_quantized.onnx");
        var decoderPath = Path.Combine(folder, "decoder_model_quantized.onnx");
        var sourceSpm = Path.Combine(folder, "source.spm");
        var targetSpm = Path.Combine(folder, "target.spm");
        if (!File.Exists(encoderPath) || !File.Exists(decoderPath) || !File.Exists(sourceSpm) || !File.Exists(targetSpm))
            throw new FileNotFoundException("Opus-MT 模型文件不完整：" + folder);

        var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2)
        };
        _encoder = new InferenceSession(encoderPath, opts);
        _decoder = new InferenceSession(decoderPath, opts);
        _sourceSpm = SentencePieceUnigram.Load(sourceSpm);
        _targetSpm = SentencePieceUnigram.Load(targetSpm);

        _encInputIds = FindInput(_encoder, "input_ids") ?? throw new InvalidDataException("encoder 缺少 input_ids");
        _encAttention = FindInput(_encoder, "attention_mask");
        _encHiddenOut = FindOutput(_encoder, "last_hidden_state") ?? _encoder.OutputMetadata.Keys.First();
        _decInputIds = FindInput(_decoder, "input_ids") ?? throw new InvalidDataException("decoder 缺少 input_ids");
        _decHidden = FindInput(_decoder, "encoder_hidden_states")
                     ?? FindInput(_decoder, "encoder_hidden")
                     ?? throw new InvalidDataException("decoder 缺少 encoder_hidden_states");
        _decEncAttention = FindInput(_decoder, "encoder_attention_mask");
        _decLogits = FindOutput(_decoder, "logits") ?? _decoder.OutputMetadata.Keys.First();
        _encIdsInt32 = IsInt32(_encoder, _encInputIds);
        _decIdsInt32 = IsInt32(_decoder, _decInputIds);
        _encMaskInt32 = _encAttention is not null && IsInt32(_encoder, _encAttention);
        _decMaskInt32 = _decEncAttention is not null && IsInt32(_decoder, _decEncAttention);
    }

    public string Translate(string english)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var source = english.Trim();
        if (source.Length == 0) return string.Empty;

        if (!source.StartsWith(">>", StringComparison.Ordinal))
            source = ">>cmn_Hans<< " + source;

        var srcIds = _sourceSpm.Encode(source, addEos: true, eosId: EosId);
        if (srcIds.Length > MaxSourceTokens)
            srcIds = srcIds[..MaxSourceTokens];

        var hidden = RunEncoder(srcIds);
        var hiddenDims = new[] { 1, srcIds.Length, hidden.Length / Math.Max(1, srcIds.Length) };
        var decoderIds = new List<int>(32) { DecoderStartId };
        for (var step = 0; step < MaxTargetTokens; step++)
        {
            var next = RunDecoderNext(decoderIds, hidden, hiddenDims, srcIds.Length);
            if (next == EosId || next == PadId) break;
            decoderIds.Add(next);
        }

        return _targetSpm.Decode(decoderIds.Skip(1));
    }

    private float[] RunEncoder(int[] srcIds)
    {
        var inputs = new List<NamedOnnxValue> { IdsValue(_encInputIds, srcIds, _encIdsInt32) };
        if (_encAttention is not null)
            inputs.Add(MaskValue(_encAttention, srcIds.Length, _encMaskInt32));

        using var results = _encoder.Run(inputs);
        var output = results.First(r => r.Name == _encHiddenOut);
        return output.AsTensor<float>().ToArray();
    }

    private int RunDecoderNext(List<int> decoderIds, float[] encoderHidden, int[] hiddenDims, int srcLen)
    {
        var inputs = new List<NamedOnnxValue>
        {
            IdsValue(_decInputIds, decoderIds, _decIdsInt32),
            NamedOnnxValue.CreateFromTensor(_decHidden, new DenseTensor<float>(encoderHidden, hiddenDims))
        };
        if (_decEncAttention is not null)
            inputs.Add(MaskValue(_decEncAttention, srcLen, _decMaskInt32));

        using var results = _decoder.Run(inputs);
        var logits = results.First(r => r.Name == _decLogits).AsTensor<float>();
        var dims = logits.Dimensions;
        var vocab = dims.Length >= 3 ? dims[2] : dims[dims.Length - 1];
        var seq = dims.Length >= 2 ? dims[1] : 1;
        var last = Math.Max(0, seq - 1);
        var best = float.NegativeInfinity;
        var bestId = EosId;
        for (var i = 0; i < vocab; i++)
        {
            var v = dims.Length >= 3 ? logits[0, last, i] : logits.GetValue(last * vocab + i);
            if (v > best)
            {
                best = v;
                bestId = i;
            }
        }
        return bestId;
    }

    private static DenseTensor<long> CreateIds64(IReadOnlyList<int> ids)
    {
        var data = new long[ids.Count];
        for (var i = 0; i < ids.Count; i++) data[i] = ids[i];
        return new DenseTensor<long>(data, new[] { 1, ids.Count });
    }

    private static DenseTensor<int> CreateIds32(IReadOnlyList<int> ids)
    {
        var data = new int[ids.Count];
        for (var i = 0; i < ids.Count; i++) data[i] = ids[i];
        return new DenseTensor<int>(data, new[] { 1, ids.Count });
    }

    private static NamedOnnxValue IdsValue(string name, IReadOnlyList<int> ids, bool asInt32)
        => asInt32
            ? NamedOnnxValue.CreateFromTensor(name, CreateIds32(ids))
            : NamedOnnxValue.CreateFromTensor(name, CreateIds64(ids));

    private static NamedOnnxValue MaskValue(string name, int length, bool asInt32)
    {
        if (asInt32)
        {
            var data = new int[length];
            Array.Fill(data, 1);
            return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<int>(data, new[] { 1, length }));
        }
        var longs = new long[length];
        Array.Fill(longs, 1L);
        return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(longs, new[] { 1, length }));
    }

    private static bool IsInt32(InferenceSession session, string name)
        => session.InputMetadata[name].ElementDataType == TensorElementType.Int32;

    private static string? FindInput(InferenceSession session, string hint)
        => session.InputMetadata.Keys.FirstOrDefault(k => k.Contains(hint, StringComparison.OrdinalIgnoreCase));

    private static string? FindOutput(InferenceSession session, string hint)
        => session.OutputMetadata.Keys.FirstOrDefault(k => k.Contains(hint, StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _encoder.Dispose(); } catch { }
        try { _decoder.Dispose(); } catch { }
    }
}
