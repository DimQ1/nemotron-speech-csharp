using System.Text;

namespace SpeechLib.Diarization.Tests;

/// <summary>
/// A hand-encoded ONNX model for tests that need a real ONNX Runtime session without a model file:
/// <c>y[N, 80] = ReduceMax(x[N, T, 80], axis 1)</c> (the shape of a CAM++ front end feeding a "model" whose embedding is the mean
/// feature vector). Dynamic batch and time axes, like CAM++.
/// </summary>
internal static class TinyOnnx
{
    public static byte[] MaxOverTime()
    {
        var node = Cat(Str(1, "x"), Str(2, "y"), Str(3, "max"), Str(4, "ReduceMax"),
            Msg(5, Cat(Str(1, "axes"), Varint(20, 7), Varint(8, 1))),       // INTS axes=[1]
            Msg(5, Cat(Str(1, "keepdims"), Varint(20, 2), Varint(3, 0)))); // INT keepdims=0
        var graph = Cat(Msg(1, node), Str(2, "tiny"),
            Msg(11, ValueInfo("x", [("N", -1), ("T", -1), (null, 80)])),
            Msg(12, ValueInfo("y", [("N", -1), (null, 80)])));
        return Cat(Varint(1, 8), Msg(7, graph), Msg(8, Varint(2, 13)));
    }

    /// <summary>
    /// A "hybrid-like" graph: <c>waveform[N, T]</c> in, TWO outputs in this order: <c>logits[N, 1] = ReduceMax</c> (the classifier head that TitaNet exposes first)
    /// and <c>embedding[N, 1] = ReduceMin</c>. A reader that takes the first output gets the wrong number.
    /// </summary>
    public static byte[] WaveformTwoOutputs()
    {
        var max = Cat(Str(1, "waveform"), Str(2, "logits"), Str(3, "max"), Str(4, "ReduceMax"),
            Msg(5, Cat(Str(1, "axes"), Varint(20, 7), Varint(8, 1))));
        var min = Cat(Str(1, "waveform"), Str(2, "embedding"), Str(3, "min"), Str(4, "ReduceMin"),
            Msg(5, Cat(Str(1, "axes"), Varint(20, 7), Varint(8, 1))));
        var graph = Cat(Msg(1, max), Msg(1, min), Str(2, "tinywave"),
            Msg(11, ValueInfo("waveform", [("N", -1), ("T", -1)])),
            Msg(12, ValueInfo("logits", [("N", -1), (null, 1)])),
            Msg(12, ValueInfo("embedding", [("N", -1), (null, 1)])));
        return Cat(Varint(1, 8), Msg(7, graph), Msg(8, Varint(2, 13)));
    }

    private static byte[] ValueInfo(string name, (string? Param, long Value)[] dims)
    {
        var shape = Cat(dims.Select(d => Msg(1, d.Param is null ? Varint(1, d.Value) : Str(2, d.Param))).ToArray());
        var tensor = Cat(Varint(1, 1), Msg(2, shape));   // elem_type FLOAT, shape
        return Cat(Str(1, name), Msg(2, Msg(1, tensor)));
    }

    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Tag(int field, int wire) => Raw((ulong)((field << 3) | wire));

    private static byte[] Raw(ulong v)
    {
        var b = new List<byte>();
        while (v >= 0x80) { b.Add((byte)(v | 0x80)); v >>= 7; }
        b.Add((byte)v);
        return [.. b];
    }

    private static byte[] Varint(int field, long v) => Cat(Tag(field, 0), Raw((ulong)v));

    private static byte[] Msg(int field, byte[] body) => Cat(Tag(field, 2), Raw((ulong)body.Length), body);

    private static byte[] Str(int field, string s) => Msg(field, Encoding.UTF8.GetBytes(s));
}
