using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Tereditor.Plugins.AirContext;

namespace Tereditor.Plugins.AirContext.Host;

/// <summary>
/// The user's consent to the CLI: a receipt for one artifact and the exact terms the review showed. A new pinned build or any change in the
/// terms needs a new review. Only the review window's button records consent or downloads; no agent operation does either. Changed or
/// unreadable terms, a missing receipt and a damaged executable all stop the CLI.
/// </summary>
internal sealed class ContextConsent(string storage, HttpClient http, ContextBundle bundle)
{
    private readonly SemaphoreSlim verificationGate = new(1);
    private (long Length, DateTime Modified, bool Valid)? verified;
    internal sealed record Receipt(string ArtifactId, string TermsSha256, string AcceptedAtUtc);
    internal static readonly string[] LegalUrls = [ContextDistribution.TermsUrl,
        "https://www.jetbrains.com/legal/docs/terms/jetbrains-ai-service/",
        "https://www.jetbrains.com/legal/docs/terms/jetbrains-ai-platform/"];
    internal static string Identity(ContextBundle artifact) => Hash(JsonSerializer.Serialize(artifact, ContextConsentJson.Default.ContextBundle));
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private string Record => Path.Combine(storage, "agreements", "context", Identity(bundle) + ".json");

    internal async Task<ContextConsentResult> ExecuteAsync(ContextConsentRequest request, CancellationToken token)
    {
        if (request.Operation == "status") return await StatusAsync(token);
        if (request.Operation is not ("review" or "acceptAndDownload" or "download")) throw new ArgumentException("Unknown Context consent operation.");
        var review = await ReviewAsync(token);
        if (request.Operation == "review") return review;
        if (request.ArtifactId != review.ArtifactId || request.TermsSha256 != review.TermsSha256)
            return review with { State = "changed", Detail = "The artifact or terms changed. Review them again before downloading.", AcceptedAtUtc = "" };
        if (request.Operation == "acceptAndDownload" && review.AcceptedAtUtc.Length == 0)
        {
            var receipt = new Receipt(review.ArtifactId, review.TermsSha256, DateTimeOffset.UtcNow.ToString("O"));
            Directory.CreateDirectory(Path.GetDirectoryName(Record)!);
            var temporary = Record + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(receipt, ContextConsentJson.Default.Receipt), token);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, Record, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        try
        {
            var installation = await ContextDistribution.InstallAsync(storage, bundle, http, token);
            var current = await ReviewAsync(token);
            return current.AcceptedAtUtc.Length == 0
                ? current with { State = "changed", Detail = "Terms changed after download. Review them before any further use.", Installation = installation }
                : current with { State = "downloaded", Detail = "Downloaded and verified. Downloading does not start the CLI or enable workspace indexing.", Installation = installation };
        }
        catch (ContextConsentRequiredException)
        {
            return await ReviewAsync(token);
        }
    }

    internal async Task<ContextConsentResult> ReviewAsync(CancellationToken token)
    {
        var documents = new List<string>();
        foreach (var url in LegalUrls)
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is not { Scheme: "https", Host: "www.jetbrains.com" })
                throw new IOException("Context agreements must be read from JetBrains over HTTPS.");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var bytes = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, token)) > 0)
            {
                if (bytes.Length + read > 2 * 1024 * 1024) throw new IOException("Context terms exceed the review size limit.");
                await bytes.WriteAsync(buffer.AsMemory(0, read), token);
            }
            var html = Encoding.UTF8.GetString(bytes.ToArray());
            var content = AgreementBody(html) ?? throw new IOException("Unable to read the current JetBrains agreement. Open the original terms and retry later.");
            var linked = Regex.Replace(content, "<a\\b[^>]*href=[\"']([^\"']*)[\"'][^>]*>(.*?)</a>",
                match => match.Groups[2].Value + " (" + WebUtility.HtmlDecode(match.Groups[1].Value) + ")",
                RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            var text = Regex.Replace(linked, "</(?:p|h[1-6]|li)>|<br\\s*/?>", "\n\n", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            text = WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", "", RegexOptions.None, TimeSpan.FromSeconds(1)));
            text = string.Join('\n', text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
            if (text.Length < 100) throw new IOException("JetBrains returned an incomplete agreement.");
            documents.Add(url + "\n\n" + text);
        }
        var combined = string.Join("\n\n────────\n\n", documents);
        var result = new ContextConsentResult("requiresAcceptance", bundle.Platform + " · " + bundle.Url + "\nSHA-256: " + bundle.Sha256,
            bundle.Version, Identity(bundle), Hash(combined), combined);
        if (File.Exists(Record))
        {
            Receipt? receipt;
            try { receipt = JsonSerializer.Deserialize(await File.ReadAllTextAsync(Record, token), ContextConsentJson.Default.Receipt); }
            catch (JsonException) { receipt = null; }
            if (receipt is not null && receipt.ArtifactId == result.ArtifactId && receipt.TermsSha256 == result.TermsSha256 && DateTimeOffset.TryParse(receipt.AcceptedAtUtc, out _))
                result = result with { State = "accepted", AcceptedAtUtc = receipt.AcceptedAtUtc };
        }
        if (result.AcceptedAtUtc.Length > 0 && await VerifiedInstallationAsync(token) is { } installation)
            result = result with { State = "downloaded", Installation = installation };
        return result;
    }

    /// <summary>The whole agreement block. It holds nested blocks, such as a notice about a coming version, so its first closing tag does not end it.</summary>
    private static string? AgreementBody(string html)
    {
        var open = Regex.Match(html, "<div[^>]*class=[\"']licenseContent[\"'][^>]*>", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (!open.Success) return null;
        var start = open.Index + open.Length;
        var depth = 1;
        for (var tag = new Regex("<(/?)div\\b[^>]*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Match(html, start); tag.Success; tag = tag.NextMatch())
        {
            depth += tag.Groups[1].Length == 0 ? 1 : -1;
            if (depth == 0) return html[start..tag.Index];
        }
        return null;
    }

    // For display only: the digest is remembered by size and time. AuthorizeExecutionAsync never uses this.
    private async Task<string?> VerifiedInstallationAsync(CancellationToken token)
    {
        var path = ContextDistribution.Installation(storage, bundle);
        await verificationGate.WaitAsync(token);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null) { verified = null; return null; }
            var identity = (file.Length, file.LastWriteTimeUtc);
            if (verified is not { } previous || previous.Length != identity.Length || previous.Modified != identity.LastWriteTimeUtc)
            {
                var valid = await ContextDistribution.MatchesAsync(path, bundle.Sha256, token);
                verified = (identity.Length, identity.LastWriteTimeUtc, valid);
            }
            return verified is { Valid: true } ? path : null;
        }
        finally { verificationGate.Release(); }
    }

    private async Task<ContextConsentResult> StatusAsync(CancellationToken token)
    {
        var installation = await VerifiedInstallationAsync(token);
        var exists = File.Exists(ContextDistribution.Installation(storage, bundle));
        return new(installation is not null ? "downloaded" : exists ? "repair" : "notInstalled",
            installation is not null ? "CLI downloaded and verified. Workspace indexing is controlled separately in the Air Context pane." : exists ? "The CLI failed integrity verification. Download again to repair it." : "CLI not downloaded.",
            bundle.Version, Identity(bundle), Installation: installation ?? "");
    }

    /// <summary>Checks the current terms and the whole executable's digest. Runs before every start of the CLI, never from a cache.</summary>
    internal async Task AuthorizeExecutionAsync(CancellationToken token)
    {
        await RequireAsync(token);
        var executable = ContextDistribution.Installation(storage, bundle);
        if (!await ContextDistribution.MatchesAsync(executable, bundle.Sha256, token))
            throw new IOException("Context CLI integrity verification failed. Download it again in Settings › Code Intelligence.");
    }

    internal async Task RequireAsync(CancellationToken token)
    {
        if (!File.Exists(Record)) throw new ContextConsentRequiredException();
        if ((await ReviewAsync(token)).AcceptedAtUtc.Length == 0) throw new ContextConsentRequiredException();
    }
}

internal sealed class ContextConsentRequiredException() : InvalidOperationException("Review and accept JetBrains Context terms in the user interface before provisioning.");

internal sealed class ContextDownloadRequiredException() : InvalidOperationException("Download the JetBrains Context CLI in the user interface before running it.");

/// <summary>
/// Source-generated JSON metadata, with the serializer's default options, for the consent receipt and the artifact
/// identity it names; the identity hashes these bytes, so they must not change, or every consent already recorded is lost.
/// </summary>
[JsonSerializable(typeof(ContextBundle))]
[JsonSerializable(typeof(ContextConsent.Receipt))]
internal sealed partial class ContextConsentJson : JsonSerializerContext;