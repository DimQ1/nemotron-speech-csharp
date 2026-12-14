using System.Text;

namespace SpeechLib.GigaAm;

/// <summary>
/// The SentencePiece vocabulary of one head, exported as a plain list of pieces (line number = id; the RNN-T blank is the id after
/// the last piece). Both upstream models are unigram models without a dummy prefix, byte fallback or normalisation, so decoding is the
/// concatenation of the pieces with <c>U+2581</c> read as a space, exactly what SentencePiece does; <c>&lt;unk&gt;</c> (id 0) is dropped.
/// </summary>
internal sealed class GigaAmVocabulary
{
    private const char WordMark = '▁';
    private readonly string[] _pieces;

    private GigaAmVocabulary(string[] pieces, int blankId)
    {
        _pieces = pieces;
        BlankId = blankId;
    }

    /// <summary>Id of the RNN-T blank (one past the last piece).</summary>
    public int BlankId { get; }

    public int Count => _pieces.Length;

    public static GigaAmVocabulary Load(string path, int blankId)
    {
        var lines = File.ReadAllText(path, Encoding.UTF8).Split('\n');
        var count = lines.Length;
        while (count > 0 && lines[count - 1].Length == 0)
            count--;
        var pieces = new string[count];
        for (var i = 0; i < count; i++)
            pieces[i] = lines[i].TrimEnd('\r');
        if (pieces.Length != blankId)
            throw new InvalidDataException($"{path} has {pieces.Length} pieces but the blank id is {blankId} (the blank follows the last piece).");
        return new GigaAmVocabulary(pieces, blankId);
    }

    public static GigaAmVocabulary FromPieces(IReadOnlyList<string> pieces) =>
        new(pieces.ToArray(), pieces.Count);

    /// <summary>The text of one token (<c>U+2581</c> as a space); empty for <c>&lt;unk&gt;</c>, the blank and ids outside the vocabulary.</summary>
    public string Piece(int id)
    {
        if (id <= 0 || id >= _pieces.Length)
            return "";
        var piece = _pieces[id];
        return piece.Contains(WordMark) ? piece.Replace(WordMark, ' ') : piece;
    }

    /// <summary>True when the token starts a word (its piece begins with the word mark or is a bare word mark).</summary>
    public bool StartsWord(int id) => id > 0 && id < _pieces.Length && _pieces[id].Length > 0 && _pieces[id][0] == WordMark;

    public string Decode(IEnumerable<int> ids)
    {
        var sb = new StringBuilder();
        foreach (var id in ids)
            sb.Append(Piece(id));
        return sb.ToString();
    }
}
