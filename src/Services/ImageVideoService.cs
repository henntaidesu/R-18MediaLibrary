using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NAudio.MediaFoundation;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// AI 生成视频的参数：提示词（描述画面里的动作）、分辨率档位（480 / 720）、每段秒数（相邻两张之间的过渡时长）、
/// 是否首尾相接（最后一张再过渡回第一张，做成可循环播放的视频）。
/// </summary>
public sealed record ImageVideoOptions(string Prompt, int Resolution, double SegmentSeconds, bool Loop);

/// <summary>一次图片生成视频任务的状态（两端轮询显示进度）。</summary>
public sealed class ImageVideoJob
{
    public required string Id { get; init; }
    public required string WorkId { get; init; }
    /// <summary>输出视频的完整路径（完成前是最终要落的名字，生成中写的是旁边的 .part 临时文件）。</summary>
    public required string Output { get; set; }
    /// <summary>总段数（相邻两张图之间一段）。</summary>
    public required int Total { get; init; }
    /// <summary>已生成的段数。</summary>
    public int Done;
    /// <summary>queued / running / done / error / cancelled</summary>
    public volatile string State = "queued";
    /// <summary>当前在做什么（显示用）：检查模型 / 上传图片 / 生成第 k 段 / 合成视频。</summary>
    public volatile string Stage = "";
    public string? Error;
    public DateTime Finished;
    internal readonly CancellationTokenSource Cts = new();
    internal volatile string? PromptId;
}

/// <summary>
/// 图片生成视频（深度学习）：把作品里选中的一组图片（多为同一构图的差分 CG）按文件名顺序，
/// 相邻两张分别作为首帧与尾帧，交给 ComfyUI 上的 Wan2.2 I2V-A14B 模型（WanFirstLastFrameToVideo）补出中间的动作，
/// 各段首尾相接拼成一个连贯的 MP4，存回图片所在的文件夹。
///
/// - 推理全在 ComfyUI 里（地址见 <see cref="ComfyUiClient"/>）：本程序只上传图片、提交工作流、取回逐帧 PNG。
///   模型文件按名字特征自动认（i2v + high_noise / low_noise、umt5、wan 2.1 VAE），装了 lightx2v 4 步 LoRA 就走 4 步快速采样。
/// - 拼接：第 2 段起丢掉首帧（它就是上一段的尾帧，同一张图），否则每个关键帧会停一帧、看着一顿。
/// - 编码用 Windows 自带的 Media Foundation H.264（SinkWriter，经 NAudio 的互操作声明），质量 VBR、16fps（Wan 的原生帧率）。
/// - 生成很吃显存，同一时刻只跑一个任务，其余排队；可随时取消（排队中的从 ComfyUI 队列里删掉，执行中的中断）。
/// - 先写 .part.mp4，成功后再改名，失败 / 取消删掉，不在作品目录留半截文件。
/// </summary>
public static class ImageVideoService
{
    public static readonly string[] ImageExts = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp"];

    /// <summary>一次最多几张（段数 = 张数 - 1，每段几分钟，再多没有意义）。</summary>
    public const int MaxImages = 60;

    public const int Fps = 16;

    public const string DefaultPrompt = "日系动画风格，人物自然、连贯地做出动作，表情随之变化，镜头固定不动，背景不变，画面稳定流畅";

    private const string NegativePrompt =
        "色调艳丽，过曝，静态，细节模糊不清，字幕，风格，作品，画作，画面，静止，整体发灰，最差质量，低质量，JPEG压缩残留，丑陋的，残缺的，" +
        "多余的手指，画得不好的手部，画得不好的脸部，畸形的，毁容的，形态畸形的肢体，手指融合，静止不动的画面，杂乱的背景，三条腿，背景人很多，倒着走";

    private static readonly ConcurrentDictionary<string, ImageVideoJob> Jobs = new();
    private static readonly SemaphoreSlim Gate = new(1);

    /// <summary>任务状态有变化（开始 / 进度 / 结束）。桌面端据此刷新。</summary>
    public static event Action<ImageVideoJob>? Changed;

    /// <summary>某个作品的任务（含 30 分钟内结束的，供界面显示结果）。</summary>
    public static List<ImageVideoJob> JobsOf(string workId)
    {
        var cutoff = DateTime.Now.AddMinutes(-30);
        foreach (var j in Jobs.Values.Where(j => j.Finished != default && j.Finished < cutoff).ToList())
            Jobs.TryRemove(j.Id, out _);
        return Jobs.Values.Where(j => j.WorkId == workId).OrderBy(j => j.Id).ToList();
    }

    /// <summary>
    /// 开一个生成任务（后台）。<paramref name="images"/> 必须是同一文件夹下、已校验过的完整路径，至少两张；
    /// 按文件名排序后逐段生成，输出放在该文件夹，名字为 <paramref name="name"/>（空则用文件夹名），重名自动加序号。
    /// </summary>
    public static ImageVideoJob Start(string workId, IReadOnlyList<string> images, ImageVideoOptions opt, string? name)
    {
        var dir = Path.GetDirectoryName(images[0])!;
        var sorted = images.OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).ToList();
        if (opt.Loop && sorted.Count > 1)
            sorted.Add(sorted[0]);
        var job = new ImageVideoJob
        {
            Id = DateTime.Now.Ticks.ToString(),
            WorkId = workId,
            Output = UniqueOutput(dir, name),
            Total = Math.Max(1, sorted.Count - 1),
            Stage = "排队中",
        };
        Jobs[job.Id] = job;
        Changed?.Invoke(job);
        _ = Task.Run(() => RunAsync(job, sorted, opt));
        return job;
    }

    /// <summary>取消任务（排队中 / 生成中都可以）。</summary>
    public static bool Cancel(string jobId)
    {
        if (!Jobs.TryGetValue(jobId, out var job) || job.Finished != default)
            return false;
        job.Cts.Cancel();
        if (job.PromptId is { } pid)
            _ = ComfyUiClient.CancelAsync(pid);
        return true;
    }

    private static string UniqueOutput(string dir, string? name)
    {
        var baseName = SanitizeName(string.IsNullOrWhiteSpace(name) ? Path.GetFileName(dir.TrimEnd('\\', '/')) : name!);
        if (baseName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            baseName = baseName[..^4];
        if (baseName.Length == 0)
            baseName = "video";
        var path = Path.Combine(dir, baseName + ".mp4");
        for (var i = 2; File.Exists(path) || File.Exists(PartOf(path)) || Jobs.Values.Any(j => j.Output == path && j.Finished == default); i++)
            path = Path.Combine(dir, $"{baseName} ({i}).mp4");
        return path;
    }

    private static string SanitizeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(s.Trim().Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return clean.Length > 120 ? clean[..120] : clean;
    }

    // .part 后仍以 .mp4 结尾：SinkWriter 按扩展名选容器
    private static string PartOf(string output) => output[..^4] + ".part.mp4";

    private static void Report(ImageVideoJob job, string stage)
    {
        job.Stage = stage;
        Changed?.Invoke(job);
    }

    private static async Task RunAsync(ImageVideoJob job, List<string> images, ImageVideoOptions opt)
    {
        var ct = job.Cts.Token;
        var part = PartOf(job.Output);
        var entered = false;
        try
        {
            await Gate.WaitAsync(ct);
            entered = true;
            job.State = "running";
            Logger.Info($"AI 生成视频开始：{job.WorkId}，{images.Count} 张 / {job.Total} 段 → {job.Output}");
            await GenerateAsync(job, images, opt, part, ct);
            File.Move(part, job.Output);
            job.State = "done";
            job.Stage = "";
            Logger.Info($"AI 生成视频完成：{job.Output}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.State = "cancelled";
            Logger.Info($"AI 生成视频已取消：{job.Output}");
            TryDelete(part);
        }
        catch (Exception e)
        {
            job.Error = e is COMException ce ? $"视频编码失败（0x{ce.HResult:X8}）：{ce.Message}" : e.Message;
            job.State = "error";
            Logger.Warning($"AI 生成视频失败：{job.WorkId} → {job.Output}：{e}");
            TryDelete(part);
        }
        finally
        {
            job.Finished = DateTime.Now;
            if (entered)
                Gate.Release();
            Changed?.Invoke(job);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }

    // ---------- ComfyUI ----------

    /// <summary>工作流要用到的模型文件名（ComfyUI 里的名字，含子目录）。LoRA 没装为 null。</summary>
    private sealed record WanModels(string High, string Low, string Clip, string Vae, string? LoraHigh, string? LoraLow);

    /// <summary>
    /// 在 ComfyUI 的模型列表里认出 Wan2.2 I2V-A14B 两个专家模型、umt5 文本编码器、Wan 2.1 VAE 与（可选的）4 步 LoRA。
    /// 配置 comfyui.model_high 等可强行指定；缺了就把缺哪个、该放哪写进错误信息。
    /// </summary>
    private static async Task<WanModels> ResolveModelsAsync(CancellationToken ct)
    {
        var unets = (await ComfyUiClient.GetOptionsAsync("UNETLoader", "unet_name", ct) ?? [])
            .Concat(await ComfyUiClient.GetOptionsAsync("UnetLoaderGGUF", "unet_name", ct) ?? []).ToList();
        var clips = await ComfyUiClient.GetOptionsAsync("CLIPLoader", "clip_name", ct) ?? [];
        var vaes = await ComfyUiClient.GetOptionsAsync("VAELoader", "vae_name", ct) ?? [];
        var loras = await ComfyUiClient.GetOptionsAsync("LoraLoaderModelOnly", "lora_name", ct) ?? [];

        static bool Has(string s, params string[] parts) => parts.All(p => s.Contains(p, StringComparison.OrdinalIgnoreCase));
        string? Pick(string key, List<string> list, Func<string, bool> match)
        {
            var conf = (AppConfig.Read("comfyui", key, "") ?? "").Trim();
            if (conf.Length > 0)
                return list.Contains(conf) ? conf : null;
            return list.FirstOrDefault(match);
        }

        var high = Pick("model_high", unets, s => Has(s, "i2v", "high") && !Has(s, "5b"));
        var low = Pick("model_low", unets, s => Has(s, "i2v", "low") && !Has(s, "5b"));
        var clip = Pick("clip", clips, s => Has(s, "umt5"));
        // A14B 用的是 Wan 2.1 的 VAE；wan2.2_vae 只配 TI2V-5B，混用会报通道数不符
        var vae = Pick("vae", vaes, s => Has(s, "wan") && Has(s, "2.1") && Has(s, "vae") || Has(s, "wan_2.1_vae"));
        var loraHigh = Pick("lora_high", loras, s => Has(s, "i2v", "high") && (Has(s, "lightx2v") || Has(s, "lightning")));
        var loraLow = Pick("lora_low", loras, s => Has(s, "i2v", "low") && (Has(s, "lightx2v") || Has(s, "lightning")));

        var missing = new List<string>();
        if (high == null) missing.Add("models/diffusion_models：wan2.2_i2v_high_noise_14B_fp8_scaled.safetensors");
        if (low == null) missing.Add("models/diffusion_models：wan2.2_i2v_low_noise_14B_fp8_scaled.safetensors");
        if (clip == null) missing.Add("models/text_encoders：umt5_xxl_fp8_e4m3fn_scaled.safetensors");
        if (vae == null) missing.Add("models/vae：wan_2.1_vae.safetensors");
        if (missing.Count > 0)
            throw new InvalidOperationException("ComfyUI 缺少 Wan2.2 模型文件，请放到 ComfyUI 目录下：" + string.Join("；", missing));
        // 两个 LoRA 要成对，只有一个等于没有
        return loraHigh != null && loraLow != null
            ? new WanModels(high!, low!, clip!, vae!, loraHigh, loraLow)
            : new WanModels(high!, low!, clip!, vae!, null, null);
    }

    /// <summary>检查 ComfyUI 是否可用、模型是否齐全（设置页的「测试连接」用）。返回 (是否可用, 说明)。</summary>
    public static async Task<(bool Ok, string Message)> CheckAsync()
    {
        var info = await ComfyUiClient.PingAsync();
        if (info == null)
            return (false, $"连不上 ComfyUI（{ComfyUiClient.BaseUrl}），请先启动 ComfyUI");
        try
        {
            var m = await ResolveModelsAsync(CancellationToken.None);
            return (true, $"{info}；模型齐全" + (m.LoraHigh != null ? "，已装 4 步加速 LoRA" : "，未装 4 步加速 LoRA（每段会慢很多）"));
        }
        catch (Exception e) when (e is InvalidOperationException or System.Net.Http.HttpRequestException
                                       or TaskCanceledException or System.Text.Json.JsonException)
        {
            return (false, $"{info}；{e.Message}");
        }
    }

    /// <summary>Wan 的画面尺寸：按第一张图的宽高比、在档位面积内取宽高，各取 16 的倍数。</summary>
    private static (int W, int H) PickSize(string firstImage, int resolution)
    {
        var (sw, sh) = ReadSize(firstImage) ?? (4, 3);
        double area = resolution >= 720 ? 1280.0 * 720 : 832.0 * 480;
        var aspect = (double)sw / sh;
        var w = Math.Sqrt(area * aspect);
        var h = w / aspect;
        static int R16(double v) => Math.Max(16, (int)Math.Round(v / 16) * 16);
        return (R16(w), R16(h));
    }

    /// <summary>每段帧数：Wan 要求 4k+1 帧，16fps。</summary>
    private static int SegmentLength(double seconds)
    {
        var k = (int)Math.Round(Math.Clamp(seconds, 1, 7.5) * Fps / 4);
        return Math.Max(4, k) * 4 + 1;
    }

    private static JsonObject Node(string cls, JsonObject inputs) => new() { ["class_type"] = cls, ["inputs"] = inputs };
    private static JsonArray Link(string id, int slot = 0) => new(id, slot);

    /// <summary>一段（首帧 → 尾帧）的 API 格式工作流：两专家 KSamplerAdvanced 接力（高噪 → 低噪），PreviewImage 输出逐帧 PNG。</summary>
    private static JsonObject BuildWorkflow(WanModels m, string startImg, string endImg, int w, int h, int length,
        string prompt, long seed)
    {
        var fast = m.LoraHigh != null;
        int steps = fast ? 4 : 20, split = steps / 2;
        double cfg = fast ? 1.0 : 3.5;
        var wf = new JsonObject
        {
            ["1"] = Node("UNETLoader", new() { ["unet_name"] = m.High, ["weight_dtype"] = "default" }),
            ["2"] = Node("UNETLoader", new() { ["unet_name"] = m.Low, ["weight_dtype"] = "default" }),
            ["7"] = Node("CLIPLoader", new() { ["clip_name"] = m.Clip, ["type"] = "wan", ["device"] = "default" }),
            ["8"] = Node("CLIPTextEncode", new() { ["text"] = prompt, ["clip"] = Link("7") }),
            ["9"] = Node("CLIPTextEncode", new() { ["text"] = NegativePrompt, ["clip"] = Link("7") }),
            ["10"] = Node("VAELoader", new() { ["vae_name"] = m.Vae }),
            ["11"] = Node("LoadImage", new() { ["image"] = startImg }),
            ["12"] = Node("LoadImage", new() { ["image"] = endImg }),
            ["13"] = Node("WanFirstLastFrameToVideo", new()
            {
                ["positive"] = Link("8"), ["negative"] = Link("9"), ["vae"] = Link("10"),
                ["width"] = w, ["height"] = h, ["length"] = length, ["batch_size"] = 1,
                ["start_image"] = Link("11"), ["end_image"] = Link("12"),
            }),
        };
        string highModel = "1", lowModel = "2";
        if (fast)
        {
            wf["3"] = Node("LoraLoaderModelOnly", new() { ["model"] = Link("1"), ["lora_name"] = m.LoraHigh, ["strength_model"] = 1.0 });
            wf["4"] = Node("LoraLoaderModelOnly", new() { ["model"] = Link("2"), ["lora_name"] = m.LoraLow, ["strength_model"] = 1.0 });
            (highModel, lowModel) = ("3", "4");
        }
        wf["5"] = Node("ModelSamplingSD3", new() { ["model"] = Link(highModel), ["shift"] = 8.0 });
        wf["6"] = Node("ModelSamplingSD3", new() { ["model"] = Link(lowModel), ["shift"] = 8.0 });
        wf["14"] = Node("KSamplerAdvanced", new()
        {
            ["model"] = Link("5"), ["add_noise"] = "enable", ["noise_seed"] = seed, ["steps"] = steps, ["cfg"] = cfg,
            ["sampler_name"] = "euler", ["scheduler"] = "simple",
            ["positive"] = Link("13", 0), ["negative"] = Link("13", 1), ["latent_image"] = Link("13", 2),
            ["start_at_step"] = 0, ["end_at_step"] = split, ["return_with_leftover_noise"] = "enable",
        });
        wf["15"] = Node("KSamplerAdvanced", new()
        {
            ["model"] = Link("6"), ["add_noise"] = "disable", ["noise_seed"] = seed, ["steps"] = steps, ["cfg"] = cfg,
            ["sampler_name"] = "euler", ["scheduler"] = "simple",
            ["positive"] = Link("13", 0), ["negative"] = Link("13", 1), ["latent_image"] = Link("14"),
            ["start_at_step"] = split, ["end_at_step"] = 10000, ["return_with_leftover_noise"] = "disable",
        });
        wf["16"] = Node("VAEDecode", new() { ["samples"] = Link("15"), ["vae"] = Link("10") });
        wf["17"] = Node("PreviewImage", new() { ["images"] = Link("16") });
        return wf;
    }

    /// <summary>等一段生成完，返回逐帧 PNG 的位置。ComfyUI 一时连不上（重启、忙）时最多容忍 2 分钟。</summary>
    private static async Task<List<(string File, string Subfolder, string Type)>> WaitResultAsync(string promptId, CancellationToken ct)
    {
        var lastOk = DateTime.Now;
        while (true)
        {
            await Task.Delay(2000, ct);
            try
            {
                var r = await ComfyUiClient.GetResultAsync(promptId, ct);
                lastOk = DateTime.Now;
                if (r != null)
                    return r;
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (DateTime.Now - lastOk > TimeSpan.FromMinutes(2))
                    throw new InvalidOperationException($"ComfyUI 已断开（{ComfyUiClient.BaseUrl}）：{e.Message}");
            }
        }
    }

    private static async Task GenerateAsync(ImageVideoJob job, List<string> images, ImageVideoOptions opt, string part, CancellationToken ct)
    {
        Report(job, "检查 ComfyUI");
        if (await ComfyUiClient.PingAsync(ct: ct) == null)
            throw new InvalidOperationException($"连不上 ComfyUI（{ComfyUiClient.BaseUrl}），请先启动 ComfyUI");
        var models = await ResolveModelsAsync(ct);
        var (w, h) = PickSize(images[0], opt.Resolution);
        var length = SegmentLength(opt.SegmentSeconds);
        var prompt = string.IsNullOrWhiteSpace(opt.Prompt) ? DefaultPrompt : opt.Prompt.Trim();

        // 上传关键帧（同一张图只传一次：首尾相接时最后一张就是第一张）
        Report(job, "上传图片");
        var uploaded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < images.Count; i++)
        {
            if (uploaded.ContainsKey(images[i]))
                continue;
            var name = $"{job.Id}_{i:D3}{Path.GetExtension(images[i]).ToLowerInvariant()}";
            uploaded[images[i]] = await ComfyUiClient.UploadImageAsync(await File.ReadAllBytesAsync(images[i], ct), name, ct);
        }

        using var enc = new FrameEncoder(part, w, h, Fps);
        var rnd = new Random();
        for (var seg = 0; seg < job.Total; seg++)
        {
            ct.ThrowIfCancellationRequested();
            Report(job, $"生成第 {seg + 1} / {job.Total} 段");
            var wf = BuildWorkflow(models, uploaded[images[seg]], uploaded[images[seg + 1]], w, h, length, prompt,
                rnd.NextInt64(1, long.MaxValue / 2));
            job.PromptId = await ComfyUiClient.QueueAsync(wf, ct);
            List<(string File, string Subfolder, string Type)> frames;
            try
            {
                frames = await WaitResultAsync(job.PromptId, ct);
            }
            finally
            {
                job.PromptId = null;
            }
            if (frames.Count == 0)
                throw new InvalidOperationException($"第 {seg + 1} 段没有生成任何画面");
            // 第 2 段起丢掉首帧：它和上一段的尾帧是同一张关键帧
            foreach (var f in seg == 0 ? frames : frames.Skip(1))
            {
                ct.ThrowIfCancellationRequested();
                enc.Write(DecodeToFrame(await ComfyUiClient.ViewAsync(f.File, f.Subfolder, f.Type, ct), w, h));
            }
            Interlocked.Increment(ref job.Done);
            Changed?.Invoke(job);
        }
        Report(job, "合成视频");
        enc.Finish();
    }

    // ---------- 图片 ----------

    private static (int, int)? ReadSize(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var f = dec.Frames[0];
            return (f.PixelWidth, f.PixelHeight);
        }
        catch (Exception e)
        {
            Logger.Warning($"AI 生成视频：读不出图片尺寸：{path}：{e.Message}");
            return null;
        }
    }

    /// <summary>把一帧 PNG 解成 w×h 的自上而下 BGRA 像素（尺寸不符时等比缩放居中补黑——正常情况下 ComfyUI 给的就是 w×h）。</summary>
    private static byte[] DecodeToFrame(byte[] png, int w, int h)
    {
        var frame = new byte[w * 4 * h];
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bi.StreamSource = new MemoryStream(png);
        bi.EndInit();
        BitmapSource src = bi;
        if (src.PixelWidth != w || src.PixelHeight != h)
        {
            var k = Math.Min((double)w / src.PixelWidth, (double)h / src.PixelHeight);
            src = new TransformedBitmap(src, new ScaleTransform(k, k));
        }
        var conv = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
        int cw = Math.Min(conv.PixelWidth, w), ch = Math.Min(conv.PixelHeight, h);
        var px = new byte[cw * 4 * ch];
        conv.CopyPixels(new Int32Rect(0, 0, cw, ch), px, cw * 4, 0);
        int ox = (w - cw) / 2, oy = (h - ch) / 2;
        for (var y = 0; y < ch; y++)
            Buffer.BlockCopy(px, y * cw * 4, frame, ((oy + y) * w + ox) * 4, cw * 4);
        for (var i = 3; i < frame.Length; i += 4)
            frame[i] = 255;
        return frame;
    }

    // ---------- Media Foundation 编码 ----------

    /// <summary>逐帧写 H.264 MP4（Media Foundation SinkWriter）。</summary>
    private sealed class FrameEncoder : IDisposable
    {
        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
        private static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
        private static readonly Guid CODECAPI_AVEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
        private static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
        private const int MFVideoInterlace_Progressive = 2;
        private const int eAVEncH264VProfile_High = 100;
        private const int eAVEncCommonRateControlMode_Quality = 3;

        private readonly IMFSinkWriter _writer;
        private readonly int _stream;
        private readonly long _frameDur;
        private long _time;

        private static long Pack(int hi, int lo) => ((long)hi << 32) | (uint)lo;

        public FrameEncoder(string path, int w, int h, int fps)
        {
            MediaFoundationApi.Startup();
            _frameDur = 10_000_000L / fps;
            MediaFoundationInterop.MFCreateSinkWriterFromURL(path, null, null, out _writer);

            var outType = MediaFoundationApi.CreateMediaType();
            outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            outType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
            outType.SetUINT32(MF_MT_AVG_BITRATE, Math.Clamp(w * h * 8, 4_000_000, 40_000_000));
            outType.SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            outType.SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
            outType.SetUINT64(MF_MT_FRAME_SIZE, Pack(w, h));
            outType.SetUINT64(MF_MT_FRAME_RATE, Pack(fps, 1));
            outType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
            _writer.AddStream(outType, out _stream);
            Marshal.ReleaseComObject(outType);

            var inType = MediaFoundationApi.CreateMediaType();
            inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            inType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            inType.SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            inType.SetUINT64(MF_MT_FRAME_SIZE, Pack(w, h));
            inType.SetUINT64(MF_MT_FRAME_RATE, Pack(fps, 1));
            inType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
            // 正的步长 = 自上而下存放；RGB 默认是自下而上，不写这项画面会上下颠倒
            inType.SetUINT32(MF_MT_DEFAULT_STRIDE, w * 4);

            var encAttr = MediaFoundationApi.CreateAttributes(3);
            encAttr.SetUINT32(CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_Quality);
            encAttr.SetUINT32(CODECAPI_AVEncCommonQuality, 85);
            encAttr.SetUINT32(CODECAPI_AVEncMPVGOPSize, fps * 2);
            _writer.SetInputMediaType(_stream, inType, encAttr);
            Marshal.ReleaseComObject(inType);
            Marshal.ReleaseComObject(encAttr);
            _writer.BeginWriting();
        }

        public void Write(byte[] frame)
        {
            var buf = MediaFoundationApi.CreateMemoryBuffer(frame.Length);
            var sample = MediaFoundationApi.CreateSample();
            try
            {
                buf.Lock(out var ptr, out _, out _);
                try { Marshal.Copy(frame, 0, ptr, frame.Length); }
                finally { buf.Unlock(); }
                buf.SetCurrentLength(frame.Length);
                sample.AddBuffer(buf);
                sample.SetSampleTime(_time);
                sample.SetSampleDuration(_frameDur);
                _writer.WriteSample(_stream, sample);
                _time += _frameDur;
            }
            finally
            {
                Marshal.ReleaseComObject(sample);
                Marshal.ReleaseComObject(buf);
            }
        }

        public void Finish()
        {
            _writer.DoFinalize();
        }

        // 没 Finish 就释放（出错 / 取消）：文件不完整，由调用方删掉
        public void Dispose() => Marshal.ReleaseComObject(_writer);
    }
}
