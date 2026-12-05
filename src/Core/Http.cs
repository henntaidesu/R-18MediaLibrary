using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace R18MediaLibrary.Core;

/// <summary>HttpClient 工厂：按当前代理设置创建客户端（对应 Python 各模块的 requests.Session）。</summary>
public static class Http
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    /// <summary>
    /// 创建客户端。userAgent 非空时覆盖默认的 Chrome UA——个别站点的防护网关
    /// （如 pawchive 前置的 DDoS-Guard）会专门拦截"浏览器 UA 但没有浏览器握手"的请求，
    /// 这类站点反而要用中性 UA 才放行，见 <see cref="Services.PawchiveApi.UserAgent"/>。
    /// cookies 非空时改用给定的 cookie 罐：需要跨请求收集 Set-Cookie 的流程（如 E-Hentai 的
    /// 账号登录：论坛下发 ipb_* 后还要带着它们去里站领 igneous）必须共用同一个罐。
    /// </summary>
    public static HttpClient CreateClient(
        TimeSpan? timeout = null, string? userAgent = null, CookieContainer? cookies = null,
        bool followRedirects = true)
    {
        var (enabled, proxy) = AppConfig.ReadProxy();
        // 像浏览器一样自动协商并解压 gzip/deflate/br，否则 Cloudflare 等可能返回压缩内容导致读到乱码
        var handler = new HttpClientHandler
        {
            // 替网页代取任意地址（/api/thumb）时要关掉、自己逐跳检查目标，见 WebServer.ApiThumbAsync
            AllowAutoRedirect = followRedirects,
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (cookies != null)
            handler.CookieContainer = cookies;
        if (enabled)
        {
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        var client = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent ?? UserAgent);
        return client;
    }

    private static readonly ConcurrentDictionary<string, HttpClient> SharedClients = new();

    /// <summary>
    /// 进程内共用的客户端：同一组参数（代理、UA、超时、是否跟随跳转、是否带 cookie 罐）只建一个，代理设置变了才换新的。
    /// 给「每次调用都 new 一个 HttpClient」的地方用——那样每个请求都重新建连接、TLS 握手，连接用完就丢，
    /// 翻一页图就是几十个 TIME_WAIT，量大时还会耗尽本机端口。
    ///
    /// 注意：
    /// - 返回的客户端是共用的，**不要 Dispose，也不要改它的 DefaultRequestHeaders**；逐请求的头（Cookie / Referer / Authorization）写在 HttpRequestMessage 上。
    /// - 默认不带 cookie 罐（UseCookies=false）：共用的罐子会把 A 账号被种的 cookie 带到 B 的请求上（见 CLAUDE.md 账号访问一节）。
    ///   cookieJar=true 只给匿名站点用（如 pawchive 的 DDoS-Guard 放行 cookie），同一组参数共用一个罐。
    /// - 换代理后旧客户端不 Dispose（别的线程可能还有请求在途），交给 GC。
    /// </summary>
    public static HttpClient Shared(TimeSpan? timeout = null, string? userAgent = null,
        bool followRedirects = true, bool cookieJar = false)
    {
        var (enabled, proxy) = AppConfig.ReadProxy();
        var proxyKey = enabled ? proxy.Address?.ToString() ?? "" : "";
        var t = timeout ?? TimeSpan.FromSeconds(30);
        var key = $"{proxyKey}|{userAgent ?? UserAgent}|{t.Ticks}|{followRedirects}|{cookieJar}";
        return SharedClients.GetOrAdd(key, _ =>
        {
            // 同一组参数的旧代理版本不再用：从表里拿掉（不 Dispose）
            var suffix = key[key.IndexOf('|')..];
            foreach (var k in SharedClients.Keys)
                if (k != key && k.EndsWith(suffix, StringComparison.Ordinal) &&
                    k[..k.IndexOf('|')] != proxyKey)
                    SharedClients.TryRemove(k, out var _);
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = followRedirects,
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = cookieJar,
                // 长驻连接定期换新，DNS 变化（图床换 IP 等）能跟上
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            };
            if (cookieJar)
                handler.CookieContainer = new CookieContainer();
            if (enabled)
            {
                handler.Proxy = proxy;
                handler.UseProxy = true;
            }
            var client = new HttpClient(handler) { Timeout = t };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent ?? UserAgent);
            return client;
        });
    }
}
