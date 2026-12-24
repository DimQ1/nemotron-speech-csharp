using System.Numerics;
using System.Runtime.InteropServices;

namespace VoiceType.Uno.Voices;

/// <summary>Vector arithmetic of the library: unit vectors, cosine, weighted centroids, storage as bytes.</summary>
public static class VoiceMath
{
    public static float[] Normalize(ReadOnlySpan<float> v)
    {
        double n = 0;
        foreach (var x in v)
            n += (double)x * x;
        n = Math.Sqrt(n);
        var result = new float[v.Length];
        if (n > 1e-12)
        {
            for (var i = 0; i < v.Length; i++)
                result[i] = (float)(v[i] / n);
        }
        return result;
    }

    /// <summary>Cosine of two vectors of the same length (unit vectors: their dot product); 0 for different lengths.</summary>
    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;
        Vector<float> dots = default, squaresA = default, squaresB = default;
        var i = 0;
        for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var (x, y) = (new Vector<float>(a[i..]), new Vector<float>(b[i..]));
            dots += x * y;
            squaresA += x * x;
            squaresB += y * y;
        }
        double dot = Vector.Sum(dots), na = Vector.Sum(squaresA), nb = Vector.Sum(squaresB);
        for (; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }
        var d = Math.Sqrt(na * nb);
        return d < 1e-12 ? 0 : (float)(dot / d);
    }

    /// <summary>Unit-length weighted mean of vectors (null when there is none or the weights are all zero).</summary>
    public static float[]? Centroid(IEnumerable<(float[] Vector, double Weight)> items)
    {
        double[]? sum = null;
        foreach (var (vector, weight) in items)
        {
            if (weight <= 0 || vector.Length == 0)
                continue;
            sum ??= new double[vector.Length];
            if (sum.Length != vector.Length)
                continue;
            for (var i = 0; i < vector.Length; i++)
                sum[i] += vector[i] * weight;
        }
        if (sum is null)
            return null;
        var f = new float[sum.Length];
        for (var i = 0; i < f.Length; i++)
            f[i] = (float)sum[i];
        var unit = Normalize(f);
        return unit.All(x => x == 0) ? null : unit;
    }

    public static byte[] Encode(ReadOnlySpan<float> v) => MemoryMarshal.AsBytes(v).ToArray();

    /// <summary>Decodes <see cref="Encode"/>; null for bytes that are not a whole number of finite floats.</summary>
    public static float[]? Decode(byte[]? data)
    {
        if (data is null || data.Length == 0 || data.Length % sizeof(float) != 0)
            return null;
        var result = MemoryMarshal.Cast<byte, float>(data).ToArray();
        return result.All(float.IsFinite) ? result : null;
    }

    /// <summary>Case-folded, trimmed, whitespace-collapsed name: the key by which "Anna" and " anna " are the same person.</summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";
        var parts = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(' ', parts).Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
    }
}
