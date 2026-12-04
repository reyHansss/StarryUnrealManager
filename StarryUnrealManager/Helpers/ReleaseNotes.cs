using System.Text.RegularExpressions;
using StarryUnrealManager.Models;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace StarryUnrealManager.Helpers;

/// <summary>
/// 应用里的更新说明：每个版本一行版本号和日期，下面是发布说明里「更新内容」那一节的条目。
/// 「Windows x64」的安装说明、SHA-256 和「完整变更」是写给手动下载的人看的，不在应用里显示；
/// 找不到「更新内容」时取正文的前几行。
/// </summary>
public static partial class ReleaseNotes
{
    // 找不到「更新内容」时显示的行数
    private const int OpeningLines = 5;

    /// <summary>按传入的顺序（从新到旧）列出各版本的更新内容。</summary>
    public static void Render(RichTextBlock target, IEnumerable<AppRelease> releases)
    {
        target.Blocks.Clear();
        foreach (var release in releases)
        {
            var title = new Paragraph { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, target.Blocks.Count == 0 ? 0 : 12, 0, 4) };
            title.Inlines.Add(new Run
            {
                Text = release.PublishedAt is { } published ? $"v{release.Version} · {published.ToLocalTime():yyyy-MM-dd}" : $"v{release.Version}"
            });
            target.Blocks.Add(title);

            var changes = Changes(release.Notes);
            if (changes.Count == 0)
            {
                var empty = new Paragraph();
                empty.Inlines.Add(new Run { Text = "这个版本没有写更新内容。" });
                target.Blocks.Add(empty);
            }
            foreach (var (level, text) in changes)
            {
                // 圆点悬在左边，折行的文字和第一行对齐
                var item = new Paragraph { Margin = new Thickness(14 + 16 * level, 0, 0, 2), TextIndent = -14 };
                item.Inlines.Add(new Run { Text = "• " });
                AddInlines(item.Inlines, text);
                target.Blocks.Add(item);
            }
        }
    }

    /// <summary>
    /// 「更新内容」（GitHub 自动生成的说明里是 What's Changed）一节的条目，Level 是列表的缩进层级；
    /// 没有这一节时是正文的前几行。
    /// </summary>
    internal static IReadOnlyList<(int Level, string Text)> Changes(string markdown)
    {
        var section = new List<(int Level, string Text)>();
        var opening = new List<(int Level, string Text)>();
        int? sectionLevel = null;
        var inComment = false;
        var inCode = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var start = line.TrimStart();
            // 自动生成的说明里有 <!-- … --> 注释，网页上不显示
            if (inComment || start.StartsWith("<!--", StringComparison.Ordinal))
            {
                inComment = !line.Contains("-->", StringComparison.Ordinal);
                continue;
            }
            if (start.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode || line.Length == 0 || Rule().IsMatch(line) || FullChangelog().IsMatch(line))
                continue;

            if (Heading().Match(line) is { Success: true } heading)
            {
                var level = heading.Groups[1].Length;
                if (sectionLevel is { } open)
                {
                    if (level <= open)
                        break;
                    section.Add((0, heading.Groups[2].Value));
                }
                else if (IsChangesTitle(heading.Groups[2].Value))
                {
                    sectionLevel = level;
                }
                continue;
            }

            var item = ListItem().Match(line);
            var entry = item.Success
                ? (item.Groups[1].Value.Replace("\t", "  ").Length / 2, item.Groups[3].Value.Trim())
                : (0, start);
            if (sectionLevel is null)
            {
                if (opening.Count < OpeningLines)
                    opening.Add(entry);
            }
            else if (!item.Success && raw.StartsWith(' ') && section.Count > 0)
            {
                // 列表项折行写的续行接到上一条后面；中文之间不加空格
                var previous = section[^1].Text;
                section[^1] = (section[^1].Level, previous + (previous.Length > 0 && previous[^1] >= '⺀' ? "" : " ") + start);
            }
            else
            {
                section.Add(entry);
            }
        }
        return sectionLevel is null ? opening : section;
    }

    // 自己写的说明用「更新内容」，GitHub 自动生成的是 What's Changed
    private static bool IsChangesTitle(string title)
    {
        var text = title.Trim().Trim('*', ':', '：').Trim().Replace('’', '\'');
        return text.Contains("更新内容", StringComparison.Ordinal) || text.Contains("更新说明", StringComparison.Ordinal) ||
               text.Equals("What's Changed", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddInlines(InlineCollection inlines, string text)
    {
        var position = 0;
        foreach (Match match in Inline().Matches(text))
        {
            if (match.Index > position)
                inlines.Add(new Run { Text = text[position..match.Index] });
            position = match.Index + match.Length;

            if (match.Groups["bold"].Success)
            {
                var bold = new Bold();
                bold.Inlines.Add(new Run { Text = match.Groups["bold"].Value });
                inlines.Add(bold);
            }
            else if (match.Groups["code"].Success)
            {
                inlines.Add(new Run { Text = match.Groups["code"].Value, FontFamily = new FontFamily("Consolas") });
            }
            else
            {
                var address = match.Groups["url"].Success ? match.Groups["url"].Value : match.Groups["bare"].Value;
                var label = match.Groups["text"].Success ? match.Groups["text"].Value : address;
                if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
                {
                    var link = new Hyperlink { NavigateUri = uri };
                    link.Inlines.Add(new Run { Text = label });
                    inlines.Add(link);
                }
                else
                {
                    inlines.Add(new Run { Text = match.Value });
                }
            }
        }
        if (position < text.Length)
            inlines.Add(new Run { Text = text[position..] });
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^\s*([-*_])(\s*\1){2,}\s*$")]
    private static partial Regex Rule();

    // 「完整变更」并到卡片底部的链接里
    [GeneratedRegex(@"^\s*\*\*(Full Changelog|完整变更)\*\*", RegexOptions.IgnoreCase)]
    private static partial Regex FullChangelog();

    // 裸链接不带上结尾的标点，和 GitHub 一样
    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|__(?<bold>.+?)__|`(?<code>[^`]+)`|\[(?<text>[^\]]+)\]\((?<url>https?://[^)\s]+)\)|(?<bare>https?://[^\s<>()，。、；：！？]*[^\s<>()，。、；：！？.,;:!?'""])")]
    private static partial Regex Inline();
}
