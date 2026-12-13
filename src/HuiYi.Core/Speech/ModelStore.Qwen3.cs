using System.Net;
using System.Net.Http.Headers;

namespace HuiYi.Speech;

public sealed partial class ModelStore
{
    private const int QwenDownloadChunk = 32 * 1024 * 1024;

    private static async Task<HttpResponseMessage> GetModelResponse(HttpClient http, string url, RangeHeaderValue? range, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = range;
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        headerCts.CancelAfter(TimeSpan.FromSeconds(15));
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
    }

    private static async Task DownloadRanges(HttpClient http, string url, string part, long size,
        Action<long> progress, CancellationToken token, bool bustRangeCache)
    {
        await using var dst = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        if (dst.Length > size) dst.SetLength(0);
        dst.Position = dst.Length;
        var buffer = new byte[65536];
        while (dst.Position < size)
        {
            var from = dst.Position;
            var end = Math.Min(from + QwenDownloadChunk, size) - 1;
            // Give each offset a distinct URL so an intermediary cannot replay a previous range.
            var requestUrl = bustRangeCache ? $"{url}?download=true&offset={from}" : url;
            using var rangeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            rangeCts.CancelAfter(TimeSpan.FromSeconds(45));
            using var response = await GetModelResponse(http, requestUrl, new RangeHeaderValue(from, end), rangeCts.Token);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode == HttpStatusCode.OK)
            {
                // A host that ignores Range must send the whole file from byte zero.
                dst.SetLength(0);
                dst.Position = 0;
                end = size - 1;
            }
            else if (response.StatusCode != HttpStatusCode.PartialContent ||
                response.Content.Headers.ContentRange is not { From: var a, To: var b, Length: var n } ||
                a != from || b != end || n != size)
            {
                throw new InvalidDataException("Unexpected model download byte range");
            }

            await using var src = await response.Content.ReadAsStreamAsync(rangeCts.Token);
            int read;
            while ((read = await src.ReadAsync(buffer, rangeCts.Token)) != 0)
            {
                if (dst.Position + read > end + 1) throw new InvalidDataException("Model download exceeded requested byte range");
                await dst.WriteAsync(buffer.AsMemory(0, read), rangeCts.Token);
                rangeCts.CancelAfter(TimeSpan.FromSeconds(45));
                progress(dst.Position);
            }
            if (dst.Position != end + 1) throw new EndOfStreamException("Incomplete model download byte range");
        }
    }

    // ONNX checksums are the Hugging Face LFS SHA-256 values at these commits. Tokenizer hashes
    // are from the resolved files themselves (the same bytes are published for both variants).
    private static readonly ModelFile[] Qwen06BFiles = QwenFiles(
        "qwen3-asr-0.6b", "csukuangfj2/sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25", "68818b2313fe77bd06f6a7c5068ff3ef59d02b8a",
        (44_148_281, "d22dc4423e0940e49884e903d2ea2f7e5567c14fc1aed97e4e26d6b8f208ef9e"),
        (182_491_662, "60748d3e6744a57c9c91e1b17424a6c2990567e8adceb0783940c03ed98fa9d9"),
        (755_914_231, "4f6885be5959ae26af3089d38ee7972c5fafbeeb1cf8d5e76eab6d8b61ca5771"));

    private static readonly ModelFile[] Qwen17BFiles = QwenFiles(
        "qwen3-asr-1.7b", "thieunv-asilla/sherpa-onnx-qwen3-asr-1.7B-int8", "69eb686fd94a4a865bb5340a3d6ac0d7f1fec0d5",
        (48_080_441, "3cb27a9fe94d95c938e476f2012b21aba2ec0bfceef33b0e58acd208946bafdd"),
        (314_222_162, "a5deedae034ece715de8ed204378d8c77f889af3a60c2566581135e84cced7cd"),
        (2_037_458_645, "c43c853fa6e97d08365cb8a5502b360b595cd43c00dc60e4d8ca7cc18cad460b"));

    private static ModelFile[] QwenFiles(string id, string repo, string revision,
        (long Size, string Hash) frontend, (long Size, string Hash) encoder, (long Size, string Hash) decoder)
    {
        ModelFile File(string path, (long Size, string Hash) info)
        {
            var resolve = $"{repo}/resolve/{revision}/{path}";
            return new($"{id}/{path}", [$"https://huggingface.co/{resolve}", $"https://hf-mirror.com/{resolve}"], info.Size, info.Hash);
        }

        return
        [
            File("conv_frontend.onnx", frontend),
            File("encoder.int8.onnx", encoder),
            File("decoder.int8.onnx", decoder),
            File("tokenizer/merges.txt", (1_671_853, "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5")),
            File("tokenizer/tokenizer_config.json", (12_487, "4942d005604266809309cabc9f4e9cb89ce855d59b14681fdc0e1cc62ea26c4c")),
            File("tokenizer/vocab.json", (2_776_833, "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910")),
        ];
    }
}
