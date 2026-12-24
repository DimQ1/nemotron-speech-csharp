using System.Text.Json;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>
/// The voice library (spike 8.2): named people, and unfamiliar ones under a number, with a bounded set of vectors per model. The single writer of
/// <c>voices/library.json</c> (atomic writes), thread-safe. Local only: nothing here exports, syncs or logs a vector, and no audio is
/// ever stored. The number of people has no limit; what is kept of ONE person is bounded: at most <see cref="MaxVectorsPerSpace"/> vectors per model, the two
/// most alike are merged (duration weighted) when a new one arrives, so the library improves with use without a running average that would drift.
/// A library of many people is not written again for every voice that was heard: from <see cref="JournalFromBytes"/> on a change is appended to
/// <c>library.changes.jsonl</c>, which is folded into the file from time to time. Whatever is forgotten leaves the disk at once.
/// </summary>
public sealed class VoiceLibrary
{
    /// <summary>Vectors kept per person and vector space (each is the mean of one recording's windows).</summary>
    public const int MaxVectorsPerSpace = 12;

    /// <summary>A smaller library is written as a whole every time (one plain file, a few milliseconds).</summary>
    public const long JournalFromBytes = 1_000_000;

    private readonly string? _file;
    private readonly long _journalFrom;
    private long _fileBytes;
    private long _journalBytes;
    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private VoiceLibraryDocument _doc = new();
    private HashSet<string> _learned = new(StringComparer.Ordinal);

    /// <param name="file">Path of <c>library.json</c>; null keeps the library in memory (tests).</param>
    public VoiceLibrary(string? file = null, Func<DateTimeOffset>? now = null) : this(file, now, JournalFromBytes)
    {
    }

    internal VoiceLibrary(string? file, Func<DateTimeOffset>? now, long journalFrom)
    {
        _file = file;
        _journalFrom = journalFrom;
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

    internal static string JournalOf(string file) => Path.ChangeExtension(file, ".changes.jsonl");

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
            _fileBytes = new FileInfo(_file).Length;
            ReadJournal();
            foreach (var vector in _doc.People.SelectMany(p => p.Vectors))
                vector.Space = string.Intern(vector.Space); // one text for thousands of vectors
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            LoadProblem = ex.Message;
            try
            {
                var stamp = $"{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(_file, Path.ChangeExtension(_file, $".corrupt-{stamp}.json"));
                if (File.Exists(JournalOf(_file)))
                    File.Move(JournalOf(_file), Path.ChangeExtension(_file, $".corrupt-{stamp}.changes.json"));
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
                IsReadOnly = true; // cannot even move it away: do not overwrite what may be recoverable
            }
        }
    }

    // The changes since the file was written. A line the app could not finish (it was killed) is left out, the others count.
    private void ReadJournal()
    {
        var path = JournalOf(_file!);
        if (!File.Exists(path))
            return;
        var damaged = false;
        var first = true;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The library file itself is fine: it must not be moved aside, and not be written without these changes.
            LoadProblem = ex.Message;
            IsReadOnly = true;
            return;
        }
        foreach (var line in lines)
        {
            VoiceLibraryChange? change;
            try
            {
                change = JsonSerializer.Deserialize(line, VoiceJsonContext.Default.VoiceLibraryChange);
            }
            catch (JsonException)
            {
                change = null;
            }
            if (first && change?.Journal != (_doc.Journal ?? 0))
                return; // older than the file: everything in it is in the file already
            first = false;
            if (change is null)
                damaged = true;
            else
                Apply(change);
        }
        _journalBytes = new FileInfo(path).Length;
        if (damaged && !IsReadOnly)
        {
            try
            {
                Save(); // the next line must not continue the unfinished one
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _fileBytes = 0; // the next change writes the whole file
            }
        }
    }

    private void Apply(VoiceLibraryChange change)
    {
        if (change.Removed is { } removed)
        {
            _doc.People.RemoveAll(p => p.Id == removed);
            _doc.NotSame.RemoveAll(p => p.Contains(removed));
        }
        if (change.Person is { } person)
        {
            var at = _doc.People.FindIndex(p => p.Id == person.Id);
            if (at < 0)
                _doc.People.Add(person);
            else
                _doc.People[at] = person;
        }
        if (change.NextNumber is { } next)
            _doc.NextNumber = Math.Max(_doc.NextNumber, next);
        if (change.NotSame is { Length: 2 } pair)
            _doc.NotSame.Add(pair);
    }

    /// <summary>Writes the whole library; the changes file is part of it then.</summary>
    private void Save()
    {
        if (_file is null || IsReadOnly)
            return;
        var journal = JournalOf(_file);
        var before = _doc.Journal;
        if (File.Exists(journal))
            _doc.Journal = (before ?? 0) + 1; // from here on the changes file is an old one, even if it cannot be deleted
        try
        {
            HistoryJson.WriteLargeAtomic(_file, _doc, VoiceJsonContext.Default.VoiceLibraryDocument);
        }
        catch
        {
            _doc.Journal = before;
            throw;
        }
        _fileBytes = new FileInfo(_file).Length;
        _journalBytes = 0;
        try
        {
            File.Delete(journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _fileBytes = 0; // nothing may be appended to it: the next change writes the whole file again
        }
    }

    private void Append(IReadOnlyList<VoiceLibraryChange> changes)
    {
        var journal = JournalOf(_file!);
        using var lines = new MemoryStream();
        foreach (var change in _journalBytes == 0 ? changes.Prepend(new VoiceLibraryChange { Journal = _doc.Journal ?? 0 }) : changes)
        {
            JsonSerializer.Serialize(lines, change, VoiceJsonContext.Default.VoiceLibraryChange);
            lines.WriteByte((byte)'\n');
        }
        using var file = new FileStream(journal, _journalBytes == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.Read);
        lines.WriteTo(file);
        file.Flush();
        _journalBytes = file.Position;
    }

    /// <summary>Saves what changed. Without <paramref name="changes"/> the whole file is written: what was removed must be gone from the disk.</summary>
    private void Commit(params IReadOnlyList<VoiceLibraryChange> changes)
    {
        if (_file is not null && !IsReadOnly)
        {
            if (changes.Count == 0 || _fileBytes < _journalFrom || _journalBytes > Math.Max(_journalFrom, _fileBytes / 2))
            {
                Save();
            }
            else
            {
                try
                {
                    Append(changes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Save();
                }
            }
        }
        Changed?.Invoke();
    }

    private static VoiceLibraryChange State(VoicePerson person) => new() { Person = person };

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

    /// <summary>People without a name, remembered under a number.</summary>
    public int UnknownCount
    {
        get
        {
            lock (_gate)
                return _doc.People.Count(p => !p.IsNamed);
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

    /// <summary>Of <see cref="CountUsable"/>: people without a name.</summary>
    public int CountUsableUnknown(string space)
    {
        lock (_gate)
            return _doc.People.Count(p => !p.IsNamed && p.Vectors.Any(v => v.Space == space));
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
    /// <remarks>Kept until the vectors change; the array is shared, do not write to it.</remarks>
    public static float[]? CentroidOf(VoicePerson person, string space) => person.Centroids.Of(person.Vectors, space);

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
            Commit(State(person));
            return person.Clone();
        }
    }

    /// <summary>Remembers an unfamiliar person under the next free number. Null when none of <paramref name="vectors"/> is usable.</summary>
    public VoicePerson? AddUnknown(IEnumerable<VoiceVector> vectors)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var now = _now();
            var person = new VoicePerson { Id = NextId(), CreatedAt = now, UpdatedAt = now, HeardAt = now };
            foreach (var v in vectors)
                Append(person, v);
            if (person.Vectors.Count == 0)
                return null;
            person.Number = Math.Max(_doc.NextNumber, _doc.People.Select(p => p.Number ?? 0).DefaultIfEmpty(0).Max() + 1);
            _doc.NextNumber = person.Number.Value + 1;
            _doc.People.Add(person);
            Commit(new VoiceLibraryChange { Person = person, NextNumber = _doc.NextNumber });
            return person.Clone();
        }
    }

    /// <summary>The voice was recognised again (a recording of <paramref name="at"/>).</summary>
    public void Heard(string personId, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (IsReadOnly || _doc.People.Find(p => p.Id == personId) is not { } person || person.HeardAt >= at)
                return;
            person.HeardAt = at;
            Commit(State(person));
        }
    }

    /// <summary>
    /// Adds vectors to a person (bounded: the two most alike vectors of a space are merged beyond <see cref="MaxVectorsPerSpace"/>). A second vector of
    /// the same recording and space replaces the first: computing a recording again must not make it count twice.
    /// </summary>
    public bool AddVectors(string personId, IEnumerable<VoiceVector> vectors)
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var person = _doc.People.Find(p => p.Id == personId);
            if (person is null)
                return false;
            foreach (var v in vectors)
            {
                if (v.Source is { Length: > 0 } source && VoiceMath.Decode(v.Data) is not null)
                    person.Vectors.RemoveAll(o => o.Space == v.Space && o.Source == source);
                Append(person, v);
            }
            person.UpdatedAt = _now();
            Commit(State(person));
            return true;
        }
    }

    /// <summary>People whose vectors changed since the last call: only they can have become alike to somebody.</summary>
    internal IReadOnlySet<string> TakeLearned()
    {
        lock (_gate)
        {
            var learned = _learned;
            _learned = new HashSet<string>(StringComparer.Ordinal);
            return learned;
        }
    }

    private void Append(VoicePerson person, VoiceVector vector)
    {
        if (VoiceMath.Decode(vector.Data) is null || vector.Space.Length == 0)
            return;
        _learned.Add(person.Id);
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

    /// <summary>Gives a person a (new) name; an unfamiliar one stops being a number. False when the name is empty or taken.</summary>
    /// <param name="namedIn">The recording the user typed the name in, if any (<see cref="VoicePerson.NamedIn"/>).</param>
    public bool Rename(string personId, string name, string? namedIn = null)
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
            person.NamedIn = namedIn;
            person.UpdatedAt = _now();
            Commit(State(person));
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
            if (from.HeardAt is { } heard && !(into.HeardAt >= heard))
                into.HeardAt = heard;
            if (from.CreatedAt < into.CreatedAt)
                into.CreatedAt = from.CreatedAt;
            _doc.People.Remove(from);
            _doc.NotSame.RemoveAll(p => p.Contains(fromId));
            Commit(new VoiceLibraryChange { Removed = fromId, Person = into });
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
            Commit(new VoiceLibraryChange { NotSame = [idA, idB] });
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

    /// <summary>Remembers the recording whose speaker the user named (see <see cref="VoicePerson.NamedIn"/>).</summary>
    public void SetNamedIn(string personId, string? recordingId)
    {
        lock (_gate)
        {
            if (IsReadOnly || _doc.People.Find(p => p.Id == personId) is not { } person || person.NamedIn == recordingId)
                return;
            person.NamedIn = recordingId;
            Commit(State(person));
        }
    }

    /// <summary>Drops people without a question (unfamiliar ones nobody has heard for long); named people are never dropped here.</summary>
    public int DropUnknown(IReadOnlyCollection<string> personIds)
    {
        lock (_gate)
        {
            if (IsReadOnly || personIds.Count == 0)
                return 0;
            var removed = _doc.People.RemoveAll(p => !p.IsNamed && personIds.Contains(p.Id));
            if (removed > 0)
            {
                _doc.NotSame.RemoveAll(p => p.Any(personIds.Contains));
                Commit();
            }
            return removed;
        }
    }

    /// <summary>"Delete all voices": removes every person and deletes the library file (and the folder when it is then empty).</summary>
    public int DeleteAll()
    {
        lock (_gate)
        {
            ThrowIfReadOnly();
            var count = _doc.People.Count;
            _doc = new VoiceLibraryDocument { Journal = _doc.Journal };
            if (_file is not null)
            {
                try
                {
                    File.Delete(JournalOf(_file));
                    if (File.Exists(_file))
                        File.Delete(_file);
                    _doc.Journal = null;
                    (_fileBytes, _journalBytes) = (0, 0);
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
