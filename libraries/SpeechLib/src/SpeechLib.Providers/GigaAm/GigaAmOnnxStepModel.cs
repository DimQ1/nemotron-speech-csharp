using Microsoft.ML.OnnxRuntime;
using SpeechLib.Nemotron;

namespace SpeechLib.GigaAm;

/// <summary>
/// ONNX Runtime implementation of <see cref="IRnntStepModel"/> for one GigaAM head: the prediction network (embedding + one LSTM layer
/// + the joint's prediction projection, <c>decoder_&lt;head&gt;.onnx</c>) and the joint (<c>relu(enc + pred)</c> and the output layer,
/// <c>joint_&lt;head&gt;.onnx</c>). The encoder step already delivers the joint's encoder projection, so a joint run is one small
/// matrix product per frame. Buffers are allocated once; the LSTM state ping-pongs between two of them.
/// </summary>
internal sealed class GigaAmOnnxStepModel : IRnntStepModel, IDisposable
{
    private readonly InferenceSession _decoder;
    private readonly InferenceSession _joint;
    private readonly RunOptions _runOptions = new();
    private readonly float[] _encoderOutput;     // shared with the engine: [frames, hidden]
    private readonly int _hidden;
    private readonly int _vocabSize;

    private readonly string[] _decoderInputNames = ["token", "h", "c"];
    private readonly string[] _decoderOutputNames = ["pred", "next_h", "next_c"];
    private readonly long[] _target = new long[1];
    private readonly OrtValue _targetValue;
    private readonly float[][] _h = new float[2][];
    private readonly float[][] _c = new float[2][];
    private readonly OrtValue[] _hValue = new OrtValue[2];
    private readonly OrtValue[] _cValue = new OrtValue[2];
    private readonly float[] _prediction;
    private readonly OrtValue _predictionValue;
    private readonly OrtValue[] _decoderInputs = new OrtValue[3];
    private readonly OrtValue[] _decoderOutputs = new OrtValue[3];
    private int _committed;

    private readonly string[] _jointInputNames = ["enc", "pred"];
    private readonly string[] _jointOutputNames = ["logits"];
    private readonly float[] _frames;
    private readonly OrtValue[] _framesValue;     // [1, n, hidden]; element n - 1 is the view for n frames
    private readonly float[] _logits;
    private readonly OrtValue[] _logitsValue;     // [1, n, vocab]
    private readonly OrtValue[] _jointInputs = new OrtValue[2];
    private readonly OrtValue[] _jointOutputs = new OrtValue[1];

    public GigaAmOnnxStepModel(InferenceSession decoder, InferenceSession joint, GigaAmHeadConfig head, float[] encoderOutput)
    {
        _decoder = decoder;
        _joint = joint;
        _encoderOutput = encoderOutput;
        _hidden = head.PredHidden;
        _vocabSize = head.Classes;

        Require(decoder.InputMetadata, _decoderInputNames, "decoder input");
        Require(decoder.OutputMetadata, _decoderOutputNames, "decoder output");
        Require(joint.InputMetadata, _jointInputNames, "joint input");
        Require(joint.OutputMetadata, _jointOutputNames, "joint output");

        long[] stateShape = [1, 1, _hidden];
        _targetValue = OrtValue.CreateTensorValueFromMemory(_target, [1, 1]);
        for (var i = 0; i < 2; i++)
        {
            _h[i] = new float[_hidden];
            _c[i] = new float[_hidden];
            _hValue[i] = OrtValue.CreateTensorValueFromMemory(_h[i], stateShape);
            _cValue[i] = OrtValue.CreateTensorValueFromMemory(_c[i], stateShape);
        }
        _prediction = new float[_hidden];
        _predictionValue = OrtValue.CreateTensorValueFromMemory(_prediction, stateShape);

        var framesPerChunk = encoderOutput.Length / _hidden;
        _frames = new float[framesPerChunk * _hidden];
        _logits = new float[framesPerChunk * _vocabSize];
        _framesValue = new OrtValue[framesPerChunk];
        _logitsValue = new OrtValue[framesPerChunk];
        for (var n = 1; n <= framesPerChunk; n++)
        {
            _framesValue[n - 1] = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, _frames.AsMemory(0, n * _hidden), [1, n, _hidden]);
            _logitsValue[n - 1] = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, _logits.AsMemory(0, n * _vocabSize), [1, n, _vocabSize]);
        }
    }

    public void Predict(int token)
    {
        _target[0] = token;
        var pending = 1 - _committed;
        _decoderInputs[0] = _targetValue;
        _decoderInputs[1] = _hValue[_committed];
        _decoderInputs[2] = _cValue[_committed];
        _decoderOutputs[0] = _predictionValue;
        _decoderOutputs[1] = _hValue[pending];
        _decoderOutputs[2] = _cValue[pending];
        _decoder.Run(_runOptions, _decoderInputNames, _decoderInputs, _decoderOutputNames, _decoderOutputs);
    }

    public void CommitPrediction() => _committed = 1 - _committed;

    /// <summary>Scores for frames [first, first + count) against the pending prediction: <paramref name="count"/> rows of raw logits (the argmax is the log-softmax's).</summary>
    public ReadOnlySpan<float> JoinFrames(int first, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _framesValue.Length);
        Array.Copy(_encoderOutput, first * _hidden, _frames, 0, count * _hidden);
        _jointInputs[0] = _framesValue[count - 1];
        _jointInputs[1] = _predictionValue;
        _jointOutputs[0] = _logitsValue[count - 1];
        _joint.Run(_runOptions, _jointInputNames, _jointInputs, _jointOutputNames, _jointOutputs);
        return _logits.AsSpan(0, count * _vocabSize);
    }

    public void ResetState()
    {
        for (var i = 0; i < 2; i++)
        {
            Array.Clear(_h[i]);
            Array.Clear(_c[i]);
        }
        _committed = 0;
    }

    public void Dispose()
    {
        _targetValue.Dispose();
        foreach (var value in _hValue)
            value.Dispose();
        foreach (var value in _cValue)
            value.Dispose();
        _predictionValue.Dispose();
        foreach (var value in _framesValue)
            value.Dispose();
        foreach (var value in _logitsValue)
            value.Dispose();
        _runOptions.Dispose();
    }

    private static void Require(IReadOnlyDictionary<string, NodeMetadata> metadata, string[] names, string what)
    {
        foreach (var name in names)
            if (!metadata.ContainsKey(name))
                throw new InvalidDataException($"The graph has no {what} named \"{name}\" (found: {string.Join(", ", metadata.Keys)}).");
    }
}
