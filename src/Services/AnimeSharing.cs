using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using R18MediaLibrary.Core;
using HtmlAgilityPack;

namespace R18MediaLibrary.Services;

/// <summary>Anime-sharing 论坛搜索结果的一条帖子。</summary>
public class AsSearchResult
{
    public string Title { get; init; } = "";
    public string Url { get; init; } = "";       // threads/xxx 相对路径
    public string Minor { get; init; } = "";     // 作者 · 日期 · 回复数 · 版块
    public string Snippet { get; init; } = "";   // 帖子摘要
    public string Thumb { get; init; } = "";     // 缩略图地址
}

/// <summary>
/// Anime-sharing 论坛：搜索作品帖子 + 从帖子提取网盘下载链接
/// （对应 Python 版 get_as_work_upgroup_url.py / get_webdrive_url.py）。
/// </summary>
public static class AnimeSharing
{
    /// <summary>
    /// 按番号搜索论坛，逐条解析搜索结果列表。请求失败时返回空列表——与「真没有帖子」分不开，
    /// 要据结果写「无结果」缓存或下结论的调用方请改用 <see cref="TrySearchWorkAsync"/>。
    /// </summary>
    public static async Task<List<AsSearchResult>> SearchWorkAsync(string workId) =>
        await TrySearchWorkAsync(workId) ?? [];

    /// <summary>
    /// 同 <see cref="SearchWorkAsync"/>，但请求失败（断网、超时、站点报错）返回 null：
    /// 失败若当成 0 条结果，会被写进 7 天「无结果」缓存、或把作品永久判成没有资源。
    /// </summary>
    public static async Task<List<AsSearchResult>?> TrySearchWorkAsync(string workId)
    {
        var results = new List<AsSearchResult>();
        try
        {
            var client = Http.Shared();
            var url = $"https://www.anime-sharing.com/search/52383544/?q={workId}&o=relevance";
            var html = await client.GetStringAsync(url);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var items = doc.DocumentNode.SelectNodes(
                "//*[contains(@class,'block-body')]//*[contains(@class,'block-row')]");
            if (items == null)
            {
                // 没有结果列表：多半是真没搜到。但论坛的防刷限流（XenForo：You must wait at least N seconds…）
                // 也是一张没有结果列表的页面——那种只能算失败，不能当 0 条写进「无结果」缓存。
                // 只认这一句明确的限流提示；其它认不出的页面仍按 0 条处理（拿不准时别把真「没搜到」判成失败，
                // 否则占位行会一直卡在「搜索可用下载连接」）
                if (html.Contains("You must wait at least", StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Warning($"AS 论坛搜索 {workId}：论坛限流（操作太频繁），按失败处理");
                    return null;
                }
                return results;
            }

            foreach (var item in items)
            {
                var titleA = item.SelectSingleNode(".//*[contains(@class,'contentRow-title')]//a");
                var href = titleA?.GetAttributeValue("href", "") ?? "";
                if (href.Length == 0 || !href.Contains("/threads/"))
                    continue;
                var title = SqueezeText(titleA!);

                // 去掉 ?q= 查询串和 #post 锚点，保留 threads/xxx 相对路径
                href = Uri.UnescapeDataString(href);
                href = href.Split('?')[0].Split('#')[0].Trim('/');

                // 作者 · 日期 · 回复数 · 版块
                var minorNodes = item.SelectNodes(".//*[contains(@class,'contentRow-minor')]//li");
                var minor = minorNodes == null
                    ? ""
                    : string.Join(" · ", minorNodes.Select(SqueezeText).Where(x => x.Length > 0));

                // 帖子摘要（Title / Brand / Size / Release Date 等详情）
                var snippetNode = item.SelectSingleNode(".//*[contains(@class,'contentRow-snippet')]");
                var snippet = snippetNode == null ? "" : HtmlEntity.DeEntitize(snippetNode.InnerText).Trim();

                // 作品缩略图
                var thumbNode = item.SelectSingleNode(
                    ".//*[contains(@class,'structItem-iconContainer')]//img[contains(@class,'thread-thumbnail')]");
                var thumb = thumbNode?.GetAttributeValue("src", "") ?? "";

                results.Add(new AsSearchResult
                {
                    Title = title, Url = href, Minor = minor, Snippet = snippet, Thumb = thumb,
                });
            }
        }
        catch (Exception e)
        {
            Logger.Error(e, "AS 论坛搜索");
            return null;
        }
        return results;
    }

    /// <summary>
    /// 从帖子页面提取被 debrid-link 支持的网盘下载链接。
    /// 返回 (链接列表, 帖子标题)；多于一个链接时过滤掉 mp3 链接（除非全是 mp3）。
    /// 请求失败时返回空列表——与「帖子里真没有链接」分不开，要据此下结论（判「无可用下载连接」）的调用方
    /// 请改用 <see cref="TryGetWorkDownUrlsAsync"/>。
    /// </summary>
    public static async Task<(List<string> Urls, string? Title)> GetWorkDownUrlsAsync(string threadPath) =>
        await TryGetWorkDownUrlsAsync(threadPath) ?? (new List<string>(), null);

    /// <summary>
    /// 同 <see cref="GetWorkDownUrlsAsync"/>，但请求失败（断网、超时、论坛 5xx / 限流）返回 null。
    /// 帖子已删除（404 / 410）是确定的结论，按「没有链接」返回空列表。
    /// </summary>
    public static async Task<(List<string> Urls, string? Title)?> TryGetWorkDownUrlsAsync(string threadPath)
    {
        try
        {
            var client = Http.Shared();
            var url = $"https://www.anime-sharing.com/{threadPath}/";
            var html = await client.GetStringAsync(url);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var titleNode = doc.DocumentNode.SelectSingleNode("//h1[contains(@class,'p-title-value')]");
            var title = titleNode == null ? null : HtmlEntity.DeEntitize(titleNode.InnerText).Trim();
            if (title is { Length: > 40 })
                title = title[..40] + "\n" + title[40..];

            var domains = await DebridLinkClient.SupportedDomainsAsync();
            var hrefList = new List<string>();
            var seen = new HashSet<string>();
            foreach (var xpath in new[]
                     {
                         "//span[contains(@class,'bbcode-box-content')]//a",
                         "//div[contains(@class,'bbWrapper')]//a",
                     })
            {
                var anchors = doc.DocumentNode.SelectNodes(xpath);
                if (anchors == null)
                    continue;
                foreach (var a in anchors)
                {
                    var href = a.GetAttributeValue("href", "");
                    // 去重并保持原始顺序
                    if (href.Length > 0 && DebridLinkClient.IsSupported(href, domains) && seen.Add(href))
                        hrefList.Add(href);
                }
            }

            if (hrefList.Count == 0)
                return (new List<string>(), title);
            if (hrefList.Count > 1)
            {
                var notMp3 = hrefList.Where(h => !h.Contains("mp3")).ToList();
                if (notMp3.Count > 0)
                    hrefList = notMp3;
            }
            // 消耗量低的网盘优先（rapidgator → katfile → 其它）；同档保持帖子里的原始顺序（OrderBy 稳定）。
            // 之后各处按出现顺序取「第一个可用的网盘」，排序一次即全部生效
            return (hrefList.OrderBy(PostCombiner.UrlRank).ToList(), title);
        }
        catch (System.Net.Http.HttpRequestException e)
            when (e.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
            Logger.Warning($"AS 帖子 {threadPath} 已不存在（{e.StatusCode}）");
            return (new List<string>(), null);
        }
        catch (Exception e)
        {
            Logger.Error(e, "AS 帖子链接提取");
            return null;
        }
    }

    private static string SqueezeText(HtmlNode node) =>
        string.Join(' ', HtmlEntity.DeEntitize(node.InnerText)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
