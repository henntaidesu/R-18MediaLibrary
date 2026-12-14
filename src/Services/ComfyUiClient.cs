using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// 本机（或局域网）ComfyUI 的 HTTP 接口：上传图片、提交工作流（API 格式）、查执行结果、取输出图片、中断。
/// 地址取自配置 <c>comfyui.url</c>（桌面独有，Web 设置页不暴露——它决定本程序会把作品图片发到哪里）。
/// 自建不走代理的 HttpClient：配置的代理是给外网站点用的，本机 / 局域网的 ComfyUI 经代理只会连不上。
/// </summary>
public static class ComfyUiClient
{
    public const string DefaultUrl = "http://127.0.0.1:8188";

    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMinutes(2),
    };

    /// <summary>本程序在 ComfyUI 侧的客户端号（排队 / 中断时用来认自己的任务）。</summary>
    public static readonly string ClientId = Guid.NewGuid().ToString("N");

    public static string BaseUrl
    {
        get
        {
            var url = (AppConfig.Read("comfyui", "url", DefaultUrl) ?? "").Trim().TrimEnd('/');
            if (url.Length == 0)
                url = DefaultUrl;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "http://" + url;
            return url;
        }
    }

    /// <summary>连通性 + 显卡信息（system_stats）。连不上返回 null。</summary>
    public static async Task<string?> PingAsync(string? baseUrl = null, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var json = await Client.GetStringAsync((baseUrl ?? BaseUrl) + "/system_stats", cts.Token);
            var node = JsonNode.Parse(json);
            var dev = node?["devices"]?[0];
            var ver = node?["system"]?["comfyui_version"]?.GetValue<string>() ?? "?";
            return dev == null ? $"ComfyUI {ver}" : $"ComfyUI {ver} · {dev["name"]?.GetValue<string>()}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>某个节点某个下拉输入的可选值（如 UNETLoader 的 unet_name = 模型文件列表）。节点不存在返回 null。</summary>
    public static async Task<List<string>?> GetOptionsAsync(string nodeClass, string input, CancellationToken ct = default)
    {
        var json = await Client.GetStringAsync($"{BaseUrl}/object_info/{Uri.EscapeDataString(nodeClass)}", ct);
        var spec = JsonNode.Parse(json)?[nodeClass]?["input"];
        if (spec == null)
            return null;
        var entry = spec["required"]?[input] ?? spec["optional"]?[input];
        // 老格式：[["a","b"], {...}]；新格式（COMBO）：["COMBO", {"options": [...]}]
        var first = entry?[0];
        JsonArray? arr = first as JsonArray ?? entry?[1]?["options"] as JsonArray;
        return arr?.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() ?? [];
    }

    /// <summary>上传一张图到 ComfyUI 的 input 目录（子目录 r18medialib），返回 LoadImage 用的名字。</summary>
    public static async Task<string> UploadImageAsync(byte[] data, string fileName, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(data);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "image", fileName);
        form.Add(new StringContent("true"), "overwrite");
        form.Add(new StringContent("input"), "type");
        form.Add(new StringContent("r18medialib"), "subfolder");
        using var resp = await Client.PostAsync(BaseUrl + "/upload/image", form, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"上传图片到 ComfyUI 失败（HTTP {(int)resp.StatusCode}）：{Trim(body)}");
        var node = JsonNode.Parse(body);
        var name = node?["name"]?.GetValue<string>() ?? fileName;
        var sub = node?["subfolder"]?.GetValue<string>() ?? "";
        return sub.Length > 0 ? sub + "/" + name : name;
    }

    /// <summary>提交一份 API 格式的工作流，返回 prompt_id。节点校验失败时把 ComfyUI 给的原因抛出来。</summary>
    public static async Task<string> QueueAsync(JsonObject workflow, CancellationToken ct = default)
    {
        var payload = new JsonObject { ["prompt"] = workflow, ["client_id"] = ClientId };
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Client.PostAsync(BaseUrl + "/prompt", content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("ComfyUI 拒绝了工作流：" + DescribePromptError(body));
        return JsonNode.Parse(body)?["prompt_id"]?.GetValue<string>()
               ?? throw new InvalidOperationException("ComfyUI 没有返回 prompt_id");
    }

    /// <summary>执行结果：还在排队 / 执行中返回 null；完成返回各输出节点的图片；出错抛异常。</summary>
    public static async Task<List<(string File, string Subfolder, string Type)>?> GetResultAsync(string promptId, CancellationToken ct = default)
    {
        var json = await Client.GetStringAsync($"{BaseUrl}/history/{Uri.EscapeDataString(promptId)}", ct);
        var entry = JsonNode.Parse(json)?[promptId];
        if (entry == null)
            return null;
        var status = entry["status"];
        if (status?["status_str"]?.GetValue<string>() == "error")
        {
            var msg = status["messages"]?.AsArray()
                .Select(m => m?[1]?["exception_message"]?.GetValue<string>())
                .FirstOrDefault(s => !string.IsNullOrEmpty(s));
            throw new InvalidOperationException("ComfyUI 执行出错：" + Trim(msg ?? "（无详情，见 ComfyUI 控制台）"));
        }
        if (status?["completed"]?.GetValue<bool>() != true)
            return null;
        var list = new List<(string, string, string)>();
        foreach (var (_, output) in entry["outputs"]?.AsObject() ?? [])
            foreach (var img in output?["images"]?.AsArray() ?? [])
                list.Add((img?["filename"]?.GetValue<string>() ?? "", img?["subfolder"]?.GetValue<string>() ?? "",
                    img?["type"]?.GetValue<string>() ?? "output"));
        return list;
    }

    public static Task<byte[]> ViewAsync(string file, string subfolder, string type, CancellationToken ct = default) =>
        Client.GetByteArrayAsync(
            $"{BaseUrl}/view?filename={Uri.EscapeDataString(file)}&subfolder={Uri.EscapeDataString(subfolder)}&type={Uri.EscapeDataString(type)}",
            ct);

    /// <summary>取消一个任务：还在排队就从队列里删掉，已经在跑就中断。</summary>
    public static async Task CancelAsync(string promptId)
    {
        try
        {
            using var del = new StringContent(new JsonObject { ["delete"] = new JsonArray(promptId) }.ToJsonString(),
                Encoding.UTF8, "application/json");
            (await Client.PostAsync(BaseUrl + "/queue", del)).Dispose();
            var queue = JsonNode.Parse(await Client.GetStringAsync(BaseUrl + "/queue"));
            var running = queue?["queue_running"]?.AsArray().Any(q => q?[1]?.GetValue<string>() == promptId) == true;
            if (running)
            {
                using var body = new StringContent(new JsonObject { ["prompt_id"] = promptId }.ToJsonString(),
                    Encoding.UTF8, "application/json");
                (await Client.PostAsync(BaseUrl + "/interrupt", body)).Dispose();
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            Logger.Warning($"取消 ComfyUI 任务失败：{e.Message}");
        }
    }

    // /prompt 校验失败回 400 + {error:{message}, node_errors:{id:{errors:[{message,details}]}}}
    private static string DescribePromptError(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            var parts = new List<string>();
            if (node?["error"]?["message"]?.GetValue<string>() is { } m)
                parts.Add(m);
            foreach (var (_, ne) in node?["node_errors"]?.AsObject() ?? [])
                foreach (var e in ne?["errors"]?.AsArray() ?? [])
                    parts.Add($"{e?["message"]?.GetValue<string>()}：{e?["details"]?.GetValue<string>()}");
            if (parts.Count > 0)
                return Trim(string.Join("；", parts));
        }
        catch (JsonException) { }
        return Trim(body);
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] + "…" : s;
}
