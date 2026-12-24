using Microsoft.ML.OnnxRuntime;

namespace SpeechLib;

/// <summary>
/// Activations of the committed left context of a Parakeet stream: per encoder layer the attention keys and values and the input of
/// the depthwise convolution, one row per trunk frame (80 ms). With them a streaming step encodes only the frames after the
/// committed boundary; the left context is read, not computed again.
/// <para>
/// The rows of a frame come from the encoder run whose step committed the frame, so they saw at least the right context that was
/// required to commit it. Re-encoding a window that starts in the middle of continuous speech is what made the recognizer invent
/// phrases in recordings without pauses; the kept rows still know what was said before the window. They also make a longer left
/// context almost free, so a running stream looks further back than a window that has to be encoded from nothing.
/// </para>
/// <para>
/// An encoder graph takes the rows through inputs that have a default ("nothing cached") and returns the rows of the frames it
/// computed (tools/converters/ParakeetTdt/cached_encoder.py): input <c>[group]cache_[tensor]</c>, output <c>[group]new_[tensor]</c>,
/// shape [1, frames, width]. The rows of an output end with the last frame of the window. Tensors with a common prefix form a group
/// with a frame count of its own: a hybrid model has groups for the layers that run only for some languages ("top_", "ru_"), and a
/// run leaves the group of the other branch without rows. A graph without these inputs re-encodes the whole window on every step.
/// </para>
/// </summary>
internal sealed class ParakeetEncoderCache
{
    private const string InputMark = "cache_";
    private const string OutputMark = "new_";

    private readonly Group _main;       // the layers every run computes
    private readonly Group[] _groups;   // with the main group
    private readonly int _capacity;

    private ParakeetEncoderCache(Group main, Group[] groups, int capacity)
    {
        _main = main;
        _groups = groups;
        _capacity = capacity;
    }

    /// <summary>Frames of left context the cache keeps at most.</summary>
    internal int Capacity => _capacity;

    /// <summary>A cache for the inputs the graph declares, or null when it has none or no left context is wanted.</summary>
    /// <param name="encoder">The encoder session.</param>
    /// <param name="capacity">Trunk frames of left context to keep at most.</param>
    internal static ParakeetEncoderCache? For(InferenceSession encoder, int capacity) =>
        capacity <= 0
            ? null
            : Create(encoder.OverridableInitializerMetadata.ToDictionary(m => m.Key, m => m.Value.Dimensions), encoder.OutputMetadata.Keys.ToHashSet(), capacity);

    /// <param name="inputs">Optional inputs of the graph with their shapes [1, frames, width]; a negative frame count is "any".</param>
    /// <param name="outputs">Output names of the graph.</param>
    /// <param name="capacity">Trunk frames of left context to keep at most.</param>
    internal static ParakeetEncoderCache? Create(IReadOnlyDictionary<string, int[]> inputs, IReadOnlySet<string> outputs, int capacity)
    {
        var groups = new SortedDictionary<string, List<Store>>(StringComparer.Ordinal);
        foreach (var (name, shape) in inputs.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            int mark = name.IndexOf(InputMark, StringComparison.Ordinal);
            if (mark < 0 || shape.Length != 3 || shape[0] != 1 || shape[2] <= 0)
                continue;
            var output = name[..mark] + OutputMark + name[(mark + InputMark.Length)..];
            if (!outputs.Contains(output))
                return null;   // half an interface: nothing could be carried to the next step
            if (!groups.TryGetValue(name[..mark], out var stores))
                groups[name[..mark]] = stores = [];
            stores.Add(new Store(name, output, shape[1] > 0 ? shape[1] : null, shape[2], capacity));
        }

        if (!groups.Remove("", out var main))
            return null;
        var mainGroup = new Group([.. main]);
        return new ParakeetEncoderCache(mainGroup, [mainGroup, .. groups.Values.Select(s => new Group([.. s]))], capacity);
    }

    internal void Clear()
    {
        foreach (var group in _groups)
            group.Count = 0;
    }

    /// <summary>
    /// Frames right before <paramref name="boundaryFrame"/> that need no encoding: the left context of a window that continues
    /// there. 0 = nothing to continue from (stream start, after a skipped pause or a flush).
    /// </summary>
    internal int Held(long boundaryFrame) => _main.Held(boundaryFrame);

    /// <summary>
    /// Adds the inputs of a run over a window whose left context is what <see cref="Held"/> says, for every group that has rows.
    /// They read this object's memory: dispose them before the next <see cref="Advance"/>.
    /// </summary>
    internal void AddInputs(long boundaryFrame, List<string> names, List<OrtValue> values)
    {
        foreach (var group in _groups)
        {
            int count = group.Held(boundaryFrame);
            if (count == 0)
                continue;
            foreach (var store in group.Stores)
            {
                names.Add(store.Input);
                values.Add(store.CreateValue(count));
            }
        }
    }

    /// <summary>
    /// Takes the rows up to <paramref name="boundaryFrame"/> from an encoder run. A group that contributed to the run is extended,
    /// any other starts anew with the rows the run computed; a group it did not compute (the other branch of a hybrid) is emptied.
    /// </summary>
    /// <param name="output">Data and frame count of an output of the run.</param>
    /// <param name="windowStartFrame">Absolute first frame of the window.</param>
    /// <param name="previousBoundaryFrame">Committed boundary the run started from (absolute).</param>
    /// <param name="boundaryFrame">Committed boundary after the step (absolute).</param>
    internal void Advance(OutputReader output, long windowStartFrame, long previousBoundaryFrame, long boundaryFrame)
    {
        output(_main.Stores[0].Output, out int mainFrames);
        long windowEnd = (_main.Held(previousBoundaryFrame) > 0 ? previousBoundaryFrame : windowStartFrame) + mainFrames;
        foreach (var group in _groups)
        {
            int held = group.Held(previousBoundaryFrame);
            group.Count = 0;
            output(group.Stores[0].Output, out int computed);
            long firstFrame = windowEnd - computed;
            // Not usable for a later step: the branch did not run, its rows do not continue the held ones, or the boundary lies outside them.
            if (computed == 0 || (held > 0 && firstFrame != previousBoundaryFrame) || boundaryFrame < firstFrame || boundaryFrame > windowEnd)
                continue;

            int taken = (int)(boundaryFrame - firstFrame);
            int count = Math.Min(_capacity, held + taken);
            bool complete = true;
            foreach (var store in group.Stores)
            {
                var rows = output(store.Output, out int frames);
                if (frames != computed)
                {
                    complete = false;
                    break;
                }

                store.Append(rows[..(taken * store.Width)], held, count);
            }

            if (complete)
            {
                group.Count = count;
                group.EndFrame = boundaryFrame;
            }
        }
    }

    /// <summary>Data of a graph output [1, frames, width].</summary>
    internal delegate ReadOnlySpan<float> OutputReader(string name, out int frames);

    private sealed class Group(Store[] stores)
    {
        public Store[] Stores { get; } = stores;

        /// <summary>Frames held.</summary>
        public int Count { get; set; }

        /// <summary>Absolute frame after the last one held.</summary>
        public long EndFrame { get; set; }

        public int Held(long boundaryFrame) => EndFrame == boundaryFrame ? Count : 0;
    }

    /// <summary>The rows of one tensor. With a fixed frame count (convolutions) there are always that many, zeros before the first real one.</summary>
    private sealed class Store(string input, string output, int? fixedFrames, int width, int capacity)
    {
        /// <summary>Rows that can be appended before the held ones have to move to the front of the buffer.</summary>
        private const int Slack = 48;

        private float[] _data = [];   // allocated with the first rows, at its final size: a hybrid may never run one of its branches
        private int _start;           // first held row

        public string Input { get; } = input;
        public string Output { get; } = output;
        public int Width { get; } = width;

        public OrtValue CreateValue(int count)
        {
            int frames = fixedFrames ?? count;
            return OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, _data.AsMemory(_start * Width, frames * Width), [1, frames, Width]);
        }

        /// <summary>Appends <paramref name="rows"/> to the <paramref name="held"/> rows there are and keeps the last <paramref name="count"/>.</summary>
        public void Append(ReadOnlySpan<float> rows, int held, int count)
        {
            if (fixedFrames is { } needed)
            {
                if (held == 0 && _data.Length > 0)
                    _data.AsSpan(_start * Width, needed * Width).Clear();
                held = count = needed;
            }

            int fresh = Math.Min(rows.Length / Width, count);
            int kept = count - fresh;
            int from = _start + held - kept;
            if ((from + count) * Width > _data.Length)
            {
                if (_data.Length == 0)
                    _data = new float[((fixedFrames ?? capacity) + Slack) * Width];
                else
                    _data.AsSpan(from * Width, kept * Width).CopyTo(_data);   // at the end of the buffer: the kept rows move to its front
                from = 0;
            }

            rows[^(fresh * Width)..].CopyTo(_data.AsSpan((from + kept) * Width));
            _start = from;
        }
    }
}
