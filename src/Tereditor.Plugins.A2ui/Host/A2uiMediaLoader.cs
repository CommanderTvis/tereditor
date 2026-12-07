using System.Net.Http.Headers;

using Tereditor.A2ui;

namespace Tereditor.Plugins.A2ui.Host;

/// <summary>
/// Reads the images a surface shows. A local path loads only inside the workspace or the agent's folder (symbolic links
/// resolved first); a web address is fetched only because a client asked after the user's click or setting, and only
/// as an image. Everything is capped at <see cref="MaxBytes"/>.
/// </summary>
internal static class A2uiMediaLoader
{
    internal const int MaxBytes = 10 * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5, ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = MaxBytes
    };

    internal static async ValueTask<A2uiMediaResult> LoadAsync(string url, IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        var media = A2uiUrls.Media(url);
        if (media is null || media.Kind == A2uiMediaKind.Data) return Refused("This address is not allowed.");
        if (media.Kind == A2uiMediaKind.Web) return await WebAsync(media.Url, cancellationToken);
        return await Task.Run(() => Local(media, roots), cancellationToken);
    }

    private static A2uiMediaResult Refused(string why) => new(null, null) { Error = why };

    private static A2uiMediaResult Local(A2uiMedia media, IReadOnlyList<string> roots)
    {
        var full = roots.Select(root => Resolve(media, root)).FirstOrDefault(path => path is not null && File.Exists(path));
        if (full is null) return Refused("The file was not found in the workspace or the agent's folder.");
        var target = File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName ?? full;
        if (!roots.Any(root => Inside(target, root))) return Refused("Only files inside the workspace or the agent's folder show.");
        var info = new FileInfo(target);
        if (info.Length > MaxBytes) return Refused("The file is larger than 10 MB.");
        return new A2uiMediaResult(Convert.ToBase64String(File.ReadAllBytes(target)), null);
    }

    private static string? Resolve(A2uiMedia media, string root)
    {
        try
        {
            var path = media.Kind == A2uiMediaKind.Relative ? Path.GetFullPath(Path.Combine(root, media.Url)) : Path.GetFullPath(media.Url);
            return Inside(path, root) ? path : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool Inside(string path, string root)
    {
        var full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(full, comparison);
    }

    private static async ValueTask<A2uiMediaResult> WebAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.RequestMessage?.RequestUri is { Scheme: not ("http" or "https") }) return Refused("The address redirected somewhere not allowed.");
            if (!response.IsSuccessStatusCode) return Refused($"The server answered {(int)response.StatusCode}.");
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is null || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return Refused("The address is not an image.");
            if (response.Content.Headers.ContentLength > MaxBytes) return Refused("The image is larger than 10 MB.");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > MaxBytes) return Refused("The image is larger than 10 MB.");
                buffer.Write(chunk, 0, read);
            }
            return new A2uiMediaResult(Convert.ToBase64String(buffer.ToArray()), type);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return Refused("The image could not be loaded.");
        }
    }
}