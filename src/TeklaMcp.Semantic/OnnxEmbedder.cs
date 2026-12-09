using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace TeklaMcp.Semantic;

/// <summary>
/// Sentence embeddings with an e5-family ONNX model (BERT/XLM-R encoder): mean pooling over the
/// attention mask, then L2 normalization. E5 expects "query: " / "passage: " prefixes.
/// </summary>
public sealed class OnnxEmbedder : IDisposable
{
    public static readonly string[] ModelFileNames =
        { "model_quantized.onnx", "model_int8.onnx", "model_uint8.onnx", "model.onnx", Path.Combine("onnx", "model_quantized.onnx"), Path.Combine("onnx", "model.onnx") };

    private readonly InferenceSession _session;
    private readonly UnigramTokenizer _tokenizer;
    private readonly int _maxTokens;
    private readonly bool _wantsTokenTypes;

    public string ModelPath { get; }
    public string ModelId { get; }
    public int Dimension { get; private set; }

    private OnnxEmbedder(InferenceSession session, UnigramTokenizer tokenizer, string modelPath, int maxTokens)
    {
        _session = session;
        _tokenizer = tokenizer;
        _maxTokens = maxTokens;
        ModelPath = modelPath;
        var info = new FileInfo(modelPath);
        ModelId = info.Name + ":" + info.Length + ":" + tokenizer.VocabSize + ":" + maxTokens;
        _wantsTokenTypes = session.InputMetadata.ContainsKey("token_type_ids");
    }

    /// <summary>Find model + tokenizer in <paramref name="folder"/>; null with a reason when missing.</summary>
    public static string? FindModel(string folder, out string? tokenizerPath, out string reason)
    {
        tokenizerPath = null;
        reason = "";
        if (!Directory.Exists(folder)) { reason = "model folder not found: " + folder; return null; }
        var model = ModelFileNames.Select(f => Path.Combine(folder, f)).FirstOrDefault(File.Exists);
        var tok = Path.Combine(folder, "tokenizer.json");
        if (model == null) { reason = "no model_quantized.onnx / model.onnx in " + folder; return null; }
        if (!File.Exists(tok)) { reason = "no tokenizer.json in " + folder; return null; }
        tokenizerPath = tok;
        return model;
    }

    public static OnnxEmbedder Load(string modelPath, string tokenizerPath, int maxTokens = 128)
    {
        var tokenizer = UnigramTokenizer.Load(tokenizerPath);
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
        };
        var session = new InferenceSession(modelPath, options);
        var embedder = new OnnxEmbedder(session, tokenizer, modelPath, Math.Max(16, Math.Min(512, maxTokens)));
        embedder.Dimension = embedder.Embed(new[] { "probe" }, true)[0].Length;
        return embedder;
    }

    public float[][] Embed(IReadOnlyList<string> texts, bool isQuery)
    {
        var prefix = isQuery ? "query: " : "passage: ";
        var encoded = texts.Select(t => _tokenizer.Encode(prefix + t, _maxTokens)).ToList();
        var batch = encoded.Count;
        var length = encoded.Max(e => e.Count);
        var ids = new DenseTensor<long>(new[] { batch, length });
        var mask = new DenseTensor<long>(new[] { batch, length });
        var types = new DenseTensor<long>(new[] { batch, length });
        for (var b = 0; b < batch; b++)
            for (var i = 0; i < length; i++)
            {
                var has = i < encoded[b].Count;
                ids[b, i] = has ? encoded[b][i] : _tokenizer.PadId;
                mask[b, i] = has ? 1 : 0;
            }

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", ids),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask),
        };
        if (_wantsTokenTypes) inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", types));

        using var outputs = _session.Run(inputs);
        var output = outputs.First().AsTensor<float>();
        var dims = output.Dimensions.ToArray();
        var result = new float[batch][];
        if (dims.Length == 2)
        {
            for (var b = 0; b < batch; b++)
            {
                var v = new float[dims[1]];
                for (var d = 0; d < dims[1]; d++) v[d] = output[b, d];
                result[b] = Normalize(v);
            }
            return result;
        }
        var hidden = dims[2];
        for (var b = 0; b < batch; b++)
        {
            var v = new float[hidden];
            var count = 0;
            for (var i = 0; i < length; i++)
            {
                if (mask[b, i] == 0) continue;
                count++;
                for (var d = 0; d < hidden; d++) v[d] += output[b, i, d];
            }
            if (count > 0) for (var d = 0; d < hidden; d++) v[d] /= count;
            result[b] = Normalize(v);
        }
        return result;
    }

    public static float[] Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        var norm = (float)Math.Sqrt(sum);
        if (norm > 0) for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }

    public void Dispose() => _session.Dispose();
}
