using SpeechLib.Audio;
using SpeechLib.AudioStorage;
using VoiceType.Uno.History;
using VoiceType.Uno.Localization;

namespace VoiceType.Uno.Services;

/// <summary>
/// Reads any audio file the platform can decode: Ogg Opus (History's own audio) and WAV everywhere, and on Windows (Media Foundation) also MP3, M4A/AAC,
/// FLAC, WMA and the rest. Used by Menu > Import audio files, the MCP import and transcribe tools. Not compiled for iOS (no NAudio there).
/// </summary>
internal sealed class AppAudioFileReader : IAudioFileReader
{
    public float[] ReadMono(string path, int sampleRate)
    {
        Span<byte> magic = stackalloc byte[4];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) < 4)
                throw new InvalidDataException("The file is too short to be audio.");
        }
        if (!magic.SequenceEqual("OggS"u8))
            return AudioUtils.LoadFile(path, sampleRate);
        try
        {
            return RecordingAudioReader.ReadMono(path, sampleRate);
        }
        catch (InvalidDataException) when (OperatingSystem.IsWindows())
        {
            // Not Opus (Ogg Vorbis, FLAC in Ogg): Media Foundation decodes it when the machine has the codec.
            try
            {
                return AudioUtils.LoadFile(path, sampleRate);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidDataException(Loc.T("Import.Error.OggNotOpus"));
            }
        }
        catch (InvalidDataException)
        {
            throw new InvalidDataException(Loc.T("Import.Error.OggNotOpus"));
        }
    }
}
