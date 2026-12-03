using HuiYi.Sync;
using Xunit;

namespace HuiYi.Tests;

public sealed class ConfigPairingTests
{
    private sealed class MemoryKeyStore : IKeyStore
    {
        public readonly Dictionary<string, string> Map = new();
        public string? Read(string id) => Map.GetValueOrDefault(id);
        public bool Save(string id, string key) { Map[id] = key; return true; }
        public void Remove(string id) => Map.Remove(id);
    }

    [Fact]
    public void Encode_Decode_RoundTripsPayload_AndRejectsWrongPinOrTampering()
    {
        var payload = new PairingPayload
        {
            Sync = new PairingSyncData
            {
                Preset = SyncPresets.AliyunOssId,
                ServerUrl = "https://oss-cn-hangzhou.aliyuncs.com",
                Bucket = "my-bucket",
                Region = "cn-hangzhou",
                RemoteFolder = "HuiYiSync",
                Username = "AKID123",
                Password = "SECRET-KEY-VALUE",
                EncryptEnabled = true,
                Passphrase = "my-e2ee-passphrase",
            },
            Ai = new PairingAiData
            {
                Preset = "deepseek",
                Name = "DeepSeek",
                BaseUrl = "https://api.deepseek.com/v1",
                Model = "deepseek-chat",
                ApiKey = "sk-test-1234567890",
            },
        };

        var pin = ConfigPairing.GeneratePin();
        Assert.Equal(6, pin.Length);

        var code = ConfigPairing.Encode(payload, pin);
        Assert.True(ConfigPairing.LooksLikePairingCode(code));
        Assert.DoesNotContain("SECRET-KEY-VALUE", code);
        Assert.DoesNotContain("sk-test-1234567890", code);

        // Correct PIN decrypts everything intact.
        var decoded = ConfigPairing.Decode(code, pin);
        Assert.NotNull(decoded);
        Assert.Equal("my-bucket", decoded!.Sync!.Bucket);
        Assert.Equal("SECRET-KEY-VALUE", decoded.Sync.Password);
        Assert.Equal("my-e2ee-passphrase", decoded.Sync.Passphrase);
        Assert.Equal("deepseek-chat", decoded.Ai!.Model);
        Assert.Equal("sk-test-1234567890", decoded.Ai.ApiKey);

        // Wrong PIN fails cleanly with null.
        var wrongPin = pin == "000000" ? "111111" : "000000";
        Assert.Null(ConfigPairing.Decode(code, wrongPin));

        // Tampered ciphertext fails cleanly with null.
        var tampered = code[..^2] + (code[^1] == 'A' ? "BB" : "AA");
        Assert.Null(ConfigPairing.Decode(tampered, pin));
    }

    [Fact]
    public void QrEncode_And_DecodeArgb_RoundTripsEncryptedPairingCode()
    {
        var payload = new PairingPayload
        {
            Sync = new PairingSyncData
            {
                Preset = SyncPresets.NutstoreId,
                ServerUrl = SyncPresets.NutstoreUrl,
                Username = "alice@example.com",
                Password = "app-password-xyz",
            },
        };
        var code = ConfigPairing.Encode(payload, "482910");
        var matrix = ConfigPairing.EncodeQrMatrix(code, quietZone: 4);

        const int scale = 4;
        var rows = matrix.GetLength(0);
        var cols = matrix.GetLength(1);
        var w = cols * scale;
        var h = rows * scale;
        var argb = new int[w * h];
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < cols; x++)
            {
                var px = matrix[y, x] ? unchecked((int)0xFF000000) : unchecked((int)0xFFFFFFFF);
                for (var dy = 0; dy < scale; dy++)
                    for (var dx = 0; dx < scale; dx++)
                        argb[(y * scale + dy) * w + (x * scale + dx)] = px;
            }

        var scanned = ConfigPairing.DecodeQrArgb(argb, w, h);
        Assert.Equal(code, scanned);

        var decoded = ConfigPairing.Decode(scanned, "482910");
        Assert.NotNull(decoded?.Sync);
        Assert.Equal("alice@example.com", decoded!.Sync!.Username);
        Assert.Equal("app-password-xyz", decoded.Sync.Password);
    }

    [Fact]
    public void Apply_WritesSecretsOnlyToKeyStore_AndActivatesSyncAndAi()
    {
        var oldBackend = AIKey.Backend;
        var mem = new MemoryKeyStore();
        AIKey.Backend = mem;
        try
        {
            var settings = new AppSettings();
            var ai = new AiClient { Provider = () => settings.ActiveProvider() };
            var payload = new PairingPayload
            {
                Sync = new PairingSyncData
                {
                    Preset = SyncPresets.NutstoreId,
                    ServerUrl = SyncPresets.NutstoreUrl,
                    Username = "user@example.com",
                    Password = "dav-password",
                    EncryptEnabled = true,
                    Passphrase = "e2ee-secret",
                },
                Ai = new PairingAiData
                {
                    Preset = "deepseek",
                    Name = "DeepSeek",
                    BaseUrl = "https://api.deepseek.com/v1",
                    Model = "deepseek-chat",
                    ApiKey = "sk-demo-key",
                },
            };

            var (syncApplied, aiApplied) = ConfigPairing.Apply(payload, settings, ai, persist: false);
            Assert.True(syncApplied);
            Assert.True(aiApplied);
            Assert.True(settings.Sync.Enabled);
            Assert.Equal("user@example.com", settings.Sync.Username);
            Assert.Equal("dav-password", SyncSecrets.ReadPassword());
            Assert.Equal("e2ee-secret", SyncSecrets.ReadPassphrase());
            Assert.NotNull(settings.ActiveProvider());
            Assert.Equal("sk-demo-key", AIKey.Read(settings.ActiveProvider()!.Id));
        }
        finally
        {
            AIKey.Backend = oldBackend;
        }
    }
}
