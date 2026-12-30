using System.Text.Json;
using System.Text.RegularExpressions;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Pure, testable parser for FFXIV ConsoleGamesWiki MediaWiki API responses.
/// Extracts unlock quest names, unlock NPC hints, and human-readable unlock requirements
/// from <c>{{Duty infobox}}</c> wikitext.
/// </summary>
public static partial class WikiUnlockParser
{
    private const string WikiBaseUrl = "https://ffxiv.consolegameswiki.com/wiki/";

    public static string BuildWikiUrl(string dutyName)
    {
        var normalized = NormalizeTitleForWiki(dutyName).Replace(' ', '_');
        return WikiBaseUrl + Uri.EscapeDataString(normalized);
    }

    public static string NormalizeTitleForWiki(string dutyName)
    {
        var trimmed = dutyName.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return trimmed;

        // MediaWiki always capitalizes the first letter of page titles.
        return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
    }

    /// <summary>
    /// Parses a MediaWiki <c>action=query&amp;prop=revisions&amp;rvprop=content&amp;rvslots=main&amp;redirects=1</c>
    /// JSON payload and returns a map of requested title (case-insensitive) -> <see cref="WikiUnlockInfo"/>.
    /// </summary>
    public static Dictionary<string, WikiUnlockInfo> ParseMediaWikiBatchResponse(
        string json,
        IEnumerable<string> requestedTitles,
        DateTimeOffset fetchedAtUtc)
    {
        var results = new Dictionary<string, WikiUnlockInfo>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
            return results;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("query", out var query))
            return results;

        // Track MediaWiki title normalizations & redirects: from -> to
        var titleForwardMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ReadMappingArray(query, "normalized", titleForwardMap);
        ReadMappingArray(query, "redirects", titleForwardMap);

        // Parse every returned page by its canonical page title
        var parsedByPageTitle = new Dictionary<string, WikiUnlockInfo>(StringComparer.OrdinalIgnoreCase);
        if (query.TryGetProperty("pages", out var pagesEl) && pagesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in pagesEl.EnumerateObject())
            {
                var page = prop.Value;
                if (page.TryGetProperty("missing", out _))
                    continue;

                var pageTitle = page.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(pageTitle))
                    continue;

                var wikitext = ExtractRevisionContent(page);
                if (string.IsNullOrWhiteSpace(wikitext))
                    continue;

                var info = ParseDutyWikitext(pageTitle, wikitext, fetchedAtUtc);
                parsedByPageTitle[pageTitle] = info;
            }
        }

        // Map each originally requested duty title through normalized/redirects chain to its parsed page
        foreach (var req in requestedTitles)
        {
            if (string.IsNullOrWhiteSpace(req))
                continue;

            var resolved = ResolveForwardTitle(req, titleForwardMap);
            if (parsedByPageTitle.TryGetValue(resolved, out var info) ||
                parsedByPageTitle.TryGetValue(NormalizeTitleForWiki(req), out info))
            {
                results[req] = info with { DutyName = req };
            }
        }

        return results;
    }

    public static WikiUnlockInfo ParseDutyWikitext(string pageTitle, string wikitext, DateTimeOffset fetchedAtUtc)
    {
        var rawReqQuest = ExtractInfoboxParam(wikitext, "req-quest");
        var rawReqOther = ExtractInfoboxParam(wikitext, "req-other");

        var questName = CleanQuestName(rawReqQuest);
        var requirementText = CleanWikiMarkup(rawReqOther);
        string? npcHint = null;

        if (!string.IsNullOrWhiteSpace(rawReqOther))
        {
            npcHint = ExtractNpcHint(rawReqOther);

            // If req-quest was empty (common for Savage/Extreme/Ultimate), extract the quest mentioned in req-other,
            // e.g. "Talk to [[Gabbro]] after completing {{i|The Lone Wolf}}"
            if (string.IsNullOrWhiteSpace(questName))
                questName = ExtractQuestFromReqOther(rawReqOther);
        }

        if (string.IsNullOrWhiteSpace(requirementText) && !string.IsNullOrWhiteSpace(questName))
            requirementText = $"Complete quest: {questName}";

        return new WikiUnlockInfo(
            DutyName: pageTitle,
            PageUrl: BuildWikiUrl(pageTitle),
            QuestName: string.IsNullOrWhiteSpace(questName) ? null : questName,
            UnlockRequirementText: string.IsNullOrWhiteSpace(requirementText) ? null : requirementText,
            NpcHint: string.IsNullOrWhiteSpace(npcHint) ? null : npcHint,
            FetchedAtUtc: fetchedAtUtc);
    }

    private static string? ExtractInfoboxParam(string wikitext, string paramName)
    {
        // Match "| req-quest = value" on a single line; an empty value must not run on into the next parameter
        var pattern = $@"^[^\S\r\n]*\|[^\S\r\n]*{Regex.Escape(paramName)}[^\S\r\n]*=([^\r\n]*)";
        var match = Regex.Match(wikitext, pattern, RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;

        var val = match.Groups[1].Value.Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static string? CleanQuestName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var cleaned = CleanWikiMarkup(raw);
        if (string.IsNullOrWhiteSpace(cleaned))
            return null;

        // Handle "Quest Name (quest)" or comma-separated lists by taking the primary quest name
        cleaned = QuestDisambigRegex().Replace(cleaned, string.Empty).Trim();
        if (cleaned.Equals("None", StringComparison.OrdinalIgnoreCase) || cleaned == "—")
            return null;

        return cleaned;
    }

    private static string? ExtractQuestFromReqOther(string rawReqOther)
    {
        // 1. Check {{questlink|...|Quest Name}} first
        var questLinkMatch = QuestLinkTemplateRegex().Match(rawReqOther);
        if (questLinkMatch.Success)
            return CleanQuestName(ExtractTemplateDisplayText("questlink", questLinkMatch.Groups["body"].Value));

        // 2. Check {{i|...}} / {{q|...}} after "completing" / "quest"
        var afterCompletingTemplate = AfterCompletingTemplateRegex().Match(rawReqOther);
        if (afterCompletingTemplate.Success)
        {
            var extracted = ExtractTemplateDisplayText(
                afterCompletingTemplate.Groups["tpl"].Value,
                afterCompletingTemplate.Groups["body"].Value);
            return CleanQuestName(extracted);
        }

        // 3. Check [[Quest Name]] / [[Quest Name (quest)|Quest Name]] after "completing" / "quest"
        var afterCompletingLink = AfterCompletingWikiLinkRegex().Match(rawReqOther);
        if (afterCompletingLink.Success)
        {
            var display = afterCompletingLink.Groups["display"].Success
                ? afterCompletingLink.Groups["display"].Value
                : afterCompletingLink.Groups["target"].Value;
            return CleanQuestName(display);
        }

        return null;
    }

    private static string? ExtractNpcHint(string rawReqOther)
    {
        var match = TalkToNpcRegex().Match(rawReqOther);
        if (!match.Success)
            return null;

        var npc = CleanWikiMarkup(match.Groups["npc"].Value);
        return string.IsNullOrWhiteSpace(npc) ? null : npc;
    }

    public static string CleanWikiMarkup(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = raw;
        // Strip <ref>...</ref> and HTML comments
        s = RefTagRegex().Replace(s, string.Empty);
        s = HtmlCommentRegex().Replace(s, string.Empty);
        s = HtmlTagRegex().Replace(s, " ");

        // Replace {{questlink|type|Name|...}} and {{i|Name|wrap=true}} etc., ignoring named MediaWiki args (key=value)
        s = KnownInlineTemplateRegex().Replace(s, m =>
            ExtractTemplateDisplayText(m.Groups["tpl"].Value, m.Groups["body"].Value));

        // Replace [[Target|Display]] -> Display, [[Target]] -> Target
        s = WikiLinkRegex().Replace(s, m =>
            m.Groups["display"].Success && !string.IsNullOrWhiteSpace(m.Groups["display"].Value)
                ? m.Groups["display"].Value
                : m.Groups["target"].Value);

        // Strip remaining {{...}} templates softly
        s = GenericTemplateRegex().Replace(s, string.Empty);

        // Strip bold/italic wiki quotes and "(Quest)" disambiguation suffixes in inline notes
        s = s.Replace("'''", string.Empty).Replace("''", string.Empty);
        s = InlineQuestDisambigRegex().Replace(s, string.Empty);

        // Normalize whitespace
        s = MultiWhitespaceRegex().Replace(s, " ").Trim();
        return s;
    }

    private static string ExtractTemplateDisplayText(string templateName, string rawBody)
    {
        var positional = new List<string>();
        foreach (var part in rawBody.Split('|'))
        {
            var trimmed = part.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            // Ignore named MediaWiki template parameters such as wrap=true, size=small, link=...
            if (trimmed.Contains('='))
                continue;

            positional.Add(trimmed);
        }

        if (positional.Count == 0)
            return string.Empty;

        var tpl = templateName.Trim().ToLowerInvariant();
        if (tpl is "questlink" or "status effect")
        {
            // {{questlink|feature|Quest Name}} or {{questlink|feature|Quest Name (quest)|Quest Name}}
            if (positional.Count >= 3)
                return positional[2];
            if (positional.Count >= 2)
                return positional[1];
            return positional[0];
        }

        // {{i|AAC Heavyweight M4 (Savage)|wrap=true}} or {{i|Target|Display}}
        return positional.Count >= 2 ? positional[1] : positional[0];
    }

    private static void ReadMappingArray(JsonElement query, string propertyName, Dictionary<string, string> map)
    {
        if (!query.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in arr.EnumerateArray())
        {
            var from = item.TryGetProperty("from", out var f) ? f.GetString() : null;
            var to = item.TryGetProperty("to", out var t) ? t.GetString() : null;
            if (!string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to))
                map[from] = to;
        }
    }

    private static string ResolveForwardTitle(string title, Dictionary<string, string> map)
    {
        var current = title;
        for (var i = 0; i < 6; i++)
        {
            if (map.TryGetValue(current, out var next) && !next.Equals(current, StringComparison.OrdinalIgnoreCase))
                current = next;
            else
                break;
        }

        return current;
    }

    private static string? ExtractRevisionContent(JsonElement page)
    {
        if (!page.TryGetProperty("revisions", out var revs) || revs.ValueKind != JsonValueKind.Array || revs.GetArrayLength() == 0)
            return null;

        var rev = revs[0];
        if (rev.TryGetProperty("slots", out var slots) &&
            slots.TryGetProperty("main", out var main) &&
            main.TryGetProperty("*", out var star))
            return star.GetString();

        if (rev.TryGetProperty("*", out var legacyStar))
            return legacyStar.GetString();

        return null;
    }

    [GeneratedRegex(@"\s*\(quest\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex QuestDisambigRegex();

    [GeneratedRegex(@"\s*\(quest\)", RegexOptions.IgnoreCase)]
    private static partial Regex InlineQuestDisambigRegex();

    [GeneratedRegex(@"\{\{\s*questlink\s*\|(?<body>[^}]+)\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex QuestLinkTemplateRegex();

    [GeneratedRegex(@"(?:completing|complete|quest)\s+(?:the\s+quest\s+)?\{\{\s*(?<tpl>i|italic|questlink|q|item icon|action icon)\s*\|(?<body>[^}]+)\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex AfterCompletingTemplateRegex();

    [GeneratedRegex(@"(?:completing|complete|quest)\s+(?:the\s+quest\s+)?\[\[(?<target>[^|\]]+)(?:\|(?<display>[^\]]+))?\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex AfterCompletingWikiLinkRegex();

    [GeneratedRegex(@"(?:talk|speak)\s+(?:to|with)\s+(?:the\s+)?(?<npc>\[\[[^\]]+\]\]|[A-Z][A-Za-z'\- ]{2,32})", RegexOptions.IgnoreCase)]
    private static partial Regex TalkToNpcRegex();

    [GeneratedRegex(@"<ref[^>]*>.*?</ref>|<ref[^>]*/\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RefTagRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\{\{\s*(?<tpl>questlink|i|italic|q|item icon|action icon|status effect)\s*\|(?<body>[^}]+)\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex KnownInlineTemplateRegex();

    [GeneratedRegex(@"\[\[(?<target>[^|\]]+)(?:\|(?<display>[^\]]+))?\]\]")]
    private static partial Regex WikiLinkRegex();

    [GeneratedRegex(@"\{\{[^}]*\}\}")]
    private static partial Regex GenericTemplateRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();
}
