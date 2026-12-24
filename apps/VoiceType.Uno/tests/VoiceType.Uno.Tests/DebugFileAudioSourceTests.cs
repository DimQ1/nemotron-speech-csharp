using SpeechLib;
using SpeechLib.Models;
using VoiceType.Uno.Services.Audio;
using Xunit;

namespace VoiceType.Uno.Tests;

public sealed class DebugFileAudioSourceTests
{
    private sealed class Devices : IAudioSourceFactory
    {
        public int Opened;

        public IAudioSource Create(CaptureMode mode, int sampleRate)
        {
            Opened++;
            throw new InvalidOperationException("a real device");
        }
    }

    [Theory]
    [InlineData(null)]          // no such file
    [InlineData("not a wav")]   // unreadable
    [InlineData("")]            // empty
    public void FileThatCannotBeUsed_NeverOpensADevice(string? content)
    {
        var path = Path.Combine(Path.GetTempPath(), "vt-audio-" + Guid.NewGuid().ToString("N") + ".wav");
        if (content is not null)
            File.WriteAllText(path, content);
        try
        {
            var devices = new Devices();
            var factory = DebugFileAudioSourceFactory.Wrap(devices, path);

            foreach (var mode in new[] { CaptureMode.Mic, CaptureMode.Loopback, CaptureMode.Mix })
                Assert.Contains(path, Assert.Throws<InvalidOperationException>(() => factory.Create(mode, 16000)).Message);
            Assert.Equal(0, devices.Opened);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WithoutTheVariable_TheDevicesStay()
    {
        var devices = new Devices();
        Assert.Same(devices, DebugFileAudioSourceFactory.Wrap(devices, null));
    }
}
