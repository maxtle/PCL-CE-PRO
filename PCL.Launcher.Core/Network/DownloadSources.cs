using System.Diagnostics;
using System.Net.Http;

namespace PCL;

/// <summary>下载源排序与镜像地址生成，供业务模块共享。</summary>
public static class DownloadSources
{
    /// <summary>下载文件时是否优先使用官方源。</summary>
    public static bool PreferMojang { get; set; }

    public static IEnumerable<string> Order(
        IEnumerable<string> officialUrls,
        IEnumerable<string> mirrorUrls)
    {
        return PreferMojang
            ? officialUrls.Union(mirrorUrls)
            : mirrorUrls.Union(officialUrls);
    }

    /// <summary>读取 Forge 推荐版本缓存。</summary>
    public static string? ForgeRecommendedGet(string? mcInstance)
    {
        try
        {
            if (mcInstance is null)
                return null;
            var list = LauncherCommon.ReadFile(
                Path.Combine(LauncherPaths.Temp, "Cache", "ForgeRecommendedList.json"));
            if (string.IsNullOrEmpty(list))
            {
                LauncherCommon.Log("[Download] 没有 Forge 推荐版本缓存文件");
                return null;
            }

            var json = (JsonObject)LauncherCommon.GetJson(list);
            if (!mcInstance.Contains(".") || !json.ContainsKey(mcInstance))
                return null;
            return (json[mcInstance] ?? "").ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>获取 Assets 文件的下载地址列表。</summary>
    public static IEnumerable<string> AssetsGet(string original)
    {
        original = original.Replace(
            "http://resources.download.minecraft.net",
            "https://resources.download.minecraft.net");
        return Order(
            [original],
            [
                original
                    .Replace(
                        "https://piston-data.mojang.com",
                        "https://bmclapi2.bangbang93.com/assets")
                    .Replace(
                        "https://piston-meta.mojang.com",
                        "https://bmclapi2.bangbang93.com/assets")
                    .Replace(
                        "https://resources.download.minecraft.net",
                        "https://bmclapi2.bangbang93.com/assets")
            ]);
    }
    /// <summary>
    ///     后台探测官方源与镜像源的响应速度，决定下载时优先哪一个。
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         上游的做法是在加载版本列表时判断官方源「4 秒内是否可达」，但「可达」不等于「传得快」：
    ///         国内网络常见官方源握手很快、传输很慢，导致误判为优先后下载缓慢。
    ///     </para>
    ///     <para>
    ///         这里改为实际请求一个已知的小文件并计时：只有官方源明显更快（低于镜像的 60%）
    ///         才把官方设为优先，否则维持镜像优先。整个过程在后台异步执行，不影响启动速度。
    ///     </para>
    /// </remarks>
    public static async Task ProbeAsync(CancellationToken token = default)
    {
        const string official = "https://launchermeta.mojang.com/mc/game/version_manifest.json";
        const string mirror = "https://bmclapi2.bangbang93.com/mc/game/version_manifest.json";

        var officialMs = await _MeasureAsync(official, token).ConfigureAwait(false);
        var mirrorMs = await _MeasureAsync(mirror, token).ConfigureAwait(false);

        if (officialMs <= 0 || mirrorMs <= 0)
        {
            // 任一源不可达时保持镜像优先
            PreferMojang = false;
            LauncherCommon.Log($"[Download] 源测速：官方 {officialMs}ms / 镜像 {mirrorMs}ms（信息不足，维持镜像优先）");
            return;
        }

        var preferOfficial = officialMs < mirrorMs * 0.6;
        PreferMojang = preferOfficial;

        LauncherCommon.Log(
            $"[Download] 源测速：官方 {officialMs}ms / 镜像 {mirrorMs}ms → " +
            (preferOfficial ? "优先官方源" : "优先镜像源"));
    }

    /// <summary>测量请求到收到响应头的时间（毫秒），失败返回 -1。</summary>
    private static async Task<long> _MeasureAsync(string url, CancellationToken token)
    {
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PCL-CE-PRO/probe");

            var watch = Stopwatch.StartNew();
            using var response = await client
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            watch.Stop();

            return response.IsSuccessStatusCode ? watch.ElapsedMilliseconds : -1;
        }
        catch
        {
            return -1;
        }
    }

}