using HuiYi.Audio;

namespace HuiYi.Tests;

/// The macOS platform (built and run only on a Mac). Capture itself needs the user's permission
/// and real devices, so it is checked by hand with huiyi-cli (AGENTS.md › Verifying), not here.
[Collection("AI key store")]
public sealed class MacPlatformTests : IDisposable
{
    private readonly string originalRoaming = Paths.Roaming;
    private readonly string originalLocal = Paths.Local;
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    // A Keychain service of its own, so the app's real keys are never touched.
    private readonly KeychainKeyStore keychain = new("io.github.lingyichen.huiyi.tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Paths.Roaming = originalRoaming;
        Paths.Local = originalLocal;
        AIKey.Backend = originalBackend;
        keychain.Remove("a");
        keychain.Remove("b");
    }

    [Fact]
    public void FilesGoToApplicationSupportWithLocalApart()
    {
        Paths.Roaming = MacPlatform.DefaultRoaming;
        Paths.Local = MacPlatform.DefaultLocal;
        AIKey.Backend = null;
        MacPlatform.Apply();
        var support = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
        Assert.Equal(Path.Combine(support, "HuiYi"), Paths.Roaming);
        Assert.Equal(Path.Combine(support, "HuiYi", "Local"), Paths.Local);
        Assert.NotEqual(Paths.Roaming, Paths.Local);
        var store = Assert.IsType<KeychainKeyStore>(AIKey.Backend);
        Assert.Equal(KeychainKeyStore.DefaultService, store.Service);
    }

    [Fact]
    public void AHostsOwnPathsAndKeyStoreAreKept()
    {
        var mine = new FolderKeyStore();
        Paths.Roaming = "/tmp/huiyi-host-roaming";
        Paths.Local = "/tmp/huiyi-host-local";
        AIKey.Backend = mine;
        MacPlatform.Apply();
        Assert.Equal("/tmp/huiyi-host-roaming", Paths.Roaming);
        Assert.Equal("/tmp/huiyi-host-local", Paths.Local);
        Assert.Same(mine, AIKey.Backend);
    }

    [Fact]
    public void KeychainKeepsOneKeyPerServiceAndForgetsIt()
    {
        Assert.Null(keychain.Read("a"));
        Assert.True(keychain.Save("a", "sk-aaa"));
        Assert.True(keychain.Save("b", "sk-bbb"));
        Assert.Equal("sk-aaa", keychain.Read("a"));
        Assert.Equal("sk-bbb", keychain.Read("b"));
        Assert.True(keychain.Save("a", " sk-new "));
        Assert.Equal("sk-new", keychain.Read("a"));
        keychain.Remove("a");
        keychain.Remove("a");
        Assert.Null(keychain.Read("a"));
        Assert.Equal("sk-bbb", keychain.Read("b"));
    }

    [Fact]
    public void ListsMicrophonesWithAtMostOneDefault()
    {
        // A CI machine may have none; whatever is listed must be usable as ListenMicId.
        var inputs = MacAudioDevices.Inputs();
        Assert.All(inputs, d => Assert.False(string.IsNullOrWhiteSpace(d.Id)));
        Assert.True(inputs.Count(d => d.IsDefault) <= 1);
    }

    [Fact]
    public void CaptureIsResampledTo16kAndFollowsARateChange()
    {
        using var source = new MacLoopbackSource();
        var got = new List<float[]>();
        source.Samples += got.Add;
        source.Deliver(new float[4800], 48000);   // 100 ms at 48 kHz
        source.Deliver(new float[4410], 44100);   // headphones at 44.1 kHz: 100 ms again
        Assert.Equal(44100, source.DeviceRate);
        Assert.Equal(4800 + 4410, source.FramesIn);
        Assert.InRange(got.Sum(c => c.Length), 3100, 3300);
    }

    [Fact]
    public void StartFailuresSayWhatTheUserCanDo()
    {
        Assert.Equal(MacCaptureFailure.None, MacNativeSource.FailureOf(0));
        Assert.Equal(MacCaptureFailure.PermissionDenied, MacNativeSource.FailureOf(0x7065726d));   // 'perm'
        Assert.Equal(MacCaptureFailure.DeviceStuck, MacNativeSource.FailureOf(0x67687374));        // 'ghst'
        Assert.Equal(MacCaptureFailure.Other, MacNativeSource.FailureOf(0x73746f70));              // 'stop'
    }

    [Fact]
    public void AStuckCheckOnAMissingMicrophoneSaysSo()
    {
        Assert.Null(MacAudioDevices.IsStuck("no-such-device-" + Guid.NewGuid().ToString("N")));
        // The default microphone (if any) is answered without starting it, so without permission.
        foreach (var d in MacAudioDevices.Inputs()) Assert.NotNull(MacAudioDevices.IsStuck(d.Id));
    }

    [Fact]
    public void StatusCodesReadLikeMacOSPrintsThem()
    {
        Assert.Equal("'!dev' (560227702)", MacNative.Status(0x21646576));
        Assert.Equal("-50", MacNative.Status(-50));
    }

    [Fact]
    public void ThePlayerLoadsARecordingSeeksAndRefusesAMissingFile()
    {
        var wav = Path.Combine(Path.GetTempPath(), $"huiyi-player-{Guid.NewGuid():N}.wav");
        try
        {
            // One second of silence, 16 kHz mono 16-bit, as the archive writes when it can't compress.
            using (var w = new BinaryWriter(File.Create(wav)))
            {
                const int rate = 16000, bytes = rate * 2;
                w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVE"u8);
                w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
                w.Write("data"u8); w.Write(bytes); w.Write(new byte[bytes]);
            }
            using var player = new MacAudioPlayer();
            var changes = 0;
            player.StateChanged += () => changes++;
            Assert.False(player.Load(wav + ".missing"));
            Assert.True(player.Load(wav));
            Assert.Equal(wav, player.LoadedPath);
            Assert.InRange(player.DurationSeconds, 0.95, 1.05);
            player.Seek(0.5);
            Assert.InRange(player.PositionSeconds, 0.45, 0.55);
            player.Seek(9);
            Assert.True(player.PositionSeconds < 1);
            Assert.False(player.IsPlaying);
            player.Unload();
            Assert.False(player.IsLoaded);
            Assert.True(changes >= 1);
        }
        finally { File.Delete(wav); }
    }
}
