using System.Text.Json;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>
/// The voice library (spike 8.2): named people with a bounded set of enrolment vectors per model. The single writer of
/// <c>voices/library.json</c> (atomic writes), thread-safe. Local only: nothing here exports, syncs or logs a vector, and no audio is
/// ever stored. Growth is bounded: at most <see cref="MaxVectorsPerSpace"/> vectors per person and model, the two most alike are merged
/// (duration weighted) when a new one arrives, so the library improves with use without growing without limit and without a running
/// average that would drift.
/// </summary>
public sealed class VoiceLibrary
{
    /// <summary>Vectors kept per person and vector space (each is the mean of one recording's windows).</summary>
    public const int MaxVectorsPerSpace = 12;

    /// <summary>The hard ceiling the design is tested for (100 people is the aim).</summary>
    public const int DesignCeiling = 300;

    private readonly string? _file;
    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private VoiceLibraryDocument _doc = new();

    /// <param name="file">Path of <c>library.json</c>; null keeps the library in memory (tests).</param>
    public VoiceLibrary(string? file = null, Func<DateTimeOffset>? now = null)
    {
        _file = file;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        Load();
    }

    /// <summary>Raised after any change (any thread).</summary>
    public event Action? Changed;

    /// <summary>The file has a newer schema than this app writes: it is read as far as possible and never overwritten.</summary>
    public bool IsReadOnly { get; private set; }

    /// <summary>Why the file could not be read (it was moved aside and the library started empty), or null.</summary>
    public string? LoadProblem { get; private set; }

    public static string FileIn(string dataRoot) => Path.Combine(dataRoot, "voices", "library.json");

    private void Load()
    {
        if (_file is null || !File.Exists(_file))
            return;
        try
        {
            var doc = HistoryJson.Read(_file, VoiceJsonContext.Default.VoiceLibraryDocument);
            if (doc.Schema > VoiceLibraryDocument.CurrentSchema)
                IsReadOnly = true;
            _doc = doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            LoadProblem = ex.Message;
            try
            {
                File.Move(_file, Path.ChangeExtension(_file, $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}.json"));
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
                IsReadOnly = true; // cannot even move it away: do not overwrite what may be recoverable
            }
        }
    }

    private void Save()
    {
        if (_file is null || IsReadOnly)
            return;
        HistoryJson.WriteAtomic(_file, _doc, VoiceJsonContext.Default.VoiceLibraryDocument);
    }

    private void Commit()
    {
        Save();
        Changed?.Invoke();
    }

    // ── Reading ───────────────────────────────────────────────────────────

    /// <summary>A copy of every person (the caller may keep it).</summary>
    public IReadOnlyList<VoicePerson> People
    {
        get
        {
            lock (_gate)
                return _doc.People.Select(p => p.Clone()).ToList();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _doc.People.Count;
        }
    }

    public VoicePerson? Find(string? id)
    {
        lock (_gate)
            return _doc.People.Find(p => p.Id == id)?.Clone();
    }

    /// <summary>The person with this name (case and spacing ignored), or null.</summary>
    public VoicePerson? FindByName(string? name)
    {
        var key = VoiceMath.NormalizeName(name);
        if (key.Length == 0)
            return null;
        lock (_gate)
            return _doc.People.Find(p => VoiceMath.NormalizeName(p.Name) == key)?.Clone();
    }

    /// <summary>Number of people who have at least one vector in <paramref name="space"/>: the "L" of the threshold rule.</summary>
    public int CountUsable(string space)
    {
        lock (_gate)
            return _doc.People.Count(p => p.Vectors.Any(v => v.Space == space));
    }

    /// <summary>People who have vectors, none of them in <paramref name="space"/>: the model was switched, they need a new enrolment.</summary>
    public IReadOnlyList<VoicePerson> NeedingReenrol(string space)
    {
        lock (_gate)
            return _doc.People.Where(p => p.Vectors.Count > 0 && p.Vectors.All(v => v.Space != space)).Select(p => p.Clone()).ToList();
    }

    /// <summary>The spaces some person still has vectors in (for "vectors of another model" notes).</summary>
    public IReadOnlyList<string> Spaces()
    {
        lock (_gate)
            return _doc.People.SelectMany(p => p.Vectors).Select(v => v.Space).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Unit centroid of a person's vectors in a space (duration weighted), or null when there is none.</summary>
    public static float[]? CentroidOf(VoicePerson person, string space) =>
        VoiceMath.Centroid(person.Vectors.Where(v => v.Space == space)
            .Select(v => (VoiceMath.Decode(v.Data) ?? [], Math.Max(v.Seconds, 0.1))));

    /// <summary>Seconds of speech behind a person's vectors in a space.</summary>
    public static double SecondsOf(VoicePerson person, string space) =>
        person.Vectors.Where(v => v.Space == space).Sum(v => v.Seconds);

    public bool IsNotSame(string idA, string idB)
    {
        lock (_gate)
            return _doc.NotSame.Any(p => p.Length == 2 && ((p[0] == idA && p[1] == idB) || (p[0] == idB && p[1] == idA)));
    }

    // ── Writing ───────────────────────────────────────────────────────────

    /// <summary>Adds a person with their first vectors. The name must not be taken (<see cref="FindByName"/>).</summary>
    public VoicePerson AddPerson(string name, IEnumerable<VoiceVector> vectors)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var trimmed = name.Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("A person needs a name.", nameof(name));
            if (_doc.People.Any(p => VoiceMath.NormalizeName(p.Name) == VoiceMath.NormalizeName(trimmed)))
                throw new InvalidOperationException($"'{trimmed}' is already in the library.");
            var now = _now();
            var person = new VoicePerson { Id = NextId(), Name = trimmed, CreatedAt = now, UpdatedAt = now };
            foreach (var v in vectors)
                Append(person, v);
            _doc.People.Add(person);
            Commit();
            return person.Clone();
        }
    }

    /// <summary>Adds vectors to a person (bounded: the two most alike vectors of a space are merged beyond <see cref="MaxVectorsPerSpace"/>).</summary>
    public bool AddVectors(string personId, IEnumerable<VoiceVector> vectors)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var person = _doc.People.Find(p => p.Id == personId);
            if (person is null)
                return false;
            foreach (var v in vectors)
                Append(person, v);
            person.UpdatedAt = _now();
            Commit();
            return true;
        }
    }

    private static void Append(VoicePerson person, VoiceVector vector)
    {
        if (VoiceMath.Decode(vector.Data) is null || vector.Space.Length == 0)
            return;
        person.Vectors.Add(vector.Clone());
        while (person.Vectors.Count(v => v.Space == vector.Space) > MaxVectorsPerSpace)
            MergeClosest(person, vector.Space);
    }

    /// <summary>Replaces the two most alike vectors of a space by their duration-weighted mean.</summary>
    private static void MergeClosest(VoicePerson person, string space)
    {
        var items = person.Vectors.Select((v, i) => (V: v, I: i)).Where(x => x.V.Space == space).ToList();
        var decoded = items.Select(x => VoiceMath.Decode(x.V.Data) ?? []).ToList();
        var bestA = 0;
        var bestB = 1;
        var best = float.MinValue;
        for (var a = 0; a < items.Count; a++)
        {
            for (var b = a + 1; b < items.Count; b++)
            {
                var c = VoiceMath.Cosine(decoded[a], decoded[b]);
                if (c > best)
                {
                    best = c;
                    bestA = a;
                    bestB = b;
                }
            }
        }
        var x1 = items[bestA].V;
        var x2 = items[bestB].V;
        var mean = VoiceMath.Centroid([(decoded[bestA], Math.Max(x1.Seconds, 0.1)), (decoded[bestB], Math.Max(x2.Seconds, 0.1))]);
        if (mean is null)
        {
            person.Vectors.Remove(x1);
            return;
        }
        person.Vectors.Remove(x2);
        x1.Data = VoiceMath.Encode(mean);
        x1.Seconds += x2.Seconds;
        x1.AddedAt = x1.AddedAt > x2.AddedAt ? x1.AddedAt : x2.AddedAt;
        if (x1.Source != x2.Source)
            x1.Source = null;
    }

    public bool Rename(string personId, string name)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var person = _doc.People.Find(p => p.Id == personId);
            var trimmed = name.Trim();
            if (person is null || trimmed.Length == 0)
                return false;
            var key = VoiceMath.NormalizeName(trimmed);
            if (_doc.People.Any(p => p.Id != personId && VoiceMath.NormalizeName(p.Name) == key))
                return false;
            person.Name = trimmed;
            person.UpdatedAt = _now();
            Commit();
            return true;
        }
    }

    /// <summary>Folds <paramref name="fromId"/> into <paramref name="intoId"/> (their vectors go along, bounded); the second person is gone.</summary>
    public bool Merge(string intoId, string fromId)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var into = _doc.People.Find(p => p.Id == intoId);
            var from = _doc.People.Find(p => p.Id == fromId);
            if (into is null || from is null || intoId == fromId)
                return false;
            foreach (var v in from.Vectors)
                Append(into, v);
            into.UpdatedAt = _now();
            _doc.People.Remove(from);
            _doc.NotSame.RemoveAll(p => p.Contains(fromId));
            Commit();
            return true;
        }
    }

    public void MarkNotSame(string idA, string idB)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            if (idA == idB || _doc.NotSame.Any(p => p.Length == 2 && ((p[0] == idA && p[1] == idB) || (p[0] == idB && p[1] == idA))))
                return;
            _doc.NotSame.Add([idA, idB]);
            Commit();
        }
    }

    /// <summary>"Forget voice": deletes the person and every vector of theirs. Recordings keep the name that was typed there.</summary>
    public bool Forget(string personId)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var removed = _doc.People.RemoveAll(p => p.Id == personId) > 0;
            if (!removed)
                return false;
            _doc.NotSame.RemoveAll(p => p.Contains(personId));
            Commit();
            return true;
        }
    }

    /// <summary>"Delete all voices": removes every person and deletes the library file (and the folder when it is then empty).</summary>
    public int DeleteAll()
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var count = _doc.People.Count;
            _doc = new VoiceLibraryDocument();
            if (_file is not null)
            {
                try
                {
                    if (File.Exists(_file))
                        File.Delete(_file);
                    var dir = Path.GetDirectoryName(_file);
                    if (dir is not null && Directory.Exists(dir))
                    {
                        foreach (var leftover in Directory.EnumerateFiles(dir, "library.corrupt-*.json"))
                            File.Delete(leftover);
                        if (!Directory.EnumerateFileSystemEntries(dir).Any())
                            Directory.Delete(dir);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // the in-memory library is empty; a locked file is rewritten empty on the next change
                    Save();
                }
            }
            Changed?.Invoke();
            return count;
        }
    }

    private void ThrowIfReadOnly()
    {
        if (IsReadOnly)
            throw new InvalidOperationException("The voice library was written by a newer version of the app and is read only.");
    }

    // Random, never reused: a recording that still links to a forgotten person must not end up pointing at somebody else.
    private string NextId()
    {
        while (true)
        {
            var id = "v" + Guid.NewGuid().ToString("N")[..10];
            if (_doc.People.All(p => p.Id != id))
                return id;
        }
    }
}
