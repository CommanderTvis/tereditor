#!/usr/bin/env dotnet
// `scripts/mise run site:build`: assembles the public website (GitHub Pages) into artifacts/site from the authored page in
// src/Tereditor.Browser/pages/site. Images the page takes from the repository are copied next to it, links to other
// repository files go to GitHub, and a missing image or broken link fails the task. The documentation (website/docs) is
// checked, built and put under docs/. The browser client is not part of it: the Pages workflow publishes it under app/,
// which the Launch button opens.
#:include ../lib/Tasks.cs
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using static Tasks;

return Guard(() =>
{
    const string Repository = "https://github.com/CommanderTvis/tereditor";
    var pages = At("src", "Tereditor.Browser", "pages");
    var source = Path.Combine(pages, "site");
    var site = At("artifacts", "site");
    DeleteAll(site);
    Copy(source, site);
    File.Copy(Path.Combine(pages, "social.png"), Path.Combine(site, "social.png"));
    File.Copy(At("src", "Tereditor.Browser", "wwwroot", "favicon.png"), Path.Combine(site, "favicon.png"));
    // The OFL travels with the fonts.
    File.Copy(At("licenses", "IBMPlexSans-OFL.txt"), Path.Combine(site, "fonts", "ibm-plex-sans", "OFL.txt"));

    // The documentation. bun is the browser mise environment's pin.
    void Bun(params string[] arguments)
    {
        var env = new Dictionary<string, string> { ["MISE_ENV"] = "browser" };
        var folder = At("website", "docs");
        if (OperatingSystem.IsWindows()) Check(At("scripts", "mise.cmd"), ["x", "--", "bun", .. arguments], folder, env);
        else Check("sh", [At("scripts", "mise"), "x", "--", "bun", .. arguments], folder, env);
    }
    Bun("install", "--frozen-lockfile");
    Bun("run", "check");
    Bun("run", "build");
    Copy(At("artifacts", "docs-site"), Path.Combine(site, "docs"));
    var docs = File.ReadAllText(Path.Combine(site, "docs", "index.html"));

    var errors = new List<string>();
    var external = new Regex("^(?:[a-zA-Z][a-zA-Z0-9+.-]*:|//|#)");
    const string page = "index.html";
    var html = File.ReadAllText(Path.Combine(site, page));
    if (Regex.IsMatch(html, "\\b(?:href|src|srcset)\\s*=\\s*[^\"\\s]"))
        errors.Add($"{page}: write every href, src and srcset in double quotes, so links can be checked.");

    // A path the site itself has (its own files, or app/, which the Pages workflow adds) stays. Any other relative path
    // names a repository file: an image is copied to the same path in the site, a link goes to GitHub.
    string One(string attribute, string value)
    {
        if (value.Length == 0 || external.IsMatch(value) || value == "app/") return value;
        var cut = value.IndexOfAny(['#', '?']);
        var (path, suffix) = cut < 0 ? (value, "") : (value[..cut], value[cut..]);
        path = WebUtility.HtmlDecode(path);
        if (path == "docs/")
        {
            if (suffix.Length > 0 && !docs.Contains($"\"id\":\"{suffix[1..]}\"", StringComparison.Ordinal)) errors.Add($"{page}: {value} names no topic of the documentation.");
            return value;
        }
        if (File.Exists(Path.Combine(site, path))) return value;
        var full = Path.GetFullPath(Path.Combine(Root, path));
        var relative = Path.GetRelativePath(Root, full).Replace('\\', '/');
        if (relative.StartsWith("..") || (!File.Exists(full) && !Directory.Exists(full)))
        {
            errors.Add($"{page}: {value} is neither a site file nor a repository file.");
            return value;
        }
        if (attribute != "href")
        {
            var target = Path.Combine(site, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(full, target, overwrite: true);
            return relative + suffix;
        }
        return $"{Repository}/{(Directory.Exists(full) ? "tree" : "blob")}/main/{relative}{suffix}";
    }
    // The outline is built from the headings, so it cannot drift from them.
    var headings = Regex.Matches(Regex.Match(html, "<main\\b.*</main>", RegexOptions.Singleline).Value, "<h([23])\\b([^>]*)>(.*?)</h\\1>", RegexOptions.Singleline);
    var outline = new StringBuilder("<nav class=\"outline\" aria-labelledby=\"outline-title\">\n<p id=\"outline-title\">On this page</p>\n<ul>");
    var level = 0;
    foreach (Match heading in headings)
    {
        var attributes = heading.Groups[2].Value;
        var id = Regex.Match(attributes, "\\bid=\"([^\"]*)\"").Groups[1].Value;
        var label = Regex.Match(attributes, "\\bdata-outline=\"([^\"]*)\"").Groups[1].Value;
        if (label.Length == 0) label = Regex.Replace(heading.Groups[3].Value, "<[^>]*>", "").Trim();
        if (id.Length == 0) errors.Add($"{page}: the heading \"{label}\" needs an id for the outline.");
        var next = heading.Groups[1].Value == "2" ? 2 : 3;
        if (next == 3 && level == 0) errors.Add($"{page}: the heading \"{label}\" comes before any h2.");
        if (next == 3 && level == 2) outline.Append("\n<ul>");
        else if (next == 2 && level == 3) outline.Append("</li>\n</ul></li>");
        else if (level != 0) outline.Append("</li>");
        outline.Append($"\n<li><a href=\"#{id}\">{label}</a>");
        level = next;
    }
    outline.Append(level == 3 ? "</li>\n</ul></li>\n</ul>\n</nav>" : "</li>\n</ul>\n</nav>");
    const string marker = "<!-- outline -->";
    if (!html.Contains(marker, StringComparison.Ordinal)) errors.Add($"{page}: {marker} is missing.");
    html = html.Replace(marker, outline.ToString());

    html = Regex.Replace(html, "\\b(href|src|srcset)=\"([^\"]*)\"", match =>
    {
        var attribute = match.Groups[1].Value;
        var value = match.Groups[2].Value;
        var rewritten = attribute == "srcset"
            ? string.Join(", ", value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(candidate =>
            {
                var space = candidate.IndexOf(' ');
                return space < 0 ? One(attribute, candidate) : One(attribute, candidate[..space]) + candidate[space..];
            }))
            : One(attribute, value);
        return $"{attribute}=\"{rewritten}\"";
    });
    WriteLf(Path.Combine(site, page), html);

    // Every local URL on the finished page must resolve in the site, and so must the stylesheet's fonts.
    var css = File.ReadAllText(Path.Combine(site, "site.css"));
    var local = Regex.Matches(html, "\\b(?:href|src|srcset)=\"([^\"]*)\"")
        .SelectMany(match => match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        .Concat(Regex.Matches(css, "url\\(\"([^\"]*)\"\\)").Select(match => match.Groups[1].Value));
    foreach (var candidate in local)
    {
        var url = candidate.Split(' ')[0];
        if (url.Length == 0 || external.IsMatch(url) || url == "app/") continue;
        if (url.Split('#')[0] == "docs/") continue;
        if (!File.Exists(Path.Combine(site, WebUtility.HtmlDecode(url.Split('#', '?')[0])))) errors.Add($"{url} does not resolve in the site.");
    }
    foreach (var id in Regex.Matches(html, "aria-labelledby=\"([^\"]*)\"").Select(match => match.Groups[1].Value))
        if (!html.Contains($"id=\"{id}\"", StringComparison.Ordinal)) errors.Add($"{page}: aria-labelledby=\"{id}\" names no element.");
    foreach (var id in Regex.Matches(html, "href=\"#([^\"]*)\"").Select(match => match.Groups[1].Value))
        if (!html.Contains($"id=\"{id}\"", StringComparison.Ordinal)) errors.Add($"{page}: #{id} names no element.");
    if (errors.Count > 0) throw new InvalidOperationException("The site has broken links:\n" + string.Join('\n', errors.Distinct()));
    Console.WriteLine($"Wrote {Path.GetRelativePath(Root, site)}: serve it with any static server, for example `python3 -m http.server -d artifacts/site`.");
    return 0;
});
