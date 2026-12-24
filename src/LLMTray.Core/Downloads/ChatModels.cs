using System.Net.Http.Headers;
using System.Text;

namespace LLMTray.Core.Downloads;

/// <summary>Which GGUF models this app can chat with: what they're for, and whether the llama.cpp it ships knows them.</summary>
public static class ChatModels
{
    /// <summary>Hugging Face tasks whose GGUF files aren't for a chat server.</summary>
    static readonly HashSet<string> OtherTasks = new(StringComparer.Ordinal)
    {
        "text-to-image", "image-to-image", "text-to-video", "image-to-video", "video-to-video", "text-to-3d", "image-to-3d",
        "text-to-speech", "text-to-audio", "audio-to-audio", "automatic-speech-recognition", "voice-activity-detection",
        "feature-extraction", "sentence-similarity", "text-ranking", "text-classification", "token-classification", "fill-mask",
    };

    /// <summary>What isn't a chat model among ours on Kaggle, which doesn't say what a model is for.</summary>
    static readonly string[] OurOthers = ["z-image", "ming-image", "flux-", "ltx-", "bge-", "llmtray-components"];

    static readonly Lazy<(string Build, HashSet<string> Names)> known = new(Load);

    /// <summary>The llama.cpp build the list of architectures is from (runtime-pins.json's, checked by a test).</summary>
    public static string Build => known.Value.Build;

    /// <summary>Not known to be for something else: a repository that doesn't say what it is stays in.</summary>
    public static bool CanChat(string? task, string? architecture) =>
        (task is null || !OtherTasks.Contains(task)) && architecture is not "clip" && architecture?.Contains("bert", StringComparison.Ordinal) != true;

    /// <summary>Whether our llama.cpp loads this architecture; one that isn't known is left to try.</summary>
    public static bool Runs(string? architecture) => architecture is null || known.Value.Names.Contains(architecture);

    /// <summary>Whether a Kaggle handle of ours (<c>owner/model/gguf/variation</c>) is a chat model.</summary>
    internal static bool IsOurChat(string handle)
    {
        var parts = handle.Split('/');
        return parts.Length >= 4 && !OurOthers.Any(o => parts[1].StartsWith(o, StringComparison.OrdinalIgnoreCase))
            && !parts[3].StartsWith("mmproj", StringComparison.OrdinalIgnoreCase);
    }

    static (string, HashSet<string>) Load()
    {
        using var stream = typeof(ChatModels).Assembly.GetManifestResourceStream("LLMTray.Core.llama-architectures.txt")
            ?? throw new InvalidOperationException("llama-architectures.txt is not embedded");
        using var reader = new StreamReader(stream);
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return (lines[0], new HashSet<string>(lines.Skip(1), StringComparer.Ordinal));
    }
}

/// <summary>The start of a GGUF file on a server: enough to tell what model it is before gigabytes of it are downloaded.</summary>
public static class GgufHeader
{
    const int Enough = 64 * 1024;

    /// <summary>Null when the server doesn't answer, or the start isn't a GGUF header that names it.</summary>
    public static async Task<string?> ArchitectureAsync(HttpClient http, Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, Enough - 1);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            // A server that ignores the range sends the whole file: no more than the start of it is read.
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var start = new byte[Enough];
            var read = await stream.ReadAtLeastAsync(start, Enough, throwOnEndOfStream: false, timeout.Token).ConfigureAwait(false);
            return Architecture(start.AsSpan(0, read));
        }
        catch (Exception e) when ((e is OperationCanceledException && !cancellationToken.IsCancellationRequested) || e is HttpRequestException or IOException)
        {
            return null;
        }
    }

    /// <summary><c>general.architecture</c> among the first metadata values; null if it isn't in these bytes.</summary>
    internal static string? Architecture(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 24 || !bytes[..4].SequenceEqual("GGUF"u8)) return null;
        var count = BitConverter.ToUInt64(bytes[16..24]);
        var rest = bytes[24..];
        for (ulong i = 0; i < count; i++)
        {
            if (!TakeString(ref rest, out var key) || rest.Length < 4) return null;
            var type = BitConverter.ToUInt32(rest[..4]);
            rest = rest[4..];
            if (type == 8)
            {
                if (!TakeString(ref rest, out var value)) return null;
                if (key == "general.architecture") return value;
                continue;
            }
            // An array before it: writers put the architecture first, so it isn't looked for past one.
            var size = type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => 0 };
            if (size == 0 || rest.Length < size) return null;
            rest = rest[size..];
        }
        return null;
    }

    static bool TakeString(ref ReadOnlySpan<byte> bytes, out string value)
    {
        value = "";
        if (bytes.Length < 8) return false;
        var length = BitConverter.ToUInt64(bytes[..8]);
        if (length > (ulong)(bytes.Length - 8)) return false;
        value = Encoding.UTF8.GetString(bytes.Slice(8, (int)length));
        bytes = bytes[(8 + (int)length)..];
        return true;
    }
}
